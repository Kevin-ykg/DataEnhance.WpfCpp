using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace DataEnhance;

public sealed partial class MainWindow
{
    // Capture and validate controls before starting a batch; workers receive immutable snapshots.
    private Dictionary<string, string> Collect(Page p)
    {
        var a = new Dictionary<string, string> { { "task", TaskName },
                                                 { "degrees", _angle.SelectedIndex == 1 ? "1" : "0" },
                                                 { "angleOutput", _format.SelectedIndex == 1 ? "1" : "0" } };
        foreach (var (k, b) in p.Fields)
        {
            string s = b.Text.Trim();
            if (p.Rules.TryGetValue(k, out var rule))
            {
                if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ||
                    !double.IsFinite(v) || v < rule.Min || v > rule.Max || (rule.Int && v != Math.Truncate(v)))
                    throw new ArgumentException($"参数 {k} 必须在 {rule.Min}～{rule.Max} 范围内");
                s = v.ToString(CultureInfo.InvariantCulture);
            }
            a[k] = s;
        }
        foreach (var (k, b) in p.Checks)
            a[k] = b.IsChecked == true ? "1" : "0";
        return a;
    }
    private static string RequireDir(string s)
    {
        if (string.IsNullOrWhiteSpace(s) || !Directory.Exists(s))
            throw new DirectoryNotFoundException("目录不存在：" + s);
        return Path.GetFullPath(s);
    }
    private static string RequireFile(string s)
    {
        if (string.IsNullOrWhiteSpace(s) || !File.Exists(s))
            throw new FileNotFoundException("文件不存在：" + s);
        return Path.GetFullPath(s);
    }
    private static string FullOutput(string s)
    {
        if (string.IsNullOrWhiteSpace(s))
            throw new ArgumentException("请填写输出路径");
        return Path.GetFullPath(s);
    }
    private static bool Same(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(a),
                                                                  Path.TrimEndingDirectorySeparator(b),
                                                                  StringComparison.OrdinalIgnoreCase);
    private static List<string> Files(string dir, bool recursive = false) =>
        Directory
            .EnumerateFiles(dir, "*",
                            new EnumerationOptions { RecurseSubdirectories = recursive,
                                                     AttributesToSkip = FileAttributes.ReparsePoint,
                                                     IgnoreInaccessible = false })
            .Where(x => ImageExt.Contains(Path.GetExtension(x)))
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
    // Reject unsafe path combinations and invalid ranges before creating any output.
    private void Validate(Dictionary<string, string> a, string op)
    {
        if (op == "export")
        {
            a["hdict"] = RequireFile(a["hdict"]);
            a["output"] = FullOutput(a["output"]);
            if (a["imageOverride"] != "")
                a["imageOverride"] = RequireDir(a["imageOverride"]);
            Directory.CreateDirectory(a["output"]);
            return;
        }
        a["images"] = RequireDir(a["images"]);
        a["labels"] = RequireDir(a["labels"]);
        if (op == "import")
        {
            a["classes"] = RequireFile(a["classes"]);
            a["output"] = FullOutput(a["output"]);
            if (!a["output"].EndsWith(".hdict", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("输出文件扩展名必须为 .hdict");
            if (File.Exists(a["output"]))
                throw new IOException("输出文件已存在，请指定新文件名。");
            Directory.CreateDirectory(Path.GetDirectoryName(a["output"])!);
            return;
        }
        a["outImages"] = FullOutput(a["outImages"]);
        a["outLabels"] = FullOutput(a["outLabels"]);
        foreach (var x in new[] { a["outImages"], a["outLabels"] })
            foreach (var y in new[] { a["images"], a["labels"] })
                if (Same(x, y))
                    throw new ArgumentException("输出目录不能与输入目录相同。");
        if (Same(a["outImages"], a["outLabels"]))
            throw new ArgumentException("图像和标签输出目录必须分离。");
        if (a.GetValueOrDefault("recursive") == "1")
        {
            foreach (var x in new[] { a["outImages"], a["outLabels"] })
                foreach (var y in new[] { a["images"], a["labels"] })
                    if (Path.GetFullPath(x).StartsWith(Path.TrimEndingDirectorySeparator(y) +
                                                           Path.DirectorySeparatorChar,
                                                       StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("递归处理时，输出目录不能位于输入目录内。");
        }
        if (op == "tile" && (double.Parse(a["strideX"], CultureInfo.InvariantCulture) >
                                 double.Parse(a["width"], CultureInfo.InvariantCulture) ||
                             double.Parse(a["strideY"], CultureInfo.InvariantCulture) >
                                 double.Parse(a["height"], CultureInfo.InvariantCulture)))
            throw new ArgumentException("步长不能大于裁切尺寸，否则会漏掉区域。");
        if (op == "augment")
        {
            foreach (var k in new[] { "brightness", "contrast" })
                if (double.Parse(a[k + "Min"], CultureInfo.InvariantCulture) >
                    double.Parse(a[k + "Max"], CultureInfo.InvariantCulture))
                    throw new ArgumentException("因子最小值不能大于最大值。");
            if (!new[] { "rotate", "perspective", "shift", "flip", "brightness", "contrast", "noise", "cutout" }.Any(
                    k => a[k] == "1" && double.Parse(a[k + "Rate"], CultureInfo.InvariantCulture) > 0))
                throw new ArgumentException("至少开启一种概率大于零的增强。");
        }
        Directory.CreateDirectory(a["outImages"]);
        Directory.CreateDirectory(a["outLabels"]);
    }
    // Keep a full disk log and a bounded, throttled UI tail. A log write failure is nonfatal.
    private void Append(string msg, bool force = false)
    {
        try
        {
            _writer?.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {msg}");
        }
        catch (Exception ex)
        {
            try
            {
                _writer?.Dispose();
            }
            catch
            {
            }
            _writer = null;
            _visible.Enqueue("日志写入失败（处理继续）：" + ex.Message);
        }
        _visible.Enqueue($"{DateTime.Now:HH:mm:ss} {msg}");
        while (_visible.Count > 180)
            _visible.Dequeue();
        if (force || (DateTime.UtcNow - _lastPaint).TotalMilliseconds >= 120)
        {
            _log.Text = string.Join(Environment.NewLine, _visible);
            _log.ScrollToEnd();
            _lastPaint = DateTime.UtcNow;
        }
    }
    private void SetBusy(bool busy)
    {
        _busy = busy;
        _tabs.IsEnabled = !busy;
        _task.IsEnabled = !busy;
        _obb.IsEnabled = !busy;
        _cancel.IsEnabled = busy;
    }
    // This method and all Lane continuations execute on the WPF dispatcher. Only the
    // external worker processes perform CPU-heavy work, so counters and UI state are serialized.
    private async Task Run(Page page, string op)
    {
        if (_busy || _previewBusy)
            return;
        try
        {
            var a = Collect(page);
            Validate(a, op);
            a["op"] = op;
            Directory.CreateDirectory(LogFolder);
            _currentLog = Path.Combine(LogFolder, $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{TaskName}_{op}.log");
            _writer = new StreamWriter(_currentLog, false, new UTF8Encoding(false)) { AutoFlush = true };
            _cancelPath = Path.Combine(LogFolder, Guid.NewGuid() + ".cancel");
            a["cancel"] = _cancelPath;
            _visible.Clear();
            _progress.Value = 0;
            _stopping = false;
            SetBusy(true);
            _status.Text = "处理进行中";
            Append($"{TaskName} / {op}，日志：{_currentLog}", true);
            int ok = 0, bad = 0, outputs = 0;
            if (op == "import" || op == "export")
            {
                int exit = await WorkerClient.RunAsync("HalconWorker.exe", a,
                                                       line =>
                                                       {
                                                           if (line.StartsWith("PROGRESS "))
                                                           {
                                                               var n = line.Split(' ');
                                                               if (n.Length == 3 && int.TryParse(n[1], out int i) &&
                                                                   int.TryParse(n[2], out int total) && total > 0)
                                                               {
                                                                   _progress.Value = 100.0 * i / total;
                                                                   _status.Text = $"已处理 {i}/{total}";
                                                               }
                                                           }
                                                           else
                                                           {
                                                               if (line.StartsWith("FILE_OK "))
                                                                   ok++;
                                                               if (line.StartsWith("FILE_ERROR "))
                                                                   bad++;
                                                               Append(line);
                                                           }
                                                       });
                if (exit != 0 && !_stopping)
                {
                    Append($"转换进程退出码：{exit}。请检查日志及输出文件。", true);
                    throw new IOException("转换未完整完成，详见日志。");
                }
            }
            else
            {
                bool recursive = a.GetValueOrDefault("recursive") == "1";
                var files = await Task.Run(() => Files(a["images"], recursive));
                if (files.Count == 0)
                    throw new ArgumentException("未找到支持的图像文件");
                string Key(string file) => Path.ChangeExtension(Path.GetRelativePath(a["images"], file), null);
                var duplicates = files.GroupBy(Key, StringComparer.OrdinalIgnoreCase)
                                     .Where(g => g.Count() > 1)
                                     .Select(g => g.Key)
                                     .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var stemCounts =
                    files.GroupBy(x => Path.GetFileNameWithoutExtension(x), StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                int next = 0, completed = 0, limit = int.Parse(a["workers"], CultureInfo.InvariantCulture);
                // Each lane owns at most one worker process. One bad file does not poison the remaining queue.
                async Task Lane()
                {
                    while (!_stopping && next < files.Count)
                    {
                        int i = next++;
                        string img = files[i], stem = Path.GetFileNameWithoutExtension(img), key = Key(img);
                        _status.Text = $"已处理 {completed}/{files.Count}，并行上限 {limit}";
                        try
                        {
                            if (duplicates.Contains(key))
                                throw new IOException("同路径存在同名不同扩展图像，标签关联不明确");
                            string relative = Path.GetDirectoryName(Path.GetRelativePath(a["images"], img)) ?? "";
                            string label = Path.Combine(a["labels"], relative, stem + ".txt");
                            // For recursive legacy datasets with a flat label directory, only allow unambiguous
                            // fallback.
                            if (recursive && !File.Exists(label) && relative.Length > 0)
                            {
                                var flat = Path.Combine(a["labels"], stem + ".txt");
                                if (File.Exists(flat) && stemCounts[stem] == 1)
                                    label = flat;
                            }
                            var b = new Dictionary<string, string>(a) { { "image", img }, { "label", label } };
                            b["outImages"] = Path.Combine(a["outImages"], relative);
                            b["outLabels"] = Path.Combine(a["outLabels"], relative);
                            Directory.CreateDirectory(b["outImages"]);
                            Directory.CreateDirectory(b["outLabels"]);
                            int made = 0;
                            int exit = await WorkerClient.RunAsync(
                                "VisionWorker.exe", b,
                                line =>
                                {
                                    if ((line.StartsWith("OK ") || line.StartsWith("PARTIAL ")) &&
                                        int.TryParse(line[(line.IndexOf(' ') + 1)..], out int v))
                                        made = v;
                                    else
                                        Append($"{key}: {line}");
                                });
                            outputs += made;
                            if (exit == 0)
                            {
                                ok++;
                                Append($"成功：{key}，输出 {made}");
                            }
                            else if (!_stopping)
                            {
                                bad++;
                                Append($"失败：{key}（退出码 {exit}，已输出 {made} 对），继续下一文件。");
                            }
                        }
                        catch (Exception e)
                        {
                            bad++;
                            Append($"失败：{key}：{e.Message}");
                        }
                        completed++;
                        _progress.Value = completed * 100.0 / files.Count;
                        _status.Text = $"已处理 {completed}/{files.Count}，成功 {ok}，失败 {bad}";
                    }
                }
                await Task.WhenAll(Enumerable.Range(0, Math.Min(limit, files.Count))
                                       .Select(
                                           _ => Lane()));
            }
            _status.Text = _stopping ? "已停止" : $"结束：成功 {ok}，失败 {bad}";
            Append(
                $"{_status.Text}；{(op is "tile" or "augment"?$"输出 {outputs} 对图像/标签；":"")}详细日志保留在日志目录。",
                true);
        }
        catch (Exception e)
        {
            Append("任务错误：" + e.Message, true);
            _status.Text = "任务失败";
            MessageBox.Show(e.Message, "处理错误", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            try
            {
                _writer?.Dispose();
            }
            catch
            {
            }
            _writer = null;
            if (_cancelPath != null)
            {
                try
                {
                    File.Delete(_cancelPath);
                }
                catch
                {
                }
            }
            _cancelPath = null;
            SetBusy(false);
        }
    }
}
