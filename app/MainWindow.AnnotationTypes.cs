using System.Globalization;
using System.IO;

namespace DataEnhance;

public sealed partial class MainWindow
{
    private sealed class AnnotationTypeMismatchException(string message) : ArgumentException(message);

    private static string AnnotationTypeName(string task) => task switch
    {
        "Det" => "Det（目标检测）",
        "Seg" => "Seg（实例分割）",
        "Obb" => "Obb（旋转框）",
        _ => task
    };

    private static string AnnotationMismatch(string selected, string actual, string location) =>
        $"标注数据类型与左上角选择的任务类型不一致！\n当前选择：{AnnotationTypeName(selected)}\n" +
        $"检测到：{(actual == "Seg/Obb" ? "Seg 或 Obb（四点标注）" : AnnotationTypeName(actual))}\n" +
        $"位置：{location}\n请切换任务类型或检查标注数据后重试。";

    // YOLO four-point polygons are shared by Seg and Obb; field count alone cannot
    // distinguish them. Never reject a valid quadrilateral based on a guess.
    private static bool CheckAnnotationType(string label, string selected, string? cancel = null)
    {
        if (!File.Exists(label))
            return false; // existing missing-label policy remains authoritative
        bool quadrilateral = false;
        try
        {
            if (new FileInfo(label).Length > 64L * 1024 * 1024)
                return false; // native parser handles oversized files
            int lineNumber = 0;
            foreach (string line in File.ReadLines(label))
            {
                if (cancel != null && File.Exists(cancel))
                    return false;
                ++lineNumber;
                var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length == 0)
                    continue;
                // Malformed rows are not evidence of a different task type.
                if (!fields.All(f => double.TryParse(f, NumberStyles.Float, CultureInfo.InvariantCulture, out double n)
                                     && double.IsFinite(n)))
                    continue;
                string? actual = fields.Length switch
                {
                    5 => "Det",
                    6 => "Obb",
                    9 => "Seg/Obb",
                    >= 7 when fields.Length % 2 == 1 => "Seg",
                    _ => null
                };
                if (actual == null)
                    continue;
                if (actual == "Seg/Obb")
                {
                    if (selected is "Seg" or "Obb")
                    {
                        quadrilateral = true;
                        continue;
                    }
                }
                if (actual != selected)
                    throw new AnnotationTypeMismatchException(AnnotationMismatch(selected, actual, $"{label}，第 {lineNumber} 行"));
            }
        }
        catch (IOException) { /* existing per-file parser reports unreadable labels */ }
        catch (UnauthorizedAccessException) { }
        return quadrilateral;
    }

    private static string ResolveImageLabel(Dictionary<string, string> a, string image,
                                            IReadOnlyDictionary<string, int> stemCounts)
    {
        string relative = Path.GetDirectoryName(Path.GetRelativePath(a["images"], image)) ?? "";
        string stem = Path.GetFileNameWithoutExtension(image);
        string label = Path.Combine(a["labels"], relative, stem + ".txt");
        if (a.GetValueOrDefault("recursive") == "1" && relative.Length > 0 && !File.Exists(label))
        {
            string flat = Path.Combine(a["labels"], stem + ".txt");
            if (File.Exists(flat) && stemCounts[stem] == 1)
                label = flat;
        }
        return label;
    }

    private static bool CheckDatasetAnnotationTypes(Dictionary<string, string> a, List<string> files)
    {
        var stemCounts = files.GroupBy(x => Path.GetFileNameWithoutExtension(x)!, StringComparer.OrdinalIgnoreCase)
                             .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        bool ambiguous = false;
        foreach (string image in files)
        {
            if (File.Exists(a["cancel"]))
                break;
            string label = ResolveImageLabel(a, image, stemCounts);
            ambiguous |= CheckAnnotationType(label, a["task"], a["cancel"]);
        }
        return ambiguous;
    }

    private const string FourPointNotice = "四点标注可同时属于 Seg 或 Obb，仅凭 TXT 格式无法区分，请确认左上角任务类型。";
}
