using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;

namespace DataEnhance.Annotations;

internal static partial class AnnotationExporter
{
    // COCO 要求图像和对象位于不同的 JSON 数组。一次读取每张图的标签，
    // 将对象数组写入暂存流，最后按块合并，避免保留整批对象或二次解析源标签。
    private sealed class CocoWriter : IDisposable
    {
        private static readonly JsonWriterOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        private readonly FileStream _output, _spool;
        private readonly Utf8JsonWriter _images, _annotations;

        internal CocoWriter(string staging)
        {
            _output = new(Path.Combine(staging, "annotations.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                _spool = new(Path.Combine(staging, ".annotation-rows.tmp"), FileMode.CreateNew, FileAccess.ReadWrite,
                             FileShare.None, 64 * 1024, FileOptions.SequentialScan | FileOptions.DeleteOnClose);
                try
                {
                    _output.Write("{\"info\":{\"description\":\"DataEnhance\"},\"images\":"u8);
                    _images = new(_output, Options);
                    _annotations = new(_spool, Options);
                    _images.WriteStartArray();
                    _annotations.WriteStartArray();
                }
                catch
                {
                    _spool.Dispose();
                    throw;
                }
            }
            catch
            {
                _output.Dispose();
                throw;
            }
        }

        internal void Write(ExportFrame frame, AnnotationTask task, bool includeImages, int imageId, long annotationId,
                            CancellationToken cancellation)
        {
            string filename = includeImages ? Path.Combine("images", frame.Image.Name) : frame.Image.Name;
            _images.WriteStartObject();
            _images.WriteNumber("id", imageId);
            _images.WriteString("file_name", PortablePath(filename));
            _images.WriteNumber("width", (int)frame.Size.Width);
            _images.WriteNumber("height", (int)frame.Size.Height);
            _images.WriteEndObject();
            if (_images.BytesPending >= 64 * 1024)
                _images.Flush();

            bool detection = task == AnnotationTask.Det;
            foreach (var shape in frame.Shapes)
            {
                cancellation.ThrowIfCancellationRequested();
                Rect bounds = Bounds(shape.Vertices);
                _annotations.WriteStartObject();
                _annotations.WriteNumber("id", ++annotationId);
                _annotations.WriteNumber("image_id", imageId);
                _annotations.WriteNumber("category_id", CategoryId(shape.ClassId));
                _annotations.WriteNumber("iscrowd", 0);
                _annotations.WriteStartArray("bbox");
                _annotations.WriteNumberValue(bounds.X);
                _annotations.WriteNumberValue(bounds.Y);
                _annotations.WriteNumberValue(bounds.Width);
                _annotations.WriteNumberValue(bounds.Height);
                _annotations.WriteEndArray();
                _annotations.WriteNumber("area", detection ? bounds.Width * bounds.Height : PolygonArea(shape.Vertices));
                _annotations.WriteStartArray("segmentation");
                if (!detection)
                {
                    _annotations.WriteStartArray();
                    foreach (var point in shape.Vertices)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        _annotations.WriteNumberValue(point.X);
                        _annotations.WriteNumberValue(point.Y);
                        if (_annotations.BytesPending >= 64 * 1024)
                            _annotations.Flush();
                    }
                    _annotations.WriteEndArray();
                }
                _annotations.WriteEndArray();
                _annotations.WriteEndObject();
                if (_annotations.BytesPending >= 64 * 1024)
                    _annotations.Flush();
            }
        }

        internal void Complete(SortedDictionary<int, string> names, CancellationToken cancellation)
        {
            _images.WriteEndArray();
            _images.Flush();
            _annotations.WriteEndArray();
            _annotations.Flush();
            _spool.Position = 0;
            _output.Write(",\"annotations\":"u8);
            CopyCancelable(_spool, _output, cancellation);
            _output.Write(",\"categories\":"u8);
            using var categories = new Utf8JsonWriter(_output, Options);
            categories.WriteStartArray();
            foreach (int id in names.Keys)
            {
                cancellation.ThrowIfCancellationRequested();
                categories.WriteStartObject();
                categories.WriteNumber("id", CategoryId(id));
                categories.WriteString("name", Name(names, id));
                categories.WriteNumber("yolo_id", id);
                categories.WriteEndObject();
                if (categories.BytesPending >= 64 * 1024)
                    categories.Flush();
            }
            categories.WriteEndArray();
            categories.Flush();
            _output.Write("}"u8);
        }

        public void Dispose()
        {
            // 写入异常也会释放两条文件流，以便调用者回收暂存目录。
            try { _annotations.Dispose(); }
            finally
            {
                try { _images.Dispose(); }
                finally
                {
                    try { _spool.Dispose(); }
                    finally { _output.Dispose(); }
                }
            }
        }
    }
}
