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
        if (options.CurrentOnly && BatchReviewIncomplete && Dirty)
        {
            ShowNote("请完成当前图像的候选复核后再导出。");
            return;
        }

        // 批量复核中尚未确认的编辑不进入导出快照。
        ExportFrame? current = CanEdit && ((Dirty && !BatchReviewIncomplete) || _snapshot?.Text != null)
            ? new(dataset.Images[_imageIndex], ImageSize, AnnotationExporter.ColorDepth(_image!.Photo!.Format),
                BatchReviewIncomplete ? _saved : _shapes)
            : null;
        if (options.CurrentOnly && current == null)
        {
            ShowNote("当前图像没有可导出的标注记录。可先保存空标签。", true);
            return;
        }

        var result = await RunDatasetOperation("导出", (progress, cancellation) =>
            AnnotationExporter.ExportWithProgress(dataset, current, options, progress, cancellation));
        if (result != null)
            ShowNote($"已导出 {result.Images} 张图像的标签和 {result.Objects} 个对象 · {result.Directory}");
    }
}
