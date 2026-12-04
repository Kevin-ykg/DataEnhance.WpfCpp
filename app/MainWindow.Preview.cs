using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace DataEnhance;

public sealed partial class MainWindow
{
    // Lock the task selector and tabs before scanning a directory, not only before
    // showing the image. This prevents the task or path from changing mid-enumeration.
    private void SetPreviewBusy(bool busy)
    {
        _previewBusy = busy;
        _task.IsEnabled = !busy;
        _obb.IsEnabled = !busy;
        _tabs.IsEnabled = !busy;
    }

    private async Task LoadPreview()
    {
        if (_busy || _previewBusy)
            return;
        SetPreviewBusy(true);
        try
        {
            var a = Collect(_pages["preview"]);
            RequireDir(a["labels"]);
            var files = string.IsNullOrWhiteSpace(a["single"]) ? await Task.Run(() => Files(RequireDir(a["images"])))
                                                               : new List<string> { RequireFile(a["single"]) };
            _previewFiles.Clear();
            _previewFiles.AddRange(files);
            if (_previewFiles.Count == 0)
                throw new IOException("没有可浏览图像");
            _previewIndex = 0;
            await ShowPreviewCore();
        }
        catch (Exception ex)
        {
            _previewFiles.Clear();
            _image.Source = null;
            _previewInfo.Text = ex.Message;
            Append(ex.Message, true);
        }
        finally
        {
            SetPreviewBusy(false);
        }
    }

    private async Task MovePreview(int delta)
    {
        if (_busy || _previewBusy || _previewFiles.Count == 0)
            return;
        int next = Math.Clamp(_previewIndex + delta, 0, _previewFiles.Count - 1);
        if (next == _previewIndex)
            return;
        _previewIndex = next;
        await ShowPreview();
    }

    private async Task ShowPreview()
    {
        if (_busy || _previewBusy || _previewFiles.Count == 0)
            return;
        SetPreviewBusy(true);
        try
        {
            await ShowPreviewCore();
        }
        finally
        {
            SetPreviewBusy(false);
        }
    }

    /// <summary>Render only the current image through the isolated native worker.
    /// OnLoad + Freeze releases the temporary file and avoids retaining file handles.</summary>
    private async Task ShowPreviewCore()
    {
        string temp = Path.Combine(Path.GetTempPath(), "DataEnhance_" + Guid.NewGuid() + ".png");
        _image.Source = null;
        var file = _previewFiles[_previewIndex];
        try
        {
            var a = Collect(_pages["preview"]);
            a["op"] = "preview";
            a["image"] = file;
            a["label"] = Path.Combine(a["labels"], Path.GetFileNameWithoutExtension(file) + ".txt");
            a["preview"] = temp;
            a["missingEmpty"] = "1";
            int count = 0;
            _previewInfo.Text = $"{_previewIndex+1}/{_previewFiles.Count}  {Path.GetFileName(file)}  加载中...";
            int exit = await WorkerClient.RunAsync("VisionWorker.exe", a,
                                                   line =>
                                                   {
                                                       if (line.StartsWith("OBJECTS "))
                                                           int.TryParse(line[8..], out count);
                                                       else
                                                           Append(line);
                                                   });
            if (exit != 0)
                throw new IOException("预览失败；见日志");
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(temp);
            image.EndInit();
            image.Freeze();
            _image.Source = image;
            _previewInfo.Text =
                $"{_previewIndex+1}/{_previewFiles.Count}  {Path.GetFileName(file)}  | 对象：{count} | {(File.Exists(a["label"])?"已找到标注":"未找到标签")}";
        }
        catch (Exception ex)
        {
            _previewInfo.Text = $"{_previewIndex+1}/{_previewFiles.Count}  {Path.GetFileName(file)}  {ex.Message}";
            Append(ex.Message, true);
        }
        finally
        {
            try
            {
                File.Delete(temp);
            }
            catch
            {
            }
        }
    }
}
