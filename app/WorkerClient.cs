using System.Diagnostics;
using System.IO;
using System.Text;

namespace DataEnhance;

/// <summary>
/// 本机 worker 的进程边界。独立进程隔离原生故障，使用 ArgumentList 逐项传递 Unicode 路径和参数。
/// </summary>
internal static class WorkerClient
{
    public static async Task<int> RunAsync(string executable, IReadOnlyDictionary<string, string> arguments,
                                           Action<string> onLine)
    {
        string file = Path.Combine(AppContext.BaseDirectory, executable);
        if (!File.Exists(file))
            throw new FileNotFoundException("缺少处理程序：" + file);

        var start = new ProcessStartInfo(file) { UseShellExecute = false,
                                                 CreateNoWindow = true,
                                                 RedirectStandardOutput = true,
                                                 RedirectStandardError = true,
                                                 StandardOutputEncoding = Encoding.UTF8,
                                                 StandardErrorEncoding = Encoding.UTF8,
                                                 WorkingDirectory = AppContext.BaseDirectory };
        start.Environment["OPENCV_LOG_LEVEL"] = "WARN";
        foreach (var backend in new[] { "ONETBB", "TBB", "OPENMP" })
            start.Environment["OPENCV_PARALLEL_PRIORITY_" + backend] = "0";
        foreach (var (key, value) in arguments)
        {
            start.ArgumentList.Add(key);
            start.ArgumentList.Add(value);
        }
        if (executable == HalconRuntime.Worker)
            HalconRuntime.Configure(start);

        using var process = new Process { StartInfo = start };
        if (!process.Start())
            throw new IOException("无法启动处理程序");

        // 同时排空两个管道，避免任一缓冲区占满后阻塞子进程。批量输出时定期让出 Dispatcher。
        async Task ReadAsync(StreamReader reader, string prefix)
        {
            int lines = 0;
            while (await reader.ReadLineAsync() is string line)
            {
                onLine(prefix + line);
                if (++lines % 32 == 0)
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            }
        }

        try
        {
            Task stdout = ReadAsync(process.StandardOutput, "");
            Task stderr = ReadAsync(process.StandardError, "[stderr] ");
            // 任一读管道或回调出错时立即进入清理，避免另一个管道持续等待子进程。
            Task first = await Task.WhenAny(stdout, stderr);
            await first;
            await Task.WhenAll(stdout, stderr);
            await process.WaitForExitAsync();
            return process.ExitCode;
        }
        catch
        {
            // 此处只回收本次启动的进程。常规停止任务由标记文件通知各 worker。
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
            throw;
        }
    }
}
