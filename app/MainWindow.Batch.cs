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
            if (!a["classes"].EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("类别信息文件必须为 JSON 格式（class_info.json）。");
            ValidateClassInfo(a["classes"]);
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
        if (op == "tile")
        {
            int w = int.Parse(a["width"], CultureInfo.InvariantCulture),
                h = int.Parse(a["height"], CultureInfo.InvariantCulture);
            int ox = int.Parse(a["overlapX"], CultureInfo.InvariantCulture),
                oy = int.Parse(a["overlapY"], CultureInfo.InvariantCulture);
            if (ox >= w || oy >= h)
                throw new ArgumentException("水平重叠必须小于裁切宽度，垂直重叠必须小于裁切高度。");
        }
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
    private static void ValidateClassInfo(string path) => ReadClassInfo(path);

    private static Dictionary<int, string> ReadClassInfo(string path)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var ids = root.GetProperty("class_ids");
            var names = root.GetProperty("class_names");
            if (ids.ValueKind != System.Text.Json.JsonValueKind.Array ||
                names.ValueKind != System.Text.Json.JsonValueKind.Array || ids.GetArrayLength() == 0 ||
                ids.GetArrayLength() != names.GetArrayLength())
                throw new ArgumentException("class_ids 与 class_names 必须是非空且等长的数组。");
            var result = new Dictionary<int, string>();
            for (int i = 0; i < ids.GetArrayLength(); i++)
            {
                if (!ids[i].TryGetInt32(out int v) || v < 0 || result.ContainsKey(v))
                    throw new ArgumentException("class_ids 必须为非负、不重复的整数。");
                if (names[i].ValueKind != System.Text.Json.JsonValueKind.String)
                    throw new ArgumentException("class_names 必须为字符串数组。");
                result.Add(v, names[i].GetString()!);
            }
            return result;
        }
        catch (Exception e)
        {
            throw new ArgumentException("类别信息 JSON 无效：" + e.Message, e);
        }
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
            try
            {
                _writer?.Flush();
            }
            catch (IOException)
            { /* final dispose also flushes */
            }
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
        RefreshAllActions();
    }
    // This method and all Lane continuations execute on the WPF dispatcher. Only the
    // external worker processes perform CPU-heavy work, so counters and UI state are serialized.
    private async Task Run(Page page, string op)
    {
        if (_busy || _previewBusy || page.ExecutedTasks.Contains(TaskName))
            return;
        string runTask = TaskName;
        bool executed = false;
        var timer = Stopwatch.StartNew();
        try
        {
            var a = Collect(page);
            Validate(a, op);
            a["op"] = op;
            Directory.CreateDirectory(LogFolder);
            _currentLog = Path.Combine(LogFolder, $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{TaskName}_{op}.log");
            _writer = new StreamWriter(_currentLog, false, new UTF8Encoding(false)) { AutoFlush = false };
            _cancelPath = Path.Combine(LogFolder, Guid.NewGuid() + ".cancel");
            a["cancel"] = _cancelPath;
            _visible.Clear();
            _progress.Value = 0;
            _stopping = false;
            SetBusy(true);
            _status.Text = "处理进行中";
            Append($"{TaskName} / {op}，日志：{Path.GetFileName(_currentLog)}", true);
            int ok = 0, bad = 0, outputs = 0;
            if (op == "import" || op == "export")
            {
                executed = true;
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
                var files = await Task.Run(() => Files(a["images"], a.GetValueOrDefault("recursive") == "1"));
                if (files.Count == 0)
                    throw new ArgumentException("未找到支持的图像文件");
                executed = true;
                (ok, bad, outputs) = await RunImageBatches(a, files);
            }
            _status.Text = _stopping ? "已停止" : $"结束：成功 {ok}，失败 {bad}";
            Append(
                $"{_status.Text}；{(op is "tile" or "augment"?$"输出 {outputs} 对图像/标签；":"")}耗时 {timer.Elapsed.TotalSeconds:F2} 秒；详细日志保留在日志目录。",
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
            if (executed)
                page.ExecutedTasks.Add(runTask);
            SetBusy(false);
        }
    }
}
