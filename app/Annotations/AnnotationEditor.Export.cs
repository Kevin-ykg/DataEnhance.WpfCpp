using System.IO;
using System.Windows;

namespace DataEnhance.Annotations;

public partial class AnnotationEditor
{
    private string? _lastExportDirectory;

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || _dataset is not AnnotationDataset dataset)
            return;
        var dialog = new ExportAnnotations(dataset.Options.Task,
            _lastExportDirectory ?? Path.GetDirectoryName(dataset.Labels) ?? dataset.Labels) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true || dialog.Options is not ExportOptions options)
            return;
        _lastExportDirectory = options.Directory;

        // 当前画面使用内存中的已采纳对象，候选轮廓和未闭合草稿留在画布。
        ExportFrame? current = CanEdit && (Dirty || _snapshot?.Text != null)
            ? new(dataset.Images[_imageIndex], ImageSize, AnnotationExporter.ColorDepth(_image!.Photo!.Format), _shapes)
            : null;
        if (options.CurrentOnly && current == null)
        {
            ShowNote("当前图像没有可导出的标注记录。可先保存空标签。", true);
            return;
        }

        SetLoading(true, "正在导出标注…");
        try
        {
            var result = await Task.Run(() => AnnotationExporter.Export(dataset, current, options));
            ShowNote($"已导出 {result.Images} 张图像的标签和 {result.Objects} 个对象 · {result.Directory}");
        }
        catch (Exception ex)
        {
            ShowNote("导出失败 · " + ex.Message, true);
        }
        finally
        {
            SetLoading(false);
        }
    }
}
