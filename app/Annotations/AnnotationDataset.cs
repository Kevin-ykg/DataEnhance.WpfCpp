using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DataEnhance.Annotations;

internal sealed record AnnotationOptions(string Source, string Labels, string Classes, AnnotationTask Task,
                                         bool Recursive, bool Degrees, bool AngleOutput);

internal sealed class AnnotationImage(string path, string label, string name) : INotifyPropertyChanged
{
    private bool _hasLabel = File.Exists(label);

    internal string Path { get; } = path;
    internal string Label { get; } = label;
    internal bool HasLabel => _hasLabel;
    public string Name { get; } = name;
    public string Status => _hasLabel ? "有标签" : "无标签";
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void SetHasLabel(bool value)
    {
        _hasLabel = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
    }
}

internal sealed class AnnotationDataset
{
    private AnnotationFileSnapshot _classSnapshot;
    private string? _textClassPath;

    private AnnotationDataset(AnnotationOptions options, string labels, AnnotationImage[] images,
                              AnnotationFileSnapshot classSnapshot, Dictionary<int, string> classes,
                              string? textClassPath)
    {
        Options = options;
        Labels = labels;
        Images = images;
        _classSnapshot = classSnapshot;
        ClassNames = classes;
        _textClassPath = textClassPath;
    }

    internal AnnotationOptions Options { get; }
    internal string Labels { get; }
    internal AnnotationImage[] Images { get; }
    internal IReadOnlyDictionary<int, string> ClassNames { get; private set; }
    internal string ClassPath => _textClassPath ?? _classSnapshot.Path;

    internal static AnnotationDataset Open(AnnotationOptions options)
    {
        string source = Path.GetFullPath(options.Source);
        DatasetFiles.RequirePlainPath(source);
        bool isDirectory = Directory.Exists(source);
        string root = isDirectory ? source : Path.GetDirectoryName(source)!;
        if (!isDirectory && (!File.Exists(source) || !DatasetFiles.IsImage(source)))
            throw new IOException("请选择有效的图像目录或 JPG、PNG、BMP、TIFF 图像。");
        var files = isDirectory
            ? DatasetFiles.ListImages(root, options.Recursive).Where(file => !DatasetFiles.IsWorkerTemporaryImage(file)).ToArray()
            : new[] { source };
        if (files.Length == 0)
            throw new IOException("目录中没有可标注的图像。");

        string labels = options.Labels.Length == 0 ? DefaultLabels(root) : Path.GetFullPath(options.Labels);
        DatasetFiles.RequirePlainPath(labels);
        if (File.Exists(labels))
            throw new IOException("标签目录指向了文件。");
        var labelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var images = files.Select(path =>
        {
            string relative = Path.GetRelativePath(root, path);
            string label = Path.Combine(labels, Path.ChangeExtension(relative, ".txt"));
            if (!labelPaths.Add(label))
                throw new InvalidDataException($"多张同名图像会使用同一个标签文件：{label}");
            return new AnnotationImage(path, label, relative);
        }).ToArray();

        string? datasetRoot = DatasetRoot(root);
        var directories = new[] { labels, Path.GetDirectoryName(labels), root, Path.GetDirectoryName(root),
                                  datasetRoot }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);
        string classDirectory = options.Labels.Length == 0 ? datasetRoot ?? labels : labels;
        var (classSnapshot, classes, textClassPath) = LoadClasses(options.Classes, classDirectory, directories, labelPaths);
        if (textClassPath != null && labelPaths.Contains(textClassPath))
            throw new InvalidDataException($"图像标签与类别列表同名：{textClassPath}。请选择不同的标签目录或类别文件。");
        return new(options, labels, images, classSnapshot, classes, textClassPath);
    }

    private static DirectoryInfo? ImagesAncestor(string root)
    {
        for (DirectoryInfo? directory = new(root); directory != null; directory = directory.Parent)
            if (directory.Name.Equals("images", StringComparison.OrdinalIgnoreCase))
                return directory;
        return null;
    }

    private static string? DatasetRoot(string root) => ImagesAncestor(root)?.Parent?.FullName;

    private static string DefaultLabels(string root)
    {
        var images = ImagesAncestor(root);
        return images?.Parent is DirectoryInfo dataset
            ? Path.GetFullPath(Path.Combine(dataset.FullName, "labels", Path.GetRelativePath(images.FullName, root)))
            : Path.Combine(root, "labels");
    }

    private static (AnnotationFileSnapshot Snapshot, Dictionary<int, string> Classes, string? TextClassPath)
        LoadClasses(string explicitPath, string classDirectory, IEnumerable<string> directories, HashSet<string> labelPaths)
    {
        if (explicitPath.Length > 0)
        {
            var source = AnnotationFileSnapshot.Read(Path.GetFullPath(explicitPath));
            if (source.Text == null)
                throw new FileNotFoundException($"类别文件不存在：{source.Path}");
            return Path.GetExtension(source.Path).ToLowerInvariant() switch
            {
                ".json" => (source, ReadJsonClasses(source), null),
                ".txt" => (AnnotationFileSnapshot.Read(Path.Combine(classDirectory, "class_info.json")),
                           ReadTextClasses(source.Text), source.Path),
                _ => throw new InvalidDataException("类别文件须为 JSON 或 TXT。")
            };
        }

        string? jsonPath = directories.Select(dir => Path.Combine(dir, "class_info.json")).FirstOrDefault(File.Exists);
        if (jsonPath != null)
        {
            var source = AnnotationFileSnapshot.Read(jsonPath);
            return (source, ReadJsonClasses(source), null);
        }

        var target = AnnotationFileSnapshot.Read(Path.Combine(classDirectory, "class_info.json"));
        string? textPath = directories.Select(dir => Path.Combine(dir, "classes.txt"))
            .FirstOrDefault(path => !labelPaths.Contains(path) && File.Exists(path));
        return textPath == null ? (target, [], null) :
               (target, ReadTextClasses(AnnotationFileSnapshot.Read(textPath).Text ?? ""), textPath);
    }

    private static Dictionary<int, string> ReadJsonClasses(AnnotationFileSnapshot snapshot)
    {
        try { return DatasetFiles.ParseClassInfo(snapshot.Text ?? ""); }
        catch (Exception ex) { throw new InvalidDataException($"类别文件无效：{snapshot.Path}\n{ex.Message}", ex); }
    }

    private static Dictionary<int, string> ReadTextClasses(string text)
    {
        using var reader = new StringReader(text);
        var classes = new Dictionary<int, string>();
        for (int id = 0; reader.ReadLine() is string line; id++)
            if (!string.IsNullOrWhiteSpace(line))
                classes.Add(id, line.Trim());
        return classes;
    }

    internal void SaveClassName(int id, string name)
    {
        SaveClasses(new SortedDictionary<int, string>(new Dictionary<int, string>(ClassNames)) { [id] = name });
    }

    internal void SaveMissingClassNames(IEnumerable<KeyValuePair<int, string>> missing)
    {
        var classes = new SortedDictionary<int, string>(new Dictionary<int, string>(ClassNames));
        bool changed = false;
        foreach (var (id, name) in missing)
        {
            if (!classes.TryGetValue(id, out string? existing) || string.IsNullOrWhiteSpace(existing))
            {
                classes[id] = name;
                changed = true;
            }
        }
        if (changed)
            SaveClasses(classes);
    }

    private void SaveClasses(SortedDictionary<int, string> classes)
    {
        if (_textClassPath != null && _classSnapshot.Text != null)
            throw new IOException($"请重新打开数据并选择现有类别 JSON：{_classSnapshot.Path}");
        var json = JsonNode.Parse(_classSnapshot.Text ?? "{}")!.AsObject();
        json["class_ids"] = JsonSerializer.SerializeToNode(classes.Keys);
        json["class_names"] = JsonSerializer.SerializeToNode(classes.Values);
        var settings = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        _classSnapshot = _classSnapshot.Save(json.ToJsonString(settings) + "\n");
        _textClassPath = null;
        ClassNames = classes;
    }
}
