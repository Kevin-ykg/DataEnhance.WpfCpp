using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace DataEnhance.Annotations;

public partial class AnnotationEditor
{
    private sealed record CopiedShape(AnnotationShape Shape, Size ImageSize, int ImageIndex);
    private readonly SmartLabel _smart = new();
    private CopiedShape? _copied;
    private AnnotationTool _tool;
    private bool _loadingModel, _closed;

    private void UpdateToolbar()
    {
        bool hasPhoto = !_loading && _image?.Photo != null;
        SelectTool.IsEnabled = DrawTool.IsEnabled = CanEdit;
        PanTool.IsEnabled = ActualSize.IsEnabled = FitView.IsEnabled = hasPhoto;
        LoadModel.IsEnabled = !_loading && !_loadingModel && !_predicting;
        SmartTool.IsEnabled = CanEdit && !_loadingModel;
        CopyShape.IsEnabled = CutShape.IsEnabled = CanEdit && _selected >= 0;
        PasteShape.IsEnabled = CanEdit && _copied != null;
        NextUnlabeled.IsEnabled = !_loading && _dataset != null && _imageIndex + 1 < _dataset.Images.Length;
        Brush ColorFor(AnnotationTool tool) => (Brush)FindResource(_tool == tool ? "Blue" : "IdleTool");
        SelectTool.Background = ColorFor(AnnotationTool.Select);
        DrawTool.Background = ColorFor(AnnotationTool.Draw);
        PanTool.Background = ColorFor(AnnotationTool.Pan);
        SmartTool.Background = ColorFor(AnnotationTool.Smart);
        PredictTool.Background = ColorFor(AnnotationTool.Model);
        LoadModel.ToolTip = _trainedModel?.Path ?? _smart.Model?.Folder ?? "加载训练模型或点提示模型";
        UpdatePredictionActions();
    }

    private void SetTool(AnnotationTool tool, bool focus = true)
    {
        if (_loading || _image?.Photo == null || (tool != AnnotationTool.Pan && !CanEdit))
            return;
        if (_tool != tool)
            _smart.Reset();
        _tool = tool;
        Surface.SetTool(tool);
        if (focus)
            Surface.Focus();
        UpdateButtons();
        ShowModeHint();
    }

    private void CopySelected()
    {
        if (!CanEdit || _selected < 0)
            return;
        _copied = new(_shapes[_selected], ImageSize, _imageIndex);
        try
        {
            Clipboard.SetText(YoloAnnotationFile.Serialize([_copied.Shape], ImageSize, _dataset!.Options).TrimEnd());
        }
        catch (ExternalException) { /* 当前数据集内的对象剪贴板仍可使用。 */ }
        UpdateButtons();
        ShowNote("已复制对象，可在当前数据集的其他图像中粘贴。");
    }

    private void CutSelected()
    {
        CopySelected();
        DeleteSelected();
    }

    private void PasteCopied()
    {
        if (!CanEdit || _copied is not CopiedShape copy)
            return;
        var shape = copy.Shape;
        Size size = ImageSize;
        double scale = Math.Min(size.Width / copy.ImageSize.Width, size.Height / copy.ImageSize.Height);
        var center = new Point(shape.Vertices.Average(p => p.X), shape.Vertices.Average(p => p.Y));
        var target = new Point(center.X / copy.ImageSize.Width * size.Width, center.Y / copy.ImageSize.Height * size.Height);
        if (_imageIndex == copy.ImageIndex)
            target += new Vector(8, 8);
        Point[] points = shape.Vertices.Select(p => target + (p - center) * scale).ToArray();
        points = AnnotationGeometry.Move(points, new Vector(), size);
        if (!AnnotationGeometry.IsEditableShape(_dataset!.Options.Task, points, size))
        {
            ShowNote("复制的轮廓在当前图像尺寸下无效。", true);
            return;
        }
        Surface.CancelDraft();
        var added = shape with { Vertices = points, AngleFormat = _useAngles, OriginalCoordinates = null };
        Commit([.. _shapes, added], _shapes.Length);
        SetTool(AnnotationTool.Select);
    }

    private async Task ActivateSmartLabel()
    {
        if (!CanEdit || _loadingModel)
            return;
        if (_smart.Model != null)
        {
            SetTool(AnnotationTool.Smart);
            return;
        }
        if (SlimSamModel.ModelAvailable(SlimSamModel.BundledFolder))
            await PrepareModel(SlimSamModel.BundledFolder);
        else
            await BrowseModel();
    }

    private async Task BrowseModel()
    {
        var dialog = new OpenFolderDialog { Title = "选择 SlimSAM ONNX 模型目录" };
        string? last = _smart.Model?.Folder;
        if (last != null)
            dialog.InitialDirectory = last;
        else if (SlimSamModel.ModelAvailable(SlimSamModel.BundledFolder))
            dialog.InitialDirectory = SlimSamModel.BundledFolder;
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            await PrepareModel(dialog.FolderName);
    }

    private async Task PrepareModel(string folder)
    {
        _loadingModel = true;
        _smart.Reset();
        UpdateButtons();
        ShowNote("正在加载本地 ONNX 模型…");
        try
        {
            var model = await Task.Run(() => new SlimSamModel(folder));
            if (_closed)
            {
                model.Dispose();
                return;
            }
            _smart.SetModel(model);
            SetTool(AnnotationTool.Smart);
            ShowNote(CanEdit ? "模型已加载。悬停显示候选轮廓，单击采纳为当前类别。" : "模型已加载。打开图像即可使用智能标注。");
        }
        catch (Exception ex)
        {
            ShowNote("加载模型失败 · " + ex.Message, true);
        }
        finally
        {
            _loadingModel = false;
            UpdateButtons();
        }
    }

    private void OnPointer(Point? point)
    {
        if (ShowCrosshair.IsChecked == true)
            CursorValue.Text = point.HasValue ? $"{point.Value.X:F0}, {point.Value.Y:F0} px" : "";
        if (_tool != AnnotationTool.Smart || _loadingModel || !CanEdit)
            return;
        if (point is Point position && _image?.Photo != null)
            _smart.Aim(_image.Photo, _dataset!.Options.Task, position);
        else if (_smart.Reset())
            ShowModeHint();
    }

    private void AcceptSmartLabel(Point point, double tolerance)
    {
        if (!CanEdit || _tool != AnnotationTool.Smart)
            return;
        if (_smart.At(point, tolerance) is Point[] shape)
        {
            _smart.Reset();
            UpdateGeometry(-1, shape);
        }
        else
        {
            OnPointer(point);
            ShowNote("在目标上悬停，候选轮廓出现后单击采纳。");
        }
    }

    internal void ReleaseSmartLabel()
    {
        _closed = true;
        _smart.SetModel(null);
        _trainedModel?.Dispose();
    }

    private void Visibility_Click(object sender, RoutedEventArgs e)
    {
        Surface.SetVisibilityOptions(ShowShapes.IsChecked == true, ShowLabels.IsChecked == true, ShowCrosshair.IsChecked == true);
        if (ShowCrosshair.IsChecked != true)
            CursorValue.Text = "";
    }

    private async void NextUnlabeled_Click(object sender, RoutedEventArgs e)
    {
        if (_dataset == null)
            return;
        int index = Array.FindIndex(_dataset.Images, _imageIndex + 1, image => !image.HasLabel);
        if (index < 0)
            ShowNote("后续图像均已有标签。");
        else
            await Navigate(index);
    }

    private async void SmartTool_Click(object sender, RoutedEventArgs e) => await ActivateSmartLabel();
    private async void LoadModel_Click(object sender, RoutedEventArgs e) => await BrowseModel();
    private void PanTool_Click(object sender, RoutedEventArgs e) => SetTool(AnnotationTool.Pan);
    private void ActualSize_Click(object sender, RoutedEventArgs e) => Surface.ZoomActualSize();
    private void CopyShape_Click(object sender, RoutedEventArgs e) => CopySelected();
    private void CutShape_Click(object sender, RoutedEventArgs e) => CutSelected();
    private void PasteShape_Click(object sender, RoutedEventArgs e) => PasteCopied();
}
