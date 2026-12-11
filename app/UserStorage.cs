using System.IO;
using System.Text;

namespace DataEnhance;

/// <summary>运行日志、清单和个人配置放在可写的用户目录。发布目录提供程序和迁移来源。</summary>
internal static class UserStorage
{
    private static readonly object LogMigrationLock = new();
    private static bool _logsCopied;

    internal static string Root
    {
        get
        {
            string? custom = Environment.GetEnvironmentVariable("DATAENHANCE_USER_DIR");
            if (string.IsNullOrWhiteSpace(custom))
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                    Environment.SpecialFolderOption.DoNotVerify);
                if (!Path.IsPathFullyQualified(local))
                    throw new IOException("无法定位当前用户的 LocalAppData 目录。");
                return Path.Combine(local, "DataEnhance");
            }
            if (!Path.IsPathFullyQualified(custom))
                throw new ArgumentException("DATAENHANCE_USER_DIR 必须为绝对路径。");
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(custom));
        }
    }

    internal static string LogDirectory => Path.Combine(Root, "logs");
    private static string ConfigDirectory => Path.Combine(Root, "config");
    private static string PythonSetting => Path.Combine(ConfigDirectory, "python-path.txt");

    internal static void EnsureLogs()
    {
        string destination = LogDirectory;
        Directory.CreateDirectory(destination);
        lock (LogMigrationLock)
        {
            if (_logsCopied)
                return;
            string legacy = Path.Combine(AppContext.BaseDirectory, "logs");
            try
            {
                if (Directory.Exists(legacy) && !string.Equals(Path.GetFullPath(legacy), destination, StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var path in Directory.EnumerateFiles(legacy, "*.log",
                        new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }))
                        CopyLegacy(path, Path.Combine(destination, Path.GetFileName(path)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 旧安装目录可能已关闭访问。新任务仍使用用户日志目录。
            }
            _logsCopied = true;
        }
    }

    internal static string? ReadPython(string legacyConfig)
    {
        string setting = PythonSetting;
        if (!File.Exists(setting))
            CopyLegacy(legacyConfig, setting);
        if (File.Exists(setting))
            return File.ReadAllText(setting).Trim();
        // 一次迁移写入失败时，已有的只读配置仍可用。
        return File.Exists(legacyConfig) ? File.ReadAllText(legacyConfig).Trim() : null;
    }

    internal static void StorePython(string path)
    {
        string directory = ConfigDirectory;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $".python-path-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, path, new UTF8Encoding(false));
            File.Move(temporary, Path.Combine(directory, "python-path.txt"), overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static string EnsureYoloConfig()
    {
        string destination = Path.Combine(ConfigDirectory, "yolo");
        Directory.CreateDirectory(destination);
        string settings = Path.Combine("Ultralytics", "settings.json");
        CopyLegacy(Path.Combine(Path.GetTempPath(), "DataEnhance-Yolo", settings), Path.Combine(destination, settings));
        return destination;
    }

    private static void CopyLegacy(string source, string destination)
    {
        if (File.Exists(destination) || !File.Exists(source))
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            // 新旧版本可同时存在，迁移只复制尚未存在的文件。
            File.Copy(source, destination, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
