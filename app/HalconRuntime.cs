using System.Diagnostics;
using System.IO;

namespace DataEnhance;

internal static class HalconRuntime
{
    internal const string Worker = "HalconWorker.exe";
    private const string Architecture = "x64-win64";

    internal static void Configure(ProcessStartInfo start)
    {
        string bundled = Path.Combine(AppContext.BaseDirectory, "halcon");
        string? installed = Environment.GetEnvironmentVariable("HALCONROOT");
        if (!HasLibraries(installed))
        {
            string manifest = Path.Combine(bundled, "sdk-root.txt");
            installed = File.Exists(manifest) ? File.ReadAllText(manifest).Trim() : null;
        }
        string? runtime = HasLibraries(bundled) ? bundled : HasLibraries(installed) ? installed : null;
        if (runtime == null)
            return;

        // 优先从发布包加载匹配的 DLL。HALCONROOT 仍可指向本机安装，以使用已部署的许可证。
        string licenseDirectory = Path.Combine(bundled, "license");
        start.Environment["HALCONROOT"] = Directory.Exists(licenseDirectory) || !HasLibraries(installed)
            ? runtime : installed!;
        start.Environment["HALCONARCH"] = Architecture;
        start.Environment["PATH"] = Bin(runtime) + Path.PathSeparator + start.Environment["PATH"];
    }

    private static string Bin(string root) => Path.Combine(root, "bin", Architecture);

    private static bool HasLibraries(string? root) => !string.IsNullOrWhiteSpace(root) &&
        File.Exists(Path.Combine(Bin(root), "halcon.dll")) && File.Exists(Path.Combine(Bin(root), "halconcpp.dll"));

    internal static string FailureMessage(int exit, string? diagnostic) => unchecked((uint)exit) switch
    {
        0xC0000135 => "HALCON 转换加载 DLL 失败。请保留发布目录中的 halcon 子目录，并确认 HALCON x64 与 VC++ 运行时已部署。",
        0xC000007B => "HALCON 转换加载了不匹配的 DLL。请检查 x64 运行时和 HALCON 版本。",
        0xC0000139 => "HALCON 转换无法找到 DLL 入口。请使用构建时匹配的 HALCON 版本。",
        _ => diagnostic ?? $"HALCON 转换进程退出，代码为 {exit}。"
    };
}
