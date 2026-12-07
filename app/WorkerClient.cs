using System.Diagnostics;
using System.IO;
using System.Text;

namespace DataEnhance;

/// <summary>
/// Managed/native protocol boundary. The native tool runs in its own process, so its C++
/// exceptions and fatal process failures cannot corrupt the WPF process. Arguments are passed
/// without a shell; Unicode paths and paths containing spaces are preserved.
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
        if (executable == "HalconWorker.exe")
        {
            string? root = Environment.GetEnvironmentVariable("HALCONROOT");
            if (!string.IsNullOrWhiteSpace(root))
                start.Environment["PATH"] = Path.Combine(root, "bin", "x64-win64") + ";" + start.Environment["PATH"];
        }

        using var process = new Process { StartInfo = start };
        if (!process.Start())
            throw new IOException("无法启动处理程序");

        // Drain both pipes concurrently, line by line. Reading stderr to the end into
        // a single string would grow memory if a third-party SDK emitted many diagnostics.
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
            // Observe an early pipe/callback failure immediately rather than waiting
            // indefinitely for the other pipe while a child keeps running.
            Task first = await Task.WhenAny(stdout, stderr);
            await first;
            await Task.WhenAll(stdout, stderr);
            await process.WaitForExitAsync();
            return process.ExitCode;
        }
        catch
        {
            // Only this owned worker is terminated if our pipe reader/callback fails.
            // Normal user cancellation remains cooperative via the marker file.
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
