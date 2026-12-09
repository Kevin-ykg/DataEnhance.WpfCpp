using System.Windows;
using System.Windows.Controls.Primitives;

namespace DataEnhance;

public sealed partial class MainWindow
{
    private double? _logHeight, _previewHeight;

    private void UpdateWorkspaceLayout()
    {
        bool annotating = ReferenceEquals(_tabs.SelectedItem, _annotationTab);
        _taskPanel.Visibility = annotating ? Visibility.Collapsed : Visibility.Visible;
        _obb.Visibility = !annotating && TaskName == "Obb" ? Visibility.Visible : Visibility.Collapsed;
        _processingPanel.Visibility = annotating ? Visibility.Collapsed : Visibility.Visible;
        if (annotating)
            _annotationEditor.SetTaskDefaults(_task.SelectedIndex, _angle.SelectedIndex == 1, _format.SelectedIndex == 1);
    }

    // 布局值使用 WPF 逻辑像素。拖动结果随窗口高度重新限制，以保持操作区可见。
    private void ApplyResponsiveLayout()
    {
        if (ActualHeight <= 0)
            return;
        _log.Height = _logHeight.HasValue
            ? Math.Clamp(_logHeight.Value, 48, Math.Max(48, ActualHeight * .42))
            : Math.Clamp(ActualHeight * .14, 52, 150);
        _title.FontSize = ActualHeight < 650 ? 18 : 22;
        if (_previewFrame != null)
            _previewFrame.Height = _previewHeight.HasValue
                ? Math.Clamp(_previewHeight.Value, 100, Math.Max(100, ActualHeight * .9))
                : Math.Clamp(ActualHeight * .42, 140, 540);
    }

    private void ResizeLog_DragDelta(object sender, DragDeltaEventArgs e)
    {
        _logHeight = _log.Height - e.VerticalChange;
        ApplyResponsiveLayout();
        _logHeight = _log.Height;
    }

    private void ResizePreview_DragDelta(object sender, DragDeltaEventArgs e)
    {
        _previewHeight = _previewFrame.Height + e.VerticalChange;
        ApplyResponsiveLayout();
        _previewHeight = _previewFrame.Height;
    }
}
