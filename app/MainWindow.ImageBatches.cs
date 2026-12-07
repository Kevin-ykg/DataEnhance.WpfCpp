using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace DataEnhance;

public sealed partial class MainWindow
{
    private const int ChunkSize = 64;
    private sealed record ImageJob(int Id, string Key, string Image, string Label, string OutImages, string OutLabels);

    /// <summary>Amortize native startup over bounded chunks. Each lane has at most one
    /// child process, and each child decodes at most one image at a time.</summary>
    private async Task<(int Ok, int Bad, int Outputs)> RunImageBatches(Dictionary<string, string> a, List<string> files)
    {
        bool recursive = a.GetValueOrDefault("recursive") == "1";
        string Key(string file) => Path.ChangeExtension(Path.GetRelativePath(a["images"], file), null);
        var duplicates = files.GroupBy(Key, StringComparer.OrdinalIgnoreCase)
                             .Where(g => g.Count() > 1)
                             .Select(g => g.Key)
                             .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stemCounts = files.GroupBy(x => Path.GetFileNameWithoutExtension(x)!, StringComparer.OrdinalIgnoreCase)
                             .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        int next = 0, completed = 0, ok = 0, bad = 0, outputs = 0;
        int requested = int.Parse(a["workers"], CultureInfo.InvariantCulture);
        int limit = Math.Max(1, Math.Min(requested, Environment.ProcessorCount));
        Append(
            $"并行数：配置 {requested}，实际 {Math.Min(limit,files.Count)}（逻辑处理器 {Environment.ProcessorCount}）。");
        // Distribute even smaller jobs across lanes rather than giving one worker the entire list.
        int maxChunk = a["op"] == "augment" ? 32 : ChunkSize;
        int chunkSize = Math.Clamp((files.Count + limit - 1) / limit, 1, maxChunk);
        var refresh = Stopwatch.StartNew();
        void Report(bool force = false)
        {
            if (!force && refresh.ElapsedMilliseconds < 100)
                return;
            _progress.Value = completed * 100.0 / files.Count;
            if (!_stopping)
                _status.Text = $"已处理 {completed}/{files.Count}，成功 {ok}，失败 {bad}";
            refresh.Restart();
        }
        void Fail(string key, string reason)
        {
            bad++;
            completed++;
            Append($"失败：{key}：{reason}");
            Report();
        }

        async Task Lane()
        {
            var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (!_stopping && next < files.Count)
            {
                int begin = next, end = Math.Min(files.Count, next + chunkSize);
                next = end;
                var pending = new List<ImageJob>(end - begin);
                for (int i = begin; i < end && !_stopping; i++)
                {
                    if ((i - begin) % 8 == 0)
                        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                    if (_stopping)
                        break;
                    string img = files[i], key = Key(img);
                    try
                    {
                        if (duplicates.Contains(key))
                            throw new IOException("同路径存在同名不同扩展图像，标签关联不明确");
                        string relative = Path.GetDirectoryName(Path.GetRelativePath(a["images"], img)) ?? "";
                        string label = ResolveImageLabel(a, img, stemCounts);
                        string oi = Path.Combine(a["outImages"], relative), ol = Path.Combine(a["outLabels"], relative);
                        RequirePlainPath(img);
                        RequirePlainPath(label);
                        RequirePlainPath(oi);
                        RequirePlainPath(ol);
                        if (!directories.Contains(oi))
                        {
                            Directory.CreateDirectory(oi);
                            directories.Add(oi);
                        }
                        if (!directories.Contains(ol))
                        {
                            Directory.CreateDirectory(ol);
                            directories.Add(ol);
                        }
                        pending.Add(new ImageJob(i, key, img, label, oi, ol));
                    }
                    catch (Exception e)
                    {
                        Fail(key, e.Message);
                    }
                }

                // On a fatal native crash, FILE_BEGIN identifies the possibly partially written
                // image. Never retry that image automatically; restart only unstarted rows.
                while (pending.Count > 0 && !_stopping)
                {
                    string manifest = Path.Combine(LogFolder, Guid.NewGuid() + ".batch");
                    var finished = new HashSet<int>();
                    var jobs = pending.ToDictionary(x => x.Id);
                    int? active = null;
                    int exit = -1;
                    string? failure = null;
                    try
                    {
                        await File.WriteAllLinesAsync(
                            manifest,
                            pending.Select(j => string.Join('\t', j.Id.ToString(CultureInfo.InvariantCulture), j.Image,
                                                            j.Label, j.OutImages, j.OutLabels)),
                            new UTF8Encoding(false));
                        if (_stopping)
                            break;
                        var cmd = new Dictionary<string, string>(a) { { "manifest", manifest } };
                        exit = await WorkerClient.RunAsync(
                            "VisionWorker.exe", cmd,
                            line =>
                            {
                                if (line.StartsWith("FILE_BEGIN ") && int.TryParse(line[11..], out int id) &&
                                    jobs.ContainsKey(id))
                                {
                                    active = id;
                                    return;
                                }
                                if (line.StartsWith("FILE_RESULT "))
                                {
                                    var parts = line.Split(' ', 5);
                                    if (parts.Length >= 4 && int.TryParse(parts[1], out int done) &&
                                        jobs.TryGetValue(done, out var job) && int.TryParse(parts[3], out int made) &&
                                        made >= 0 && (parts[2] is "OK" or "ERROR" or "CANCEL") && finished.Add(done))
                                    {
                                        outputs += made;
                                        completed++;
                                        if (parts[2] == "OK")
                                        {
                                            ok++;
                                            Append($"成功：{job.Key}，输出 {made}");
                                        }
                                        else if (parts[2] == "ERROR")
                                        {
                                            bad++;
                                            Append(
                                                $"失败：{job.Key}，已输出 {made} 对：{(parts.Length==5?parts[4]:"处理失败")}");
                                        }
                                        else
                                            Append($"已取消：{job.Key}，已输出 {made} 对");
                                        if (active == done)
                                            active = null;
                                        Report();
                                        return;
                                    }
                                }
                                if (line != "BATCH_DONE")
                                    Append(active.HasValue && jobs.TryGetValue(active.Value, out var current)
                                               ? $"{current.Key}: {line}"
                                               : line);
                            });
                    }
                    catch (Exception ex)
                    {
                        failure = ex.Message;
                    }
                    finally
                    {
                        try
                        {
                            File.Delete(manifest);
                        }
                        catch
                        {
                        }
                    }
                    if (_stopping)
                        break;
                    if (active.HasValue && jobs.TryGetValue(active.Value, out var crashed) &&
                        finished.Add(active.Value))
                        Fail(crashed.Key, $"处理进程异常退出（{exit}），可能有部分输出，请检查；继续剩余文件。");
                    if (finished.Count == 0)
                    {
                        // No file ever began: infrastructure/protocol error. Fail this bounded
                        // chunk instead of restarting it indefinitely.
                        foreach (var job in pending)
                            Fail(job.Key, failure ?? $"批处理进程启动或协议错误（退出码 {exit}）");
                        break;
                    }
                    pending.RemoveAll(j => finished.Contains(j.Id));
                    if (pending.Count > 0)
                        Append($"处理进程结束（{exit}），重新启动处理剩余 {pending.Count} 张图像。");
                }
            }
        }
        await Task.WhenAll(Enumerable.Range(0, Math.Min(limit, files.Count))
                               .Select(
                                   _ => Lane()));
        Report(true);
        return (ok, bad, outputs);
    }
}
