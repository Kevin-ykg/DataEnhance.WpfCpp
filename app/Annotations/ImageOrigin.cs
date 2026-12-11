using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace DataEnhance.Annotations;

internal sealed record ImageOrigin(string OriginalSha256, string OriginalImage, string ParentImage, string Operation)
{
    private const string Version = "dataenhance-origin-v1";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex LegacySuffix = new(@"(_x[0-9]+_y[0-9]+|_aug[0-9]+)(_empty)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string Sidecar(string image) => image + ".origin.tsv";

    internal static ImageOrigin Read(string image, string fileSha256)
    {
        string path = Sidecar(image);
        if (!File.Exists(path))
        {
            if (LegacySuffix.IsMatch(Path.GetFileNameWithoutExtension(image)))
                throw new InvalidDataException($"旧版派生图缺少来源记录，请从原图重新裁切或增强：{image}");
            return new(fileSha256, image, image, "original");
        }

        DatasetFiles.RequirePlainPath(path);
        using var stream = File.OpenRead(path);
        if (stream.Length > 256 * 1024)
            throw new InvalidDataException($"来源记录过大：{path}");
        using var reader = new StreamReader(stream, Utf8);
        string[]? row = reader.ReadLine()?.Split('\t');
        if (row != null && row.Length == 5 && row[0] == Version && row[1] == "unknown")
            throw new InvalidDataException($"派生图的原图来源未知，请从原图重新裁切或增强：{image}");
        if (row == null || row.Length != 5 || row[0] != Version || row[1].Length != 64 ||
            row[1].Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            !Path.IsPathFullyQualified(row[2]) || !Path.IsPathFullyQualified(row[3]) ||
            row[4] is not ("original" or "tile" or "augment" or "augment-copy") || reader.ReadLine() != null)
            throw new InvalidDataException($"来源记录无效：{path}");
        if (row[4] == "original" && row[1] != fileSha256)
            throw new InvalidDataException($"原图字节与来源记录不一致：{image}");
        return new(row[1], row[2], row[3], row[4]);
    }

    internal void Write(string image) => File.WriteAllText(Sidecar(image),
        string.Join('\t', Version, OriginalSha256, OriginalImage, ParentImage, Operation) + "\n", Utf8);
}
