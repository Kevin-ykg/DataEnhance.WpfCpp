using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace DataEnhance;

public sealed partial class MainWindow
{
    private readonly List<string> _previewFiles = new();
    private int _previewIndex;

    private sealed record PreviewClassRow(int Id, string Name);
    private Dictionary<int, string> _previewClasses = new();
    private string _previewClassSource = "请先加载数据";

    /// <summary>优先使用指定的类别 JSON。自动发现多个文件时逐项比较映射，冲突时先显示原始 ID。</summary>
    private void LoadPreviewClasses(Dictionary<string, string> a)
    {
        _previewClasses.Clear();
        _previewClassSource = "未找到 class_info.json；仅显示当前图像的类别 ID。";
        try
        {
            if (!string.IsNullOrWhiteSpace(a["classes"]))
            {
                _previewClasses = DatasetFiles.ReadClassInfo(DatasetFiles.RequireFile(a["classes"]));
                _previewClassSource = $"已加载 {Path.GetFileName(a["classes"])}";
                return;
            }
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Probe(string? dir)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                    return;
                string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
                string local = Path.Combine(full, "class_info.json");
                if (File.Exists(local))
                    candidates.Add(local);
                string? parent = Directory.GetParent(full)?.FullName;
                if (parent != null)
                {
                    string upper = Path.Combine(parent, "class_info.json");
                    if (File.Exists(upper))
                        candidates.Add(upper);
                }
            }
            Probe(a["labels"]);
            if (!string.IsNullOrWhiteSpace(a["single"]))
                Probe(Path.GetDirectoryName(Path.GetFullPath(a["single"])));
            else
                Probe(a["images"]);
            if (candidates.Count == 0)
                return;
            var maps = candidates.Select(path => (Path: path, Classes: DatasetFiles.ReadClassInfo(path))).ToList();
            var first = maps[0].Classes;
            if (maps.Any(map => map.Classes.Count != first.Count ||
                                first.Any(entry => !map.Classes.TryGetValue(entry.Key, out string? name) || name != entry.Value)))
            {
                _previewClassSource = "发现多份不一致的 class_info.json，请手动选择类别文件；暂仅显示 ID。";
                return;
            }
            _previewClasses = first;
            _previewClassSource = $"自动加载 class_info.json（{first.Count} 个类别）";
        }
        catch (Exception ex)
        {
            _previewClassSource = "类别信息无效：请检查或手动选择 JSON；暂仅显示 ID。";
            Append("类别信息读取失败：" + ex.Message, true);
        }
    }

    private void ShowPreviewClasses(IEnumerable<int> currentIds)
    {
        var rows = _previewClasses.Select(kv => new PreviewClassRow(kv.Key, kv.Value)).ToList();
        foreach (int id in currentIds.Distinct().Order())
            if (!_previewClasses.ContainsKey(id))
                rows.Add(new PreviewClassRow(id, "（未提供类名）"));
        _classGrid.ItemsSource = rows;
        _classInfoStatus.Text = _previewClassSource;
    }

    // 预览期间锁定本页字段和任务类型，避免文件、类别表与当前任务串用。
    private void SetPreviewBusy(bool busy)
    {
        _previewBusy = busy;
        UpdateInteractionState();
    }

    private async Task LoadPreview()
    {
        if (!CanPreview)
            return;
        SetPreviewBusy(true);
        try
        {
            var a = Collect(_pages["preview"]);
            DatasetFiles.RequireDirectory(a["labels"]);
            var files = string.IsNullOrWhiteSpace(a["single"])
                ? await Task.Run(() => DatasetFiles.ListImages(DatasetFiles.RequireDirectory(a["images"]))
                    .Where(file => !DatasetFiles.IsWorkerTemporaryImage(file)).ToList())
                : new List<string> { DatasetFiles.RequireFile(a["single"]) };
            _previewFiles.Clear();
            _previewFiles.AddRange(files);
            if (_previewFiles.Count == 0)
                throw new IOException("没有可浏览图像");
            _previewIndex = 0;
            LoadPreviewClasses(a);
            ShowPreviewClasses(Array.Empty<int>());
            await ShowPreviewCore();
        }
        catch (Exception ex)
        {
            ClearPreview(ex.Message);
            Append(ex.Message, true);
        }
        finally
        {
            SetPreviewBusy(false);
        }
    }

    private async Task MovePreview(int delta)
    {
        if (!CanPreview || _previewFiles.Count == 0)
            return;
        int next = Math.Clamp(_previewIndex + delta, 0, _previewFiles.Count - 1);
        if (next == _previewIndex)
            return;
        _previewIndex = next;
        await ShowPreview();
    }

    private async Task ShowPreview()
    {
        if (!CanPreview || _previewFiles.Count == 0)
            return;
        SetPreviewBusy(true);
        try
        {
            await ShowPreviewCore();
        }
        finally
        {
            SetPreviewBusy(false);
        }
    }

    /// <summary>独立 worker 只渲染当前图像。OnLoad 将像素读入内存，使 finally 可以删除临时 PNG。</summary>
    private async Task ShowPreviewCore()
    {
        string temp = Path.Combine(Path.GetTempPath(), "DataEnhance_" + Guid.NewGuid() + ".png");
        _image.Source = null;
        var file = _previewFiles[_previewIndex];
        try
        {
            var a = Collect(_pages["preview"]);
            a["op"] = "preview";
            a["image"] = file;
            a["label"] = Path.Combine(a["labels"], Path.GetFileNameWithoutExtension(file) + ".txt");
            bool ambiguous = await Task.Run(() => CheckAnnotationType(a["label"], a["task"]));
            a["preview"] = temp;
            a["missingEmpty"] = "1";
            int count = 0;
            var currentIds = new HashSet<int>();
            _previewInfo.Text = $"{_previewIndex+1}/{_previewFiles.Count}  {Path.GetFileName(file)}  加载中...";
            int exit = await WorkerClient.RunAsync("VisionWorker.exe", a,
                                                   line =>
                                                   {
                                                       if (line.StartsWith("OBJECTS "))
                                                           int.TryParse(line[8..], out count);
                                                       else if (line.StartsWith("CLASS_ID ") &&
                                                                int.TryParse(line[9..], out int id))
                                                           currentIds.Add(id);
                                                       else
                                                           Append("[预览] " + line);
                                                   });
            if (exit != 0)
                throw new IOException("预览失败；见日志");
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(temp);
            image.EndInit();
            image.Freeze();
            _image.Source = image;
            ShowPreviewClasses(currentIds);
            _previewInfo.Text =
                $"{_previewIndex+1}/{_previewFiles.Count}  {Path.GetFileName(file)}  | 对象：{count} | {(File.Exists(a["label"])?"已找到标注":"未找到标签")}";
            if (ambiguous)
                _previewInfo.Text += " | " + FourPointNotice;
        }
        catch (AnnotationTypeMismatchException ex)
        {
            ShowPreviewClasses(Array.Empty<int>());
            _previewInfo.Text = ex.Message;
            Append(ex.Message, true);
            MessageBox.Show(ex.Message, "标注类型检查", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            ShowPreviewClasses(Array.Empty<int>());
            _previewInfo.Text = $"{_previewIndex+1}/{_previewFiles.Count}  {Path.GetFileName(file)}  {ex.Message}";
            Append(ex.Message, true);
        }
        finally
        {
            try
            {
                File.Delete(temp);
            }
            catch
            {
            }
        }
    }

    private void ClearPreview(string message)
    {
        _previewFiles.Clear();
        _image.Source = null;
        _previewInfo.Text = message;
        _previewClasses.Clear();
        _previewClassSource = "请先加载数据";
        _classGrid.ItemsSource = null;
        _classInfoStatus.Text = _previewClassSource;
    }

    private async void LoadPreview_Click(object sender, RoutedEventArgs e) => await LoadPreview();
    private async void PrevPreview_Click(object sender, RoutedEventArgs e) => await MovePreview(-1);
    private async void NextPreview_Click(object sender, RoutedEventArgs e) => await MovePreview(1);
    private async void JumpPreview_Click(object sender, RoutedEventArgs e)
    {
        if (!CanPreview)
            return;
        if (int.TryParse(_jumpIndex.Text, out int n) && n >= 1 && n <= _previewFiles.Count)
        {
            _previewIndex = n - 1;
            await ShowPreview();
        }
    }
}
