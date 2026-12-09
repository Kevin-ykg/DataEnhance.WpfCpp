using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DataEnhance.Annotations;

public partial class AnnotationEditor : UserControl
{
    private sealed record ImageLoad(BitmapSource? Photo, YoloAnnotationFile? Labels, string? Error);
    private sealed record Category(int Id, string Name)
    {
        public string Caption => $"{Id} · {Name}";
    }
    private sealed record ObjectRow(string Caption, Brush Swatch);

    private AnnotationOptions _defaults = new("", "", "", AnnotationTask.Det, true, false, false);
    private AnnotationDataset? _dataset;
    private ImageLoad? _image;
    private AnnotationFileSnapshot? _snapshot;
    private AnnotationShape[] _shapes = [], _saved = [];
    private readonly List<AnnotationShape[]> _undo = new();
    private readonly Stack<AnnotationShape[]> _redo = new();
    private int _imageIndex = -1, _selected = -1, _classId;
    private bool _loading, _synchronizing, _useAngles;
    private bool Dirty => !ReferenceEquals(_shapes, _saved);
    private bool CanEdit => !_loading && _snapshot != null;
    private Size ImageSize => new(_image!.Photo!.PixelWidth, _image.Photo.PixelHeight);

    public AnnotationEditor()
    {
        InitializeComponent();
        Surface.ShapeSelected += index => SelectShape(index, true);
        Surface.GeometryChanged += UpdateGeometry;
        Surface.Note += message => ShowNote(message, true);
        Surface.ZoomChanged += zoom => ZoomValue.Text = $"缩放 {zoom:P0}";
        Surface.PointerChanged += OnPointer;
        Surface.AcceptProposal += AcceptSmartLabel;
        Surface.AcceptModelCandidate += AcceptModelCandidate;
        _smart.ProposalChanged += points =>
        {
            Surface.SetProposal(points);
            if (points != null)
                ShowNote("已生成候选轮廓，单击采纳为当前类别。");
            else if (_tool == AnnotationTool.Smart && CanEdit)
                ShowModeHint();
        };
        _smart.StatusChanged += message => ShowNote(message);
        _smart.Failed += error => ShowNote("预标注失败 · " + error, true);
        Unloaded += (_, _) =>
        {
            _smart.Reset();
            ClearModelCandidates();
            UpdateButtons();
        };
        UpdateButtons();
    }

    internal void SetTaskDefaults(int index, bool degrees, bool angles)
    {
        _defaults = _defaults with { Task = (AnnotationTask)Math.Max(0, index), Degrees = degrees, AngleOutput = angles };
    }

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenAnnotationDataset(_dataset?.Options ?? _defaults) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true || dialog.Options is not AnnotationOptions options || !ConfirmLeave())
            return;

        SetLoading(true, "正在扫描图像和读取标签…");
        bool opened = false;
        try
        {
            var (dataset, image) = await Task.Run(() =>
            {
                var next = AnnotationDataset.Open(options);
                return (next, ReadImage(next, 0));
            });
            _dataset = dataset;
            _copied = null;
            _classId = dataset.ClassNames.Keys.Order().FirstOrDefault(image.Labels?.Shapes.FirstOrDefault()?.ClassId ?? 0);
            _synchronizing = true;
            ImageList.ItemsSource = dataset.Images;
            _synchronizing = false;
            SetImage(0, image);
            opened = true;
        }
        catch (Exception ex)
        {
            ShowNote("打开失败 · " + ex.Message, true);
        }
        finally
        {
            SetLoading(false);
        }
        if (opened)
            StartAutomaticPrediction();
    }

    /// <summary>按原始像素和方向解码。完成后释放图像文件，标签解析失败时仍可查看图像。</summary>
    private static ImageLoad ReadImage(AnnotationDataset dataset, int index)
    {
        BitmapSource? photo = null;
        var file = dataset.Images[index];
        try
        {
            using (var stream = File.OpenRead(file.Path))
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
                photo = bitmap;
            }
            var labels = YoloAnnotationFile.Read(file.Label, new Size(photo.PixelWidth, photo.PixelHeight), dataset.Options);
            return new(photo, labels, null);
        }
        catch (Exception ex)
        {
            string problem = photo == null ? "无法读取图像" : "标签只读";
            return new(photo, null, $"{problem} · {ex.Message}");
        }
    }

    private async Task Navigate(int index)
    {
        if (_dataset == null || _loading || index < 0 || index >= _dataset.Images.Length || index == _imageIndex)
            return;
        if (!ConfirmLeave())
        {
            SyncImageSelection();
            return;
        }
        var dataset = _dataset;
        SetLoading(true, "正在读取图像…");
        try
        {
            SetImage(index, await Task.Run(() => ReadImage(dataset, index)));
        }
        finally
        {
            SetLoading(false);
        }
        StartAutomaticPrediction();
    }

    private void SetImage(int index, ImageLoad image)
    {
        _image = image;
        _imageIndex = index;
        _snapshot = image.Labels?.Snapshot;
        _shapes = _saved = image.Labels?.Shapes ?? [];
        _selected = -1;
        _undo.Clear();
        _redo.Clear();
        ClearModelCandidates();
        var options = _dataset!.Options;
        // 既有文件为单一旋转框编码时，沿用该编码添加对象。
        _useAngles = options.Task == AnnotationTask.Obb &&
            (_shapes.Length > 0 && _shapes.All(s => s.AngleFormat == _shapes[0].AngleFormat)
                ? _shapes[0].AngleFormat : options.AngleOutput);
        if (image.Labels != null)
            _dataset.Images[index].SetHasLabel(_snapshot!.Text != null);
        Surface.SetPhoto(image.Photo, options.Task, _snapshot != null);
        if ((_snapshot == null && _tool is AnnotationTool.Draw or AnnotationTool.Smart or AnnotationTool.Model) ||
            (_tool == AnnotationTool.Model && _trainedModel?.Task != options.Task))
            _tool = AnnotationTool.Select;
        Surface.SetTool(_tool);
        CanvasPlaceholder.Visibility = image.Photo == null ? Visibility.Visible : Visibility.Collapsed;
        CanvasPlaceholder.Text = "图像无法打开";
        if (image.Photo == null)
            ZoomValue.Text = "";
        ClassForm.IsExpanded = false;
        ActiveTask.Text = options.Task switch
        {
            AnnotationTask.Det => "Det · 矩形框",
            AnnotationTask.Seg => "Seg · 多边形",
            _ => _useAngles ? $"Obb · 中心 + 角度（{(options.Degrees ? "deg" : "rad")}）" : "Obb · 四点"
        };
        ActiveTask.ToolTip = $"标签目录：{_dataset.Labels}";
        (string icon, string hint) = options.Task switch
        {
            AnnotationTask.Det => ("RectangleIcon", "矩形 · R"),
            AnnotationTask.Seg => ("PolygonIcon", "多边形 · P"),
            _ => ("RotationIcon", "旋转框 · O")
        };
        DrawIcon.Data = (Geometry)FindResource(icon);
        DrawTool.ToolTip = hint;
        SyncImageSelection();
        RefreshOverlay();
        if (image.Error is string error)
            ShowNote(error, true);
        else
            ShowModeHint();
    }

    private void SyncImageSelection()
    {
        _synchronizing = true;
        ImageList.SelectedIndex = _imageIndex;
        if (ImageList.SelectedItem != null)
            ImageList.ScrollIntoView(ImageList.SelectedItem);
        _synchronizing = false;
    }

    private void SetLoading(bool loading, string? message = null)
    {
        _loading = loading;
        if (loading)
            _smart.Reset();
        Surface.IsEnabled = !loading;
        if (message != null)
            ShowNote(message);
        UpdateButtons();
    }

    private bool SaveCurrent()
    {
        if (!CanEdit)
            return false;
        if (Surface.HasDraft)
        {
            ShowNote("请先完成当前轮廓，或按 Esc 放弃草稿。", true);
            return false;
        }
        try
        {
            if (Dirty || _snapshot!.Text == null)
                _snapshot = _snapshot!.Save(YoloAnnotationFile.Serialize(_shapes, ImageSize, _dataset!.Options));
            _saved = _shapes;
            _dataset!.Images[_imageIndex].SetHasLabel(true);
            ShowNote(_shapes.Length == 0 ? "已保存空标签 · 当前图像已标记为负样本。" : "已保存到 " + _snapshot!.Path);
            UpdateButtons();
            return true;
        }
        catch (Exception ex)
        {
            ShowNote("保存失败 · " + ex.Message, true);
            return false;
        }
    }

    internal bool ConfirmLeave()
    {
        if (_loading)
            return false;
        var owner = Window.GetWindow(this) ?? Application.Current.MainWindow;
        if (Surface.HasDraft)
        {
            var answer = MessageBox.Show(owner, "当前轮廓尚未完成。放弃草稿并继续？", "未完成的轮廓",
                                         MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
                return false;
            Surface.CancelDraft();
            ShowModeHint();
        }
        bool autosave = AutoSave.IsChecked == true;
        if (!Dirty && !(autosave && _snapshot is { Text: null }))
            return true;
        if (!autosave)
        {
            var choice = MessageBox.Show(owner, "当前图像的标注已修改。保存后继续？\n选择“否”将放弃本次修改。",
                                         "保存图像标注", MessageBoxButton.YesNoCancel, MessageBoxImage.Question,
                                         MessageBoxResult.Yes);
            if (choice == MessageBoxResult.No)
                return true;
            if (choice != MessageBoxResult.Yes)
                return false;
        }
        bool saved = SaveCurrent();
        if (!saved)
            MessageBox.Show(owner, Notice.Text, "保存图像标注", MessageBoxButton.OK, MessageBoxImage.Warning);
        return saved;
    }

    internal bool ConfirmTabDeparture() => AutoSave.IsChecked != true || ConfirmLeave();

    private void UpdateGeometry(int index, Point[] points)
    {
        if (!CanEdit)
            return;
        if (index < 0)
        {
            Commit([.. _shapes, new AnnotationShape(_classId, points, _useAngles)], _shapes.Length);
        }
        else
        {
            var next = (AnnotationShape[])_shapes.Clone();
            next[index] = next[index] with { Vertices = points, OriginalCoordinates = null };
            Commit(next, index);
        }
        ShowModeHint();
    }

    private void Commit(AnnotationShape[] shapes, int selection)
    {
        _undo.Add(_shapes);
        if (_undo.Count > 50)
            _undo.RemoveAt(0);
        _redo.Clear();
        _shapes = shapes;
        SelectShape(selection, scroll: true, rebuild: true);
    }

    private void SelectShape(int index, bool scroll = false, bool rebuild = false)
    {
        _selected = index >= 0 && index < _shapes.Length ? index : -1;
        if (_selected >= 0)
            _classId = _shapes[_selected].ClassId;
        if (rebuild)
            RefreshOverlay();
        else
        {
            _synchronizing = true;
            ShapeList.SelectedIndex = _selected;
            CategoryList.SelectedValue = _classId;
            _synchronizing = false;
            Surface.SetOverlay(_shapes, _selected, _dataset!.ClassNames, _classId);
            UpdateButtons();
        }
        if (scroll && ShapeList.SelectedItem != null)
            ShapeList.ScrollIntoView(ShapeList.SelectedItem);
    }

    private void Undo()
    {
        if (!CanEdit || Surface.RemoveDraftPoint() || _undo.Count == 0)
            return;
        Surface.CancelDraft();
        _redo.Push(_shapes);
        _shapes = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        SelectShape(_selected, rebuild: true);
        ShowModeHint();
    }

    private void Redo()
    {
        if (!CanEdit || Surface.HasDraft || !_redo.TryPop(out var shapes))
            return;
        _undo.Add(_shapes);
        _shapes = shapes;
        SelectShape(_selected, rebuild: true);
        ShowModeHint();
    }

    private void DeleteSelected()
    {
        if (!CanEdit || _selected < 0)
            return;
        Surface.CancelDraft();
        Commit(_shapes.Where((_, i) => i != _selected).ToArray(), -1);
        ShowModeHint();
    }

    private void RefreshOverlay()
    {
        var classes = _dataset!.ClassNames;
        string NameOf(int id) => classes.TryGetValue(id, out string? name) && !string.IsNullOrWhiteSpace(name)
            ? name : "未命名";
        _synchronizing = true;
        var ids = classes.Keys.Concat(_shapes.Select(s => s.ClassId)).Append(_classId).Distinct().Order();
        CategoryList.ItemsSource = ids.Select(id => new Category(id, NameOf(id))).ToArray();
        CategoryList.SelectedValue = _classId;
        CategoryList.ToolTip = _dataset.ClassPath;
        ShapeList.ItemsSource = _shapes.Select(shape => new ObjectRow(
            $"{shape.ClassId} · {NameOf(shape.ClassId)}", AnnotationCanvas.ClassBrush(shape.ClassId))).ToArray();
        ShapeList.SelectedIndex = _selected;
        _synchronizing = false;
        Surface.SetOverlay(_shapes, _selected, classes, _classId);
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        OpenData.IsEnabled = !_loading;
        SaveLabels.IsEnabled = CanEdit && (Dirty || _snapshot!.Text == null);
        ExportLabels.IsEnabled = !_loading && _dataset != null;
        UpdateToolbar();
        UndoEdit.IsEnabled = CanEdit && _undo.Count > 0;
        RedoEdit.IsEnabled = CanEdit && _redo.Count > 0;
        DeleteShape.IsEnabled = CanEdit && _selected >= 0;
        ApplyCategory.IsEnabled = CanEdit && _selected >= 0 && _shapes[_selected].ClassId != _classId;
        CategoryList.IsEnabled = ClassForm.IsEnabled = _dataset != null && !_loading;
        ShapeList.IsEnabled = CanEdit;
        ImageList.IsEnabled = !_loading;
        PreviousImage.IsEnabled = !_loading && _imageIndex > 0;
        NextImage.IsEnabled = !_loading && _dataset != null && _imageIndex + 1 < _dataset.Images.Length;
        ObjectHeading.Text = $"对象 · {_shapes.Length}";
        if (_dataset == null)
            return;
        ImageHeading.Text = $"图像 · {_dataset.Images.Length}";
        var file = _dataset.Images[_imageIndex];
        string dimensions = _image?.Photo is BitmapSource bitmap ? $"  ·  {bitmap.PixelWidth} × {bitmap.PixelHeight}" : "";
        string state = _snapshot == null ? "只读" : Dirty ? "未保存" : _snapshot.Text == null ? "无标签" : "已保存";
        FileStatus.Text = $"{_imageIndex + 1}/{_dataset.Images.Length}  ·  {file.Name}{dimensions}  ·  {state}";
        FileStatus.ToolTip = $"{file.Path}\n{file.Label}";
    }

    private void ShowModeHint()
    {
        if (_image?.Error is string error)
        {
            ShowNote(error, true);
            return;
        }
        string hint = _tool switch
        {
            AnnotationTool.Draw => _dataset!.Options.Task switch
            {
                AnnotationTask.Det => "按住左键拖出矩形框",
                AnnotationTask.Seg => "沿轮廓单击添加顶点，按 Enter 或单击起点闭合",
                _ => "依次单击同一条边的两个端点，再单击确定对边的位置"
            },
            AnnotationTool.Pan => "按住左键拖动画布",
            AnnotationTool.Smart => "悬停显示候选轮廓，单击采纳为当前类别",
            AnnotationTool.Model => "单击训练模型的虚线候选，或选择「全部采纳」",
            _ => "单击选中对象，拖动对象或控制点"
        };
        ShowNote(hint + "  ·  滚轮缩放  ·  中键拖动平移");
    }

    private void ShowNote(string message, bool error = false)
    {
        Notice.Text = message;
        Notice.Foreground = error ? Brushes.Firebrick : Brushes.SlateGray;
    }

    private async void Image_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_synchronizing)
            await Navigate(ImageList.SelectedIndex);
    }

    private void Shape_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_synchronizing && CanEdit)
        {
            SelectShape(ShapeList.SelectedIndex);
            SetTool(AnnotationTool.Select, focus: false);
        }
    }

    private void Category_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_synchronizing || _dataset == null || CategoryList.SelectedValue is not int id)
            return;
        _classId = id;
        Surface.SetOverlay(_shapes, _selected, _dataset.ClassNames, _classId);
        UpdateButtons();
    }

    private void ApplyCategory_Click(object sender, RoutedEventArgs e)
    {
        var next = (AnnotationShape[])_shapes.Clone();
        next[_selected] = next[_selected] with { ClassId = _classId };
        Commit(next, _selected);
        Surface.Focus();
    }

    private void ClassForm_Expanded(object sender, RoutedEventArgs e)
    {
        CategoryId.Text = _classId.ToString(CultureInfo.InvariantCulture);
        CategoryName.Text = _dataset?.ClassNames.GetValueOrDefault(_classId) ?? "";
    }

    private void SaveCategory_Click(object sender, RoutedEventArgs e)
    {
        string name = CategoryName.Text.Trim();
        if (!int.TryParse(CategoryId.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int id) ||
            name.Length == 0)
        {
            ShowNote("请输入非负整数类别 ID 和类别名称。", true);
            return;
        }
        try
        {
            _dataset!.SaveClassName(id, name);
            _classId = id;
            ClassForm.IsExpanded = false;
            RefreshOverlay();
            ShowNote("类别信息已保存到 " + _dataset.ClassPath);
        }
        catch (Exception ex)
        {
            ShowNote("类别保存失败 · " + ex.Message, true);
        }
    }

    private async void Editor_KeyDown(object sender, KeyEventArgs e)
    {
        if (_loading || e.OriginalSource is TextBox || CategoryList.IsDropDownOpen)
            return;
        var modifiers = Keyboard.Modifiers;
        if (modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.S: SaveCurrent(); break;
                case Key.E: SetTool(AnnotationTool.Select); break;
                case Key.C: CopySelected(); break;
                case Key.X: CutSelected(); break;
                case Key.V: PasteCopied(); break;
                case Key.Z: Undo(); break;
                case Key.Y: Redo(); break;
                default: return;
            }
            e.Handled = true;
        }
        else if (modifiers == ModifierKeys.None)
        {
            switch (e.Key)
            {
                case Key.A:
                case Key.D:
                    e.Handled = true;
                    await Navigate(_imageIndex + (e.Key == Key.A ? -1 : 1));
                    return;
                case Key.F: Surface.Fit(); break;
                case Key.V: SetTool(AnnotationTool.Select); break;
                case Key.H: SetTool(AnnotationTool.Pan); break;
                case Key.W:
                case Key.R when _dataset?.Options.Task == AnnotationTask.Det:
                case Key.P when _dataset?.Options.Task == AnnotationTask.Seg:
                case Key.O when _dataset?.Options.Task == AnnotationTask.Obb:
                    SetTool(AnnotationTool.Draw);
                    break;
                case Key.M:
                    e.Handled = true;
                    await ActivateSmartLabel();
                    return;
                case Key.I:
                    e.Handled = true;
                    await ActivateDetector();
                    return;
                case Key.Escape when _tool == AnnotationTool.Model:
                    ClearModelCandidates();
                    UpdateButtons();
                    ShowModeHint();
                    break;
                case Key.Escape when _tool == AnnotationTool.Smart:
                    _smart.Reset();
                    ShowModeHint();
                    break;
                case Key.Delete: DeleteSelected(); break;
                case Key.Escape when Surface.CancelDraft(): ShowModeHint(); break;
                case Key.Enter when Surface.FinishPolygon(): break;
                case Key.Back when Surface.RemoveDraftPoint(): break;
                default: return;
            }
            e.Handled = true;
        }
    }

    private async void Previous_Click(object sender, RoutedEventArgs e) => await Navigate(_imageIndex - 1);
    private async void Next_Click(object sender, RoutedEventArgs e) => await Navigate(_imageIndex + 1);
    private void Save_Click(object sender, RoutedEventArgs e) => SaveCurrent();
    private void Undo_Click(object sender, RoutedEventArgs e) => Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => Redo();
    private void Delete_Click(object sender, RoutedEventArgs e) => DeleteSelected();
    private void Fit_Click(object sender, RoutedEventArgs e) => Surface.Fit();
    private void SelectTool_Click(object sender, RoutedEventArgs e) => SetTool(AnnotationTool.Select);
    private void DrawTool_Click(object sender, RoutedEventArgs e) => SetTool(AnnotationTool.Draw);
}
