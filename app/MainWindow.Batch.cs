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
    // Compare whole path components, including volume roots. Reject reparse points
    // rather than trusting a lexical comparison through junctions or symbolic links.
    private static bool ContainsPath(string parent, string child)
    {
        if (Same(parent, child))
            return true;
        return child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
                                StringComparison.OrdinalIgnoreCase);
    }
    private static bool Overlaps(string a, string b) => ContainsPath(a, b) || ContainsPath(b, a);
    private static void RequirePlainPath(string path)
    {
        for (string? current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); current != null;
             current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("不支持通过符号链接或目录联接处理数据：" + current);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
    private static void ValidateOutputDirectories(string images, string labels, string outImages, string outLabels)
    {
        foreach (string path in new[] { images, labels, outImages, outLabels })
            RequirePlainPath(path);
        foreach (string output in new[] { outImages, outLabels })
            foreach (string input in new[] { images, labels })
                if (Overlaps(output, input))
                    throw new ArgumentException("输入和输出目录不能相同或互相包含：" + output);
        if (Overlaps(outImages, outLabels))
            throw new ArgumentException("图像和标签输出目录必须分离，不能互相包含。");
    }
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
            RequirePlainPath(a["output"]);
            if (a["imageOverride"] != "" && Overlaps(a["imageOverride"], a["output"]))
                throw new ArgumentException("导出目录不能与原始图像目录重叠。");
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
            RequirePlainPath(a["output"]);
            Directory.CreateDirectory(Path.GetDirectoryName(a["output"])!);
            return;
        }
        a["outImages"] = FullOutput(a["outImages"]);
        a["outLabels"] = FullOutput(a["outLabels"]);
        ValidateOutputDirectories(a["images"], a["labels"], a["outImages"], a["outLabels"]);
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
    private void SetBusy(bool busy, Page? page = null)
    {
        _busy = busy;
        _activePage = busy ? page : null;
        UpdateInteractionState();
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
            SetBusy(true, page);
            _status.Text = "处理进行中";
            Append($"{TaskName} / {op}，日志：{Path.GetFileName(_currentLog)}", true);
            int ok = 0, bad = 0, outputs = 0, skipped = 0;
            List<string>? files = null;
            if (op != "export")
            {
                _status.Text = "正在检查标注数据类型...";
                files = await Task.Run(() => Files(a["images"], a.GetValueOrDefault("recursive") == "1"));
                if (files.Count == 0)
                    throw new ArgumentException("未找到支持的图像文件");
                if (op == "augment" && a.GetValueOrDefault("keepEmpty") == "0")
                {
                    int total = files.Count;
                    files = await Task.Run(() => files.Where(f => !Path.GetFileNameWithoutExtension(f)
                        .EndsWith("_empty", StringComparison.OrdinalIgnoreCase)).ToList());
                    skipped = total - files.Count;
                    Append($"跳过 _empty 后缀图像：{skipped} 张，本次待增强 {files.Count} 张。", true);
                    if (_stopping || files.Count == 0)
                    {
                        _status.Text = _stopping ? "已停止" : $"结束：全部 {skipped} 张图像已跳过，无需增强";
                        _progress.Value = _stopping ? 0 : 100;
                        Append(_status.Text, true);
                        return;
                    }
                }
                bool ambiguous = await Task.Run(() => CheckDatasetAnnotationTypes(a, files));
                if (ambiguous)
                    Append("提示：" + FourPointNotice, true);
                if (_stopping)
                {
                    _status.Text = "已停止";
                    Append("已停止标注类型检查，未开始处理。", true);
                    return;
                }
            }
            if (op == "import" || op == "export")
            {
                string? mismatch = null;
                executed = true;
                int exit = await WorkerClient.RunAsync("HalconWorker.exe", a,
                                                       line =>
                                                       {
                                                           if (line.StartsWith("TASK_MISMATCH "))
                                                           {
                                                               var parts = line.Split(' ', 4);
                                                               if (parts.Length == 4)
                                                                   mismatch = AnnotationMismatch(parts[1], parts[2], parts[3]);
                                                           }
                                                           else if (line.StartsWith("PROGRESS "))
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
                if (mismatch != null)
                {
                    executed = false;
                    throw new ArgumentException(mismatch);
                }
                if (exit != 0 && !_stopping)
                {
                    Append($"转换进程退出码：{exit}。请检查日志及输出文件。", true);
                    throw new IOException("转换未完整完成，详见日志。");
                }
            }
            else
            {
                executed = true;
                (ok, bad, outputs) = await RunImageBatches(a, files!);
            }
            _status.Text = _stopping ? "已停止" : $"结束：成功 {ok}，失败 {bad}{(skipped > 0 ? $"，跳过 {skipped}" : "")}";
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
