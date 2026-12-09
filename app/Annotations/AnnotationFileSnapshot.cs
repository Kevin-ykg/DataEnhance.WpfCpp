using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace DataEnhance.Annotations;

/// <summary>保存前核对磁盘版本。Text 为 null 表示尚无文件，空字符串表示已保存负样本。</summary>
internal sealed record AnnotationFileSnapshot(string Path, string? Text)
{
    private const long MaxBytes = 64 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static AnnotationFileSnapshot Read(string path)
    {
        DatasetFiles.RequirePlainPath(path);
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > MaxBytes)
                throw new InvalidDataException($"标签文件超过 64 MB：{path}");
            using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: true);
            return new(path, reader.ReadToEnd());
        }
        catch (FileNotFoundException) { return new(path, null); }
        catch (DirectoryNotFoundException) { return new(path, null); }
    }

    internal AnnotationFileSnapshot Save(string text)
    {
        if (Utf8.GetByteCount(text) > MaxBytes)
            throw new InvalidDataException("保存后的标签文件将超过 64 MB。");
        DatasetFiles.RequirePlainPath(Path);
        string directory = System.IO.Path.GetDirectoryName(Path)!;
        Directory.CreateDirectory(directory);
        string temporary = System.IO.Path.Combine(directory, $".dataenhance-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, text, Utf8);
            ReplaceIfUnchanged(temporary);
            return new(Path, text);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private void ReplaceIfUnchanged(string temporary)
    {
        string pathKey = Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(Path.ToUpperInvariant())));
        using var gate = new Mutex(false, $@"Local\DataEnhance.Annotation.{pathKey}");
        bool acquired;
        try { acquired = gate.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired)
            throw new IOException($"另一个窗口正在保存此文件，请重试：{Path}");
        try
        {
            // 同一会话里的编辑窗口串行检查并替换，防止两个窗口都写入同一个旧版本。
            if (!string.Equals(Text, Read(Path).Text, StringComparison.Ordinal))
                throw new IOException($"文件在打开后已被修改，请保留当前编辑并处理磁盘变更：{Path}");
            File.Move(temporary, Path, overwrite: Text != null);
        }
        finally
        {
            gate.ReleaseMutex();
        }
    }
}
