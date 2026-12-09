using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;

namespace DataEnhance;

public sealed partial class MainWindow
{
    // 在 UI 线程读取表单快照。数字按固定区域格式写入，确保 native worker 在不同区域设置下得到相同值。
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
    // 创建输出目录前检查路径组合与参数范围，避免失败后留下半配对的数据。
    private void Validate(Dictionary<string, string> a, string op)
    {
        if (op == "export")
        {
            a["hdict"] = DatasetFiles.RequireFile(a["hdict"]);
            a["output"] = DatasetFiles.NormalizeOutputPath(a["output"]);
            if (a["imageOverride"] != "")
                a["imageOverride"] = DatasetFiles.RequireDirectory(a["imageOverride"]);
            DatasetFiles.RequirePlainPath(a["output"]);
            if (a["imageOverride"] != "" && DatasetFiles.Overlaps(a["imageOverride"], a["output"]))
                throw new ArgumentException("导出目录不能与原始图像目录重叠。");
            Directory.CreateDirectory(a["output"]);
            return;
        }
        a["images"] = DatasetFiles.RequireDirectory(a["images"]);
        a["labels"] = DatasetFiles.RequireDirectory(a["labels"]);
        if (op == "import")
        {
            a["classes"] = DatasetFiles.RequireFile(a["classes"]);
            if (!a["classes"].EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("类别信息文件必须为 JSON 格式（class_info.json）。");
            DatasetFiles.ReadClassInfo(a["classes"]);
            a["output"] = DatasetFiles.NormalizeOutputPath(a["output"]);
            if (!a["output"].EndsWith(".hdict", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("输出文件扩展名必须为 .hdict");
            if (File.Exists(a["output"]))
                throw new IOException("输出文件已存在，请指定新文件名。");
            DatasetFiles.RequirePlainPath(a["output"]);
            Directory.CreateDirectory(Path.GetDirectoryName(a["output"])!);
            return;
        }
        a["outImages"] = DatasetFiles.NormalizeOutputPath(a["outImages"]);
        a["outLabels"] = DatasetFiles.NormalizeOutputPath(a["outLabels"]);
        DatasetFiles.ValidateOutputDirectories(a["images"], a["labels"], a["outImages"], a["outLabels"]);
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
    // 磁盘记录完整日志，界面只保留限长且限频刷新的尾部。日志写入失败时仍可处理图像。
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
    // 批处理协程在 Dispatcher 上合并结果。耗时的图像计算在独立进程执行，界面计数可以顺序更新。
    private async Task Run(Page page, string op)
    {
        if (_busy || _previewBusy || _checkingHalcon || page.ExecutedTasks.Contains(TaskName))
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
                files = await Task.Run(() => DatasetFiles.ListImages(a["images"], a.GetValueOrDefault("recursive") == "1"));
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
                string? mismatch = null, diagnostic = null;
                executed = true;
                int exit = await WorkerClient.RunAsync(HalconRuntime.Worker, a,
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
                                                               if (line.StartsWith("ERROR "))
                                                                   diagnostic = line[6..];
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
                    if (exit < 0 || diagnostic?.StartsWith("HALCON:") == true ||
                        diagnostic?.StartsWith("当前转换程序未链接") == true)
                        executed = false;
                    throw new IOException(HalconRuntime.FailureMessage(exit, diagnostic));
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

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _stopping = true;
        _cancel.IsEnabled = false;
        _status.Text = "正在停止（等待安全检查点）";
        if (_cancelPath == null)
            return;
        try
        {
            // 各个 worker 在样本边界读取同一个标记，允许完成正在提交的图像与标签。
            File.WriteAllText(_cancelPath, "cancel");
        }
        catch (Exception ex)
        {
            _stopping = false;
            _cancel.IsEnabled = true;
            _status.Text = "停止请求失败，请重试";
            Append("停止标记写入失败：" + ex.Message, true);
        }
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(LogFolder);
            Process.Start(new ProcessStartInfo(LogFolder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "日志目录");
        }
    }
}
