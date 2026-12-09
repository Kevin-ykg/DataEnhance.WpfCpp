using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace DataEnhance.Annotations;

internal sealed record PromptMask(float[] Logits, int Width, int Height, int ScaledWidth, int ScaledHeight, Point Seed);

/// <summary>本地 SlimSAM 推理。编码结果与图像对应，连续点提示只运行解码器。</summary>
internal sealed class SlimSamModel : IDisposable
{
    internal const int InputSize = 1024;
    private static readonly float[] Mean = [.485f, .456f, .406f];
    private static readonly float[] Std = [.229f, .224f, .225f];
    private readonly InferenceSession _encoder, _decoder;
    private readonly object _sessionLock = new();
    private WeakReference<BitmapSource>? _cachedPhoto;
    private DenseTensor<float>? _embeddings, _positions;
    private int _width, _height;
    private bool _disposed;

    internal string Folder { get; }
    internal static string BundledFolder => Path.Combine(AppContext.BaseDirectory, "Models", "SlimSAM");

    internal SlimSamModel(string folder)
    {
        Folder = folder;
        using var options = new SessionOptions { IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) };
        _encoder = new InferenceSession(ModelFile(folder, "vision_encoder"), options);
        try
        {
            _decoder = new InferenceSession(ModelFile(folder, "prompt_encoder_mask_decoder"), options);
            try
            {
                Validate(_encoder.InputMetadata, "pixel_values", typeof(float), 4);
                Validate(_encoder.OutputMetadata, "image_embeddings", typeof(float), 4);
                Validate(_encoder.OutputMetadata, "image_positional_embeddings", typeof(float), 4);
                Validate(_decoder.InputMetadata, "image_embeddings", typeof(float), 4);
                Validate(_decoder.InputMetadata, "image_positional_embeddings", typeof(float), 4);
                Validate(_decoder.InputMetadata, "input_points", typeof(float), 4);
                Validate(_decoder.InputMetadata, "input_labels", typeof(long), 3);
                Validate(_decoder.OutputMetadata, "iou_scores", typeof(float), 3);
                Validate(_decoder.OutputMetadata, "pred_masks", typeof(float), 5);
            }
            catch
            {
                _decoder.Dispose();
                throw;
            }
        }
        catch
        {
            _encoder.Dispose();
            throw;
        }
    }

    private static string ModelFile(string folder, string name)
    {
        string quantized = Path.Combine(folder, name + "_quantized.onnx");
        string full = Path.Combine(folder, name + ".onnx");
        return File.Exists(quantized) ? quantized : File.Exists(full) ? full :
            throw new FileNotFoundException($"模型目录缺少 {name}.onnx 或 {name}_quantized.onnx。");
    }

    internal static bool ModelAvailable(string folder) => Directory.Exists(folder) &&
        (File.Exists(Path.Combine(folder, "vision_encoder_quantized.onnx")) ||
         File.Exists(Path.Combine(folder, "vision_encoder.onnx"))) &&
        (File.Exists(Path.Combine(folder, "prompt_encoder_mask_decoder_quantized.onnx")) ||
         File.Exists(Path.Combine(folder, "prompt_encoder_mask_decoder.onnx")));

    private static void Validate(IReadOnlyDictionary<string, NodeMetadata> metadata, string name, Type elementType, int rank)
    {
        if (!metadata.TryGetValue(name, out var node) || !node.IsTensor || node.ElementType != elementType ||
            node.Dimensions.Length != rank)
            throw new InvalidDataException($"模型接口不匹配：{name}。请选择 SlimSAM 的 ONNX 编码器和解码器。");
    }

    internal PromptMask? Predict(BitmapSource photo, Point target)
    {
        lock (_sessionLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_cachedPhoto == null || !_cachedPhoto.TryGetTarget(out var cached) || !ReferenceEquals(cached, photo))
                Encode(photo);

            var seed = new Point(Math.Clamp(target.X * _width / photo.PixelWidth, 0, _width - .001),
                                 Math.Clamp(target.Y * _height / photo.PixelHeight, 0, _height - .001));
            var points = new DenseTensor<float>(new float[] { (float)seed.X, (float)seed.Y }, [1, 1, 1, 2]);
            var labels = new DenseTensor<long>(new long[] { 1 }, [1, 1, 1]);
            using var outputs = _decoder.Run([
                NamedOnnxValue.CreateFromTensor("input_points", points),
                NamedOnnxValue.CreateFromTensor("input_labels", labels),
                NamedOnnxValue.CreateFromTensor("image_embeddings", _embeddings!),
                NamedOnnxValue.CreateFromTensor("image_positional_embeddings", _positions!)
            ]);
            var masks = outputs.Single(o => o.Name == "pred_masks").AsTensor<float>();
            float[] scores = outputs.Single(o => o.Name == "iou_scores").AsTensor<float>().ToArray();
            int width = masks.Dimensions[4], height = masks.Dimensions[3];
            if (masks.Dimensions[0] != 1 || masks.Dimensions[1] != 1 ||
                scores.Length != masks.Dimensions[2] || width != 256 || height != 256)
                throw new InvalidDataException("模型返回了不支持的掩码尺寸。");
            float[] allMasks = masks.ToArray();
            int area = width * height;
            // 与 OpenCV 的线性上采样对齐，在点击所在像素检查前景。
            double x = (Math.Floor(seed.X) + .5) * width / InputSize - .5;
            double y = (Math.Floor(seed.Y) + .5) * height / InputSize - .5;
            foreach (int i in Enumerable.Range(0, scores.Length).OrderByDescending(i => scores[i]))
            {
                var logits = allMasks.AsSpan(i * area, area);
                if (!float.IsFinite(scores[i]) || !(Sample(logits, x, y, width, height) > 0))
                    continue;
                return new(logits.ToArray(), width, height, _width, _height, seed);
            }
            return null;
        }
    }

    private static double Sample(ReadOnlySpan<float> mask, double x, double y, int width, int height)
    {
        x = Math.Clamp(x, 0, width - 1);
        y = Math.Clamp(y, 0, height - 1);
        int x0 = (int)x, y0 = (int)y;
        int x1 = Math.Min(x0 + 1, width - 1), y1 = Math.Min(y0 + 1, height - 1);
        double horizontal = x - x0, vertical = y - y0;
        double top = mask[y0 * width + x0] * (1 - horizontal) + mask[y0 * width + x1] * horizontal;
        double bottom = mask[y1 * width + x0] * (1 - horizontal) + mask[y1 * width + x1] * horizontal;
        return top * (1 - vertical) + bottom * vertical;
    }

    private void Encode(BitmapSource photo)
    {
        double ratio = (double)InputSize / Math.Max(photo.PixelWidth, photo.PixelHeight);
        int width = Math.Max(1, (int)(photo.PixelWidth * ratio + .5));
        int height = Math.Max(1, (int)(photo.PixelHeight * ratio + .5));
        BitmapSource resized = new TransformedBitmap(photo,
            new ScaleTransform((double)width / photo.PixelWidth, (double)height / photo.PixelHeight));
        resized = new FormatConvertedBitmap(resized, PixelFormats.Rgb24, null, 0);
        width = Math.Min(resized.PixelWidth, InputSize);
        height = Math.Min(resized.PixelHeight, InputSize);
        var pixels = new byte[width * height * 3];
        resized.CopyPixels(new Int32Rect(0, 0, width, height), pixels, width * 3, 0);
        // RGB 归一化后右侧和底部补零。原图点坐标按实际缩放宽高换算。
        const int plane = InputSize * InputSize;
        var input = new float[3 * plane];
        for (int channel = 0; channel < 3; channel++)
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    input[channel * plane + y * InputSize + x] =
                        (pixels[(y * width + x) * 3 + channel] / 255f - Mean[channel]) / Std[channel];
        using var outputs = _encoder.Run([
            NamedOnnxValue.CreateFromTensor("pixel_values", new DenseTensor<float>(input, [1, 3, InputSize, InputSize]))
        ]);
        DenseTensor<float> Copy(string name)
        {
            var tensor = outputs.Single(o => o.Name == name).AsTensor<float>();
            return new(tensor.ToArray(), tensor.Dimensions);
        }
        _embeddings = Copy("image_embeddings");
        _positions = Copy("image_positional_embeddings");
        _width = width;
        _height = height;
        _cachedPhoto = new(photo);
    }

    public void Dispose()
    {
        lock (_sessionLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _encoder.Dispose();
            _decoder.Dispose();
        }
    }
}
