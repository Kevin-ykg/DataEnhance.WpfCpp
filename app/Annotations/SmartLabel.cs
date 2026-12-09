using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DataEnhance.Annotations;

internal sealed class SmartLabel
{
    private sealed record Request(SlimSamModel Model, BitmapSource Image, AnnotationTask Task, Point Target);

    private readonly DispatcherTimer _settle = new() { Interval = TimeSpan.FromMilliseconds(140) };
    private Request? _latest;
    private bool _ready, _running;
    private Point[]? _proposal;
    internal SlimSamModel? Model { get; private set; }
    internal event Action<Point[]?>? ProposalChanged;
    internal event Action<string>? Failed;
    internal event Action<string>? StatusChanged;

    internal SmartLabel() => _settle.Tick += (_, _) =>
    {
        _settle.Stop();
        _ready = true;
        _ = RunLatest();
    };

    internal void SetModel(SlimSamModel? next)
    {
        Reset();
        var previous = Model;
        Model = next;
        if (previous != null)
            _ = Task.Run(previous.Dispose);
    }

    internal void Aim(BitmapSource image, AnnotationTask task, Point point)
    {
        if (Model == null)
            return;
        if (_latest is Request old && ReferenceEquals(old.Image, image) &&
            (old.Target - point).LengthSquared < 4)
            return;
        Reset();
        _latest = new(Model, image, task, point);
        _settle.Start();
    }

    internal bool Reset()
    {
        bool hadTarget = _latest != null;
        _settle.Stop();
        _latest = null;
        _ready = false;
        if (_proposal != null)
        {
            _proposal = null;
            ProposalChanged?.Invoke(null);
        }
        return hadTarget;
    }

    internal Point[]? At(Point point, double tolerance) =>
        _latest is Request request && (request.Target - point).Length <= tolerance ? _proposal : null;

    private async Task RunLatest()
    {
        if (_running || !_ready || _latest is not Request request)
            return;
        _running = true;
        _ready = false;
        try
        {
            StatusChanged?.Invoke("正在生成候选轮廓…");
            var mask = await Task.Run(() => request.Model.Predict(request.Image, request.Target));
            // 每次只跑一个请求。鼠标移动、切图或换模型后，旧结果不进入画布。
            if (!ReferenceEquals(_latest, request))
                return;
            if (mask == null)
            {
                StatusChanged?.Invoke("当前位置没有候选轮廓。");
                return;
            }
            var shape = await Trace(mask, request);
            if (ReferenceEquals(_latest, request))
            {
                _proposal = shape;
                if (shape != null)
                    ProposalChanged?.Invoke(shape);
                else
                    StatusChanged?.Invoke("当前位置没有可用的标注轮廓。");
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_latest, request))
                Failed?.Invoke(ex.Message);
        }
        finally
        {
            _running = false;
            if (_ready)
                _ = RunLatest();
        }
    }

    private static async Task<Point[]?> Trace(PromptMask mask, Request request)
    {
        string path = Path.Combine(Path.GetTempPath(), $"DataEnhance_mask_{Guid.NewGuid():N}.bin");
        try
        {
            // 文件中依次存放 float32 小端掩码值。原生 worker 负责连通域、轮廓与旋转框拟合。
            var bytes = new byte[mask.Logits.Length * sizeof(float)];
            Buffer.BlockCopy(mask.Logits, 0, bytes, 0, bytes.Length);
            await File.WriteAllBytesAsync(path, bytes);
            var args = new Dictionary<string, string>
            {
                ["op"] = "maskShape", ["task"] = request.Task.ToString(), ["mask"] = path,
                ["maskWidth"] = Format(mask.Width), ["maskHeight"] = Format(mask.Height),
                ["scaledWidth"] = Format(mask.ScaledWidth), ["scaledHeight"] = Format(mask.ScaledHeight),
                ["width"] = Format(request.Image.PixelWidth), ["height"] = Format(request.Image.PixelHeight),
                ["seedX"] = Format(mask.Seed.X), ["seedY"] = Format(mask.Seed.Y)
            };
            string? row = null, error = null;
            int exit = await WorkerClient.RunAsync("VisionWorker.exe", args, line =>
            {
                if (line.StartsWith("SHAPE ")) row = line[6..];
                if (line.StartsWith("ERROR ")) error = line[6..];
            });
            if (exit != 0)
                throw new IOException(error ?? $"掩码处理进程退出，代码为 {exit}。");
            if (row == null)
                return null;
            double[] coords = row.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(value => double.Parse(value, CultureInfo.InvariantCulture)).ToArray();
            var points = new Point[coords.Length / 2];
            for (int i = 0; i < points.Length; i++)
                points[i] = new(coords[2 * i], coords[2 * i + 1]);
            return AnnotationGeometry.IsEditableShape(request.Task, points,
                new Size(request.Image.PixelWidth, request.Image.PixelHeight)) ? points : null;
        }
        finally
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string Format(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
