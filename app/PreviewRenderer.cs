using System.IO;
using System.Windows.Media.Imaging;

namespace DataEnhance;

internal static class PreviewRenderer
{
    internal sealed record Frame(BitmapSource Image, int Objects, HashSet<int> ClassIds);

    internal static async Task<Frame> Render(string image, string label, string task, bool degrees,
                                            Action<string>? diagnostic = null)
    {
        DatasetFiles.RequirePlainPath(image);
        DatasetFiles.RequirePlainPath(label);
        string temp = Path.Combine(Path.GetTempPath(), $"DataEnhance_{Guid.NewGuid():N}.png");
        try
        {
            var args = new Dictionary<string, string>
            {
                ["op"] = "preview", ["image"] = image, ["label"] = label, ["task"] = task,
                ["degrees"] = degrees ? "1" : "0", ["preview"] = temp, ["missingEmpty"] = "1"
            };
            int count = 0;
            string? error = null;
            var ids = new HashSet<int>();
            int exit = await WorkerClient.RunAsync("VisionWorker.exe", args, line =>
            {
                if (line.StartsWith("OBJECTS "))
                    int.TryParse(line[8..], out count);
                else if (line.StartsWith("CLASS_ID ") && int.TryParse(line[9..], out int id))
                    ids.Add(id);
                else
                {
                    if (line.StartsWith("ERROR "))
                        error = line[6..];
                    diagnostic?.Invoke(line);
                }
            });
            if (exit != 0)
                throw new IOException(error ?? $"预览进程结束，退出码 {exit}。");
            var preview = await Task.Run(() =>
            {
                using var stream = File.OpenRead(temp);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            });
            return new(preview, count, ids);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
