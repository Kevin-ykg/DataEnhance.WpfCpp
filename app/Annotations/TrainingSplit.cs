using System.Buffers;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace DataEnhance.Annotations;

internal sealed record TrainingSplitOptions(string Directory, double TrainFraction, int Seed);
internal sealed record TrainingSplitResult(string Directory, int TrainImages, int ValidationImages, int TrainGroups,
    int ValidationGroups, int SkippedUnlabeled);

internal static class TrainingSplit
{
    private sealed record Input(AnnotationDataset Dataset, AnnotationImage Image, BatchImageStamp ImageStamp,
        BatchImageStamp LabelStamp, ImageOrigin Origin, string Sha256, bool Positive);
    private sealed record Group(string Id, int[] Members, bool Positive);
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>以原图连通分组为分配单位。暂存目录包含完整的训练和验证结果后才发布。</summary>
    internal static TrainingSplitResult Export(AnnotationOptions[] sources, TrainingSplitOptions options,
        IProgress<DatasetProgress>? progress, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (sources.Length == 0 || sources.Any(source => source.Task != sources[0].Task))
            throw new ArgumentException("请添加至少一个来源，并使用相同的 Det、Seg 或 Obb 标注类型。");
        if (!(options.TrainFraction > 0 && options.TrainFraction < 1) || options.Seed < 0)
            throw new ArgumentException("训练比例须大于 0% 且小于 100%，随机种子须为非负整数。");
        string parent = DatasetFiles.RequireDirectory(options.Directory);
        DatasetFiles.RequirePlainPath(parent);
        string token = Guid.NewGuid().ToString("N");
        string staging = Path.Combine(parent, ".dataenhance-split-" + token);
        string output = Path.Combine(parent, $"YOLO_split_{DateTime.Now:yyyyMMdd_HHmmss}_{token[..6]}");

        var datasets = sources.Select(source =>
        {
            cancellation.ThrowIfCancellationRequested();
            return AnnotationDataset.Open(source);
        }).ToArray();
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var classes = new SortedDictionary<int, string>();
        var observed = new SortedSet<int>();
        foreach (var dataset in datasets)
        {
            string imageRoot = Directory.Exists(dataset.Options.Source)
                ? Path.GetFullPath(dataset.Options.Source) : Path.GetDirectoryName(Path.GetFullPath(dataset.Options.Source))!;
            foreach (string destination in new[] { staging, output })
                if (DatasetFiles.Overlaps(destination, imageRoot) || DatasetFiles.Overlaps(destination, dataset.Labels))
                    throw new ArgumentException("结果目录不能位于任何输入图像或标签目录中。");
            foreach (var (id, name) in dataset.ClassNames)
            {
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                if (classes.TryGetValue(id, out string? old) && old != name)
                    throw new InvalidDataException($"类别 {id} 在多个来源中有不同名称：{old} / {name}");
                classes[id] = name;
            }
        }

        var inputs = new List<Input>();
        int total = datasets.Sum(dataset => dataset.Images.Length), scanned = 0, skipped = 0;
        var refresh = System.Diagnostics.Stopwatch.StartNew();
        void Report(string stage, int completed, int count)
        {
            if (completed != 0 && completed != count && refresh.ElapsedMilliseconds < 100)
                return;
            progress?.Report(new(stage, completed, count));
            refresh.Restart();
        }
        const string reading = "检查标签和原图来源";
        Report(reading, 0, total);
        foreach (var dataset in datasets)
        {
            foreach (var image in dataset.Images)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!seen.TryAdd(image.Path, image.Label))
                {
                    if (!StringComparer.OrdinalIgnoreCase.Equals(seen[image.Path], image.Label))
                        throw new InvalidDataException($"同一张图像在来源中关联了多个标签：{image.Path}");
                }
                // 缺失 TXT 表示尚未标注；现存的空 TXT 由 ReadFrame 读成负样本。
                else if (!File.Exists(image.Label))
                    skipped++;
                else
                {
                    var imageStamp = BatchImageStamp.Read(image.Path);
                    var labelStamp = BatchImageStamp.Read(image.Label);
                    var frame = ReadFrame(dataset, image, cancellation);
                    foreach (var shape in frame.Shapes)
                        observed.Add(shape.ClassId);
                    string sha = HashFile(image.Path, cancellation);
                    var origin = ImageOrigin.Read(image.Path, sha);
                    CheckVersions(image, imageStamp, labelStamp);
                    inputs.Add(new(dataset, image, imageStamp, labelStamp, origin, sha, frame.Shapes.Length > 0));
                }
                Report(reading, ++scanned, total);
            }
        }
        if (observed.Count == 0)
            throw new InvalidOperationException("至少需要一张包含已保存对象的图像。");
        foreach (int id in observed)
            classes.TryAdd(id, $"class_{id}");
        var classIds = classes.Keys.Select((oldId, newId) => (oldId, newId)).ToDictionary(row => row.oldId, row => row.newId);
        var groups = BuildGroups(inputs, cancellation);
        var (train, validation) = Assign(groups, options);
        var membership = new (string Group, string Split)[inputs.Count];
        foreach (var (split, assigned) in new[] { ("train", train), ("val", validation) })
            foreach (var group in assigned)
                foreach (int index in group.Members)
                    membership[index] = (group.Id, split);

        int trainImages = train.Sum(group => group.Members.Length);
        int validationImages = inputs.Count - trainImages;
        Directory.CreateDirectory(staging);
        try
        {
            foreach (string split in new[] { "train", "val" })
                foreach (string folder in new[] { "images", "labels" })
                    Directory.CreateDirectory(Path.Combine(staging, folder, split));

            const string writing = "导出训练集和验证集";
            Report(writing, 0, inputs.Count);
            using (var manifest = new StreamWriter(Path.Combine(staging, "split-manifest.jsonl"), false, Utf8))
            {
                for (int i = 0; i < inputs.Count; i++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var input = inputs[i];
                    var (group, split) = membership[i];
                    string name = (i + 1).ToString("D8", CultureInfo.InvariantCulture);
                    string imagePath = $"images/{split}/{name}{Path.GetExtension(input.Image.Path).ToLowerInvariant()}";
                    string labelPath = $"labels/{split}/{name}.txt";
                    CheckVersions(input.Image, input.ImageStamp, input.LabelStamp);
                    if (ImageOrigin.Read(input.Image.Path, input.Sha256) != input.Origin)
                        throw new IOException($"划分期间来源记录已修改，请重新运行：{input.Image.Path}");
                    var frame = ReadFrame(input.Dataset, input.Image, cancellation);
                    // Ultralytics 的 OBB 训练入口使用归一化四点。稀疏类别统一转换为连续 ID。
                    var shapes = frame.Shapes.Select(shape => shape with
                    {
                        ClassId = classIds[shape.ClassId],
                        AngleFormat = false,
                        OriginalCoordinates = null
                    }).ToArray();
                    string destination = Path.Combine(staging, imagePath);
                    using (var copy = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        if (HashFile(input.Image.Path, cancellation, copy) != input.Sha256)
                            throw new IOException($"图像字节在划分期间已修改：{input.Image.Path}");
                    File.SetLastWriteTimeUtc(destination, input.ImageStamp.Modified);
                    CheckVersions(input.Image, input.ImageStamp, input.LabelStamp);
                    // 保留根图和直接父图两级信息，导出的图像随后仍可作为划分或增强的输入。
                    input.Origin.Write(destination);
                    File.WriteAllText(Path.Combine(staging, labelPath),
                        YoloAnnotationFile.Serialize(shapes, frame.Size, input.Dataset.Options), Utf8);
                    manifest.WriteLine(JsonSerializer.Serialize(new
                    {
                        group, split, image = imagePath, label = labelPath, sourceImage = input.Image.Path,
                        sourceLabel = input.Image.Label, sha256 = input.Sha256, origin = input.Origin
                    }, Json));
                    Report(writing, i + 1, inputs.Count);
                }
            }
            WriteMetadata(staging, options, sources[0].Task, classes, classIds, trainImages, validationImages, train, validation, skipped);
            cancellation.ThrowIfCancellationRequested();
            Directory.Move(staging, output);
            return new(output, trainImages, validationImages, train.Count, validation.Count, skipped);
        }
        finally
        {
            if (Directory.Exists(staging) && string.Equals(Path.GetDirectoryName(Path.GetFullPath(staging)),
                    Path.TrimEndingDirectorySeparator(parent), StringComparison.OrdinalIgnoreCase) &&
                (File.GetAttributes(staging) & FileAttributes.ReparsePoint) == 0)
            {
                try { Directory.Delete(staging, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static ExportFrame ReadFrame(AnnotationDataset dataset, AnnotationImage image, CancellationToken cancellation)
    {
        var frame = AnnotationExporter.ReadFrame(dataset, image, cancellation) ??
            throw new IOException($"导出期间标签已移除：{image.Label}");
        for (int i = 0; i < frame.Shapes.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var shape = frame.Shapes[i];
            double width = frame.Size.Width, height = frame.Size.Height;
            // 原生标签使用八位小数。只回收归一化舍入造成的亚像素越界。
            const double tolerance = 1e-7;
            if (shape.Vertices.Any(p => p.X / width < -tolerance || p.X / width > 1 + tolerance ||
                                        p.Y / height < -tolerance || p.Y / height > 1 + tolerance))
                throw new InvalidDataException($"标签包含越界的训练轮廓：{image.Label}");
            var points = shape.Vertices.Select(p => new Point(Math.Clamp(p.X, 0, width), Math.Clamp(p.Y, 0, height))).ToArray();
            if (!AnnotationGeometry.IsEditableShape(dataset.Options.Task, points, frame.Size))
                throw new InvalidDataException($"标签包含无效的训练轮廓：{image.Label}");
            frame.Shapes[i] = shape with { Vertices = points };
        }
        return frame;
    }

    private static void CheckVersions(AnnotationImage image, BatchImageStamp photo, BatchImageStamp label)
    {
        if (BatchImageStamp.Read(image.Path) != photo || BatchImageStamp.Read(image.Label) != label)
            throw new IOException($"划分期间图像或标签已修改，请重新运行：{image.Path}");
    }

    private static string HashFile(string path, CancellationToken cancellation, Stream? copy = null)
    {
        using var stream = File.OpenRead(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bytes = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            int count;
            while ((count = stream.Read(bytes, 0, bytes.Length)) > 0)
            {
                cancellation.ThrowIfCancellationRequested();
                hash.AppendData(bytes, 0, count);
                copy?.Write(bytes, 0, count);
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    private static Group[] BuildGroups(List<Input> samples, CancellationToken cancellation)
    {
        // 同一原图的后代和字节相同的样本形成连通分量，重复图把它们所属家族一起合并。
        int[] parent = Enumerable.Range(0, samples.Count).ToArray();
        int[] size = Enumerable.Repeat(1, samples.Count).ToArray();
        var keys = new Dictionary<string, int>(StringComparer.Ordinal);
        int Root(int index)
        {
            while (index != parent[index])
            {
                parent[index] = parent[parent[index]];
                index = parent[index];
            }
            return index;
        }
        void Join(string key, int index)
        {
            if (keys.TryAdd(key, index))
                return;
            int a = Root(index), b = Root(keys[key]);
            if (a == b)
                return;
            if (size[a] < size[b])
                (a, b) = (b, a);
            parent[b] = a;
            size[a] += size[b];
        }
        for (int i = 0; i < samples.Count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            Join(samples[i].Origin.OriginalSha256, i);
            Join(samples[i].Sha256, i);
            Join("path:" + Path.GetFullPath(samples[i].Origin.OriginalImage).ToUpperInvariant(), i);
        }
        return Enumerable.Range(0, samples.Count).GroupBy(Root).Select(members =>
            new Group(members.Select(index => samples[index].Origin.OriginalSha256).Min(StringComparer.Ordinal)!,
                members.ToArray(), members.Any(index => samples[index].Positive))).ToArray();
    }

    private static (List<Group> Train, List<Group> Validation) Assign(Group[] groups, TrainingSplitOptions options)
    {
        if (groups.Length < 2)
            throw new InvalidOperationException("至少需要两个独立原图组。来源相同或图像字节相同的样本必须在同一集合。");
        string seed = options.Seed.ToString(CultureInfo.InvariantCulture);
        var ordered = groups.OrderBy(group =>
            Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(seed + ":" + group.Id))), StringComparer.Ordinal)
            .ThenBy(group => group.Id, StringComparer.Ordinal).ToArray();
        int count = Math.Clamp((int)Math.Round(groups.Length * options.TrainFraction, MidpointRounding.AwayFromZero),
            1, groups.Length - 1);
        var train = ordered[..count].ToList();
        var validation = ordered[count..].ToList();
        static void EnsurePositive(List<Group> target, List<Group> other)
        {
            if (target.Any(group => group.Positive))
                return;
            int index = other.FindIndex(group => group.Positive);
            (target[^1], other[index]) = (other[index], target[^1]);
        }
        EnsurePositive(train, validation);
        if (groups.Count(group => group.Positive) > 1)
            EnsurePositive(validation, train);
        return (train, validation);
    }

    private static void WriteMetadata(string directory, TrainingSplitOptions options, AnnotationTask task,
        SortedDictionary<int, string> classes, Dictionary<int, int> ids, int trainImages, int validationImages,
        List<Group> train, List<Group> validation, int skipped)
    {
        // 省略 path，Ultralytics 会按 data.yaml 所在目录解析相对路径，整个输出目录可移动。
        var yaml = new StringBuilder("train: images/train\nval: images/val\nnames:\n");
        foreach (var (id, name) in classes)
            yaml.Append("  ").Append(ids[id].ToString(CultureInfo.InvariantCulture)).Append(": ")
                .Append(JsonSerializer.Serialize(name)).Append('\n');
        File.WriteAllText(Path.Combine(directory, "data.yaml"), yaml.ToString(), Utf8);
        File.WriteAllText(Path.Combine(directory, "class_info.json"), JsonSerializer.Serialize(new
        {
            class_ids = Enumerable.Range(0, classes.Count), class_names = classes.Values
        }), Utf8);
        File.WriteAllText(Path.Combine(directory, "split-summary.json"), JsonSerializer.Serialize(new
        {
            version = 1, task = task.ToString(), options.Seed, options.TrainFraction, skippedUnlabeled = skipped,
            train = new { images = trainImages, groups = train.Count },
            val = new { images = validationImages, groups = validation.Count },
            classes = classes.Select(pair => new { sourceId = pair.Key, id = ids[pair.Key], name = pair.Value })
        }, Json), Utf8);
    }
}
