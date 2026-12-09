using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace DataEnhance.Annotations;

internal enum ExportFormat { Yolo, Coco, Voc, LabelMe, Dota }

internal sealed record ExportOptions(ExportFormat Format, string Directory, bool CurrentOnly, bool IncludeImages);
internal sealed record ExportFrame(AnnotationImage Image, Size Size, int Depth, AnnotationShape[] Shapes);
internal sealed record ExportResult(string Directory, int Images, int Objects);

internal static class AnnotationExporter
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal sealed record FormatChoice(ExportFormat Value, string Title)
    {
        public override string ToString() => Title;
    }

    internal static FormatChoice[] Choices(AnnotationTask task)
    {
        var formats = new List<FormatChoice>
        {
            new(ExportFormat.Yolo, "YOLO TXT"),
            new(ExportFormat.Coco, task == AnnotationTask.Obb ? "COCO JSON（四边形轮廓）" : "COCO JSON"),
            new(ExportFormat.LabelMe, "LabelMe JSON")
        };
        if (task == AnnotationTask.Det)
            formats.Add(new(ExportFormat.Voc, "Pascal VOC XML"));
        if (task == AnnotationTask.Obb)
            formats.Add(new(ExportFormat.Dota, "DOTA TXT"));
        return formats.ToArray();
    }

    internal static ExportResult Export(AnnotationDataset dataset, ExportFrame? current, ExportOptions options)
    {
        if (!Choices(dataset.Options.Task).Any(choice => choice.Value == options.Format))
            throw new ArgumentException("当前任务不支持所选导出格式。");

        string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Directory));
        DatasetFiles.RequirePlainPath(parent);
        if (!Directory.Exists(parent))
            throw new DirectoryNotFoundException("导出位置不存在：" + parent);
        string token = Guid.NewGuid().ToString("N");
        string staging = Path.Combine(parent, ".dataenhance-export-" + token);
        string published = Path.Combine(parent, $"{options.Format}_{DateTime.Now:yyyyMMdd_HHmmss}_{token[..6]}");
        Directory.CreateDirectory(staging);
        try
        {
            var classNames = new SortedDictionary<int, string>(new Dictionary<int, string>(dataset.ClassNames));
            var images = new List<object>();
            var annotations = new List<object>();
            int imageCount = 0, objectCount = 0;
            foreach (var frame in ReadFrames(dataset, current, options.CurrentOnly))
            {
                foreach (var shape in frame.Shapes)
                    classNames.TryAdd(shape.ClassId, $"class_{shape.ClassId}");
                if (options.IncludeImages)
                {
                    string dest = CreatePath(staging, "images", frame.Image.Name);
                    File.Copy(frame.Image.Path, dest);
                }
                imageCount++;
                if (options.Format == ExportFormat.Coco)
                    WriteCocoFrame(frame, dataset.Options.Task, options.IncludeImages, imageCount, images, annotations);
                else
                    WriteFrame(staging, published, frame, dataset.Options, options, classNames);
                objectCount += frame.Shapes.Length;
            }
            if (imageCount == 0)
                throw new InvalidOperationException("当前范围内没有已保存或已编辑的标注。请标注或保存空标签后再导出。");

            if (options.Format == ExportFormat.Coco)
            {
                var categories = classNames.Keys.Select(id => new { id = CategoryId(id), name = Name(classNames, id), yolo_id = id });
                WriteJson(Path.Combine(staging, "annotations.json"), new
                {
                    info = new { description = "DataEnhance" }, images, annotations, categories
                });
            }
            if ((options.Format is ExportFormat.Yolo or ExportFormat.Dota) && classNames.Count > 0)
            {
                WriteJson(Path.Combine(staging, "class_info.json"), new
                {
                    class_ids = classNames.Keys, class_names = classNames.Values
                });
            }
            Directory.Move(staging, published);
            return new(published, imageCount, objectCount);
        }
        finally
        {
            // 确认仍是所选目录中本次创建的暂存目录，避免清理任何源数据。
            if (Directory.Exists(staging) && string.Equals(Path.GetDirectoryName(Path.GetFullPath(staging)), parent,
                    StringComparison.OrdinalIgnoreCase) && (File.GetAttributes(staging) & FileAttributes.ReparsePoint) == 0)
            {
                try { Directory.Delete(staging, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static IEnumerable<ExportFrame> ReadFrames(AnnotationDataset dataset, ExportFrame? current, bool currentOnly)
    {
        foreach (var image in dataset.Images)
        {
            if (current != null && ReferenceEquals(current.Image, image))
            {
                yield return current;
                continue;
            }
            if (currentOnly || !File.Exists(image.Label))
                continue;
            ExportFrame frame;
            try
            {
                using var stream = File.OpenRead(image.Path);
                var bitmap = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
                var size = new Size(bitmap.PixelWidth, bitmap.PixelHeight);
                var labels = YoloAnnotationFile.Read(image.Label, size, dataset.Options);
                if (labels.Snapshot.Text == null)
                    throw new IOException("导出过程中标签文件已移除。");
                frame = new(image, size, ColorDepth(bitmap.Format), labels.Shapes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                throw new IOException($"无法导出 {image.Name}：{ex.Message}", ex);
            }
            yield return frame;
        }
    }

    internal static int ColorDepth(PixelFormat format) =>
        format == PixelFormats.BlackWhite || format == PixelFormats.Gray2 || format == PixelFormats.Gray4 ||
        format == PixelFormats.Gray8 || format == PixelFormats.Gray16 || format == PixelFormats.Gray32Float ? 1 : 3;

    private static void WriteFrame(string staging, string published, ExportFrame frame, AnnotationOptions source,
                                   ExportOptions options, IReadOnlyDictionary<int, string> names)
    {
        string extension = options.Format switch
        {
            ExportFormat.Voc => ".xml",
            ExportFormat.LabelMe => ".json",
            _ => ".txt"
        };
        string subfolder = options.Format == ExportFormat.Voc ? "Annotations" : "labels";
        string relative = Path.ChangeExtension(frame.Image.Name, extension);
        string path = CreatePath(staging, subfolder, relative);
        switch (options.Format)
        {
            case ExportFormat.Yolo:
                // 旧角度标签在工作目录沿用原编码，导出统一给 YOLO OBB 使用的归一化四点。
                var shapes = source.Task == AnnotationTask.Obb
                    ? frame.Shapes.Select(shape => shape with { AngleFormat = false, OriginalCoordinates = null }).ToArray()
                    : frame.Shapes;
                File.WriteAllText(path, YoloAnnotationFile.Serialize(shapes, frame.Size, source), Utf8);
                break;
            case ExportFormat.Voc:
                WriteVoc(path, frame, names);
                break;
            case ExportFormat.LabelMe:
                string imagePath = options.IncludeImages ? Path.Combine(published, "images", frame.Image.Name) : frame.Image.Path;
                WriteLabelMe(path, Path.GetRelativePath(Path.GetDirectoryName(Path.Combine(published, subfolder, relative))!,
                                                       imagePath), frame, source.Task, names);
                break;
            case ExportFormat.Dota:
                var rows = frame.Shapes.Select(s => string.Join(" ", Coordinates(s.Vertices).Select(Invariant)) +
                   " " + string.Join("_", Name(names, s.ClassId).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) + " 0\n");
                File.WriteAllText(path, string.Concat(rows), Utf8);
                break;
        }
    }

    private static void WriteVoc(string path, ExportFrame frame, IReadOnlyDictionary<int, string> names)
    {
        int width = (int)frame.Size.Width, height = (int)frame.Size.Height;
        var root = new XElement("annotation",
            new XElement("folder", Path.GetDirectoryName(frame.Image.Name) ?? ""),
            new XElement("filename", Path.GetFileName(frame.Image.Name)),
            new XElement("size", new XElement("width", width), new XElement("height", height), new XElement("depth", frame.Depth)),
            new XElement("segmented", 0));
        foreach (var shape in frame.Shapes)
        {
            Rect bounds = Bounds(shape.Vertices);
            int xmin = (int)Math.Clamp(Math.Floor(bounds.Left) + 1, 1, width);
            int ymin = (int)Math.Clamp(Math.Floor(bounds.Top) + 1, 1, height);
            root.Add(new XElement("object",
                new XElement("name", Name(names, shape.ClassId)),
                new XElement("pose", "Unspecified"),
                new XElement("truncated", new Rect(frame.Size).Contains(bounds) ? 0 : 1),
                new XElement("difficult", 0),
                new XElement("bndbox", new XElement("xmin", xmin), new XElement("ymin", ymin),
                    new XElement("xmax", (int)Math.Clamp(Math.Ceiling(bounds.Right), xmin, width)),
                    new XElement("ymax", (int)Math.Clamp(Math.Ceiling(bounds.Bottom), ymin, height)))));
        }
        new XDocument(root).Save(path);
    }

    private static void WriteLabelMe(string path, string imagePath, ExportFrame frame, AnnotationTask task,
                                     IReadOnlyDictionary<int, string> names)
    {
        var shapes = frame.Shapes.Select(shape => new
        {
            label = Name(names, shape.ClassId),
            points = (task == AnnotationTask.Det ? new[] { shape.Vertices[0], shape.Vertices[2] } : shape.Vertices)
                .Select(p => new[] { p.X, p.Y }),
            group_id = (int?)null,
            shape_type = task == AnnotationTask.Det ? "rectangle" : "polygon",
            flags = new Dictionary<string, bool>()
        });
        WriteJson(path, new
        {
            version = "5.0.1", flags = new Dictionary<string, bool>(), shapes, imagePath = PortablePath(imagePath),
            imageData = (string?)null, imageHeight = (int)frame.Size.Height, imageWidth = (int)frame.Size.Width
        });
    }

    private static void WriteCocoFrame(ExportFrame frame, AnnotationTask task, bool includeImages, int id,
                                       List<object> images, List<object> annotations)
    {
        string filename = includeImages ? Path.Combine("images", frame.Image.Name) : frame.Image.Name;
        images.Add(new { id, file_name = PortablePath(filename), width = (int)frame.Size.Width, height = (int)frame.Size.Height });
        foreach (var shape in frame.Shapes)
        {
            Rect bounds = Bounds(shape.Vertices);
            annotations.Add(new
            {
                id = annotations.Count + 1, image_id = id, category_id = CategoryId(shape.ClassId), iscrowd = 0,
                bbox = new[] { bounds.X, bounds.Y, bounds.Width, bounds.Height },
                area = task == AnnotationTask.Det ? bounds.Width * bounds.Height : PolygonArea(shape.Vertices),
                segmentation = task == AnnotationTask.Det ? Array.Empty<double[]>() : new[] { Coordinates(shape.Vertices) }
            });
        }
    }

    private static string CreatePath(string root, string section, string relative)
    {
        string path = Path.GetFullPath(Path.Combine(root, section, relative));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("导出文件名超出了输出目录。");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    private static void WriteJson(string path, object value)
    {
        using var stream = File.Create(path);
        JsonSerializer.Serialize(stream, value, Json);
    }
    private static long CategoryId(int id) => (long)id + 1;
    private static string Name(IReadOnlyDictionary<int, string> names, int id) =>
        names.TryGetValue(id, out string? name) && !string.IsNullOrWhiteSpace(name) ? name : $"class_{id}";
    private static string PortablePath(string path) => path.Replace('\\', '/');
    private static string Invariant(double value) => value.ToString("0.########", CultureInfo.InvariantCulture);
    private static double[] Coordinates(Point[] points) => points.SelectMany(p => new[] { p.X, p.Y }).ToArray();
    private static Rect Bounds(Point[] points) => new(new Point(points.Min(p => p.X), points.Min(p => p.Y)),
                                                      new Point(points.Max(p => p.X), points.Max(p => p.Y)));
    private static double PolygonArea(Point[] points)
    {
        double sum = 0;
        for (int i = 0; i < points.Length; i++)
        {
            Point a = points[i], b = points[(i + 1) % points.Length];
            sum += a.X * b.Y - a.Y * b.X;
        }
        return Math.Abs(sum) / 2;
    }
}
