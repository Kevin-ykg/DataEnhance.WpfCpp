using System.Globalization;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace DataEnhance.Annotations;

public partial class AnnotationEditor
{
    private TrainedModel? _trainedModel;
    private ModelCandidate[] _candidates = [];
    private bool _predicting, _predictNext;
    // 切图和清除候选会递增版本号，使已在运行的旧推理不能覆盖当前画布。
    private int _predictionRevision;

    private void UpdatePredictionActions()
    {
        bool usable = CanEdit && _trainedModel?.Task == _dataset?.Options.Task;
        PredictTool.IsEnabled = CanEdit && !_loadingModel;
        PredictAll.IsEnabled = usable && _tool == AnnotationTool.Model && _candidates.Length > 0 && !_predicting;
        ClearPredictions.IsEnabled = _candidates.Length > 0 || _predicting;
        PredictOptions.Visibility = _trainedModel == null ? Visibility.Collapsed : Visibility.Visible;
        if (_trainedModel == null)
            return;
        ModelStatus.Text = $"{Path.GetFileName(_trainedModel.Path)} · {(_predicting ? "推理中…" : $"{_candidates.Length} 个候选")}";
        ModelStatus.ToolTip = $"{_trainedModel.Path}\n{_trainedModel.Runtime}";
    }

    private string? PickPython(string? existing)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择已安装 Ultralytics 的 Python 环境",
            Filter = "Python (python.exe)|python.exe|可执行文件 (*.exe)|*.exe",
            FileName = existing ?? "python.exe"
        };
        if (existing != null)
            dialog.InitialDirectory = Path.GetDirectoryName(existing);
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return null;
        TrainedModel.StorePython(dialog.FileName);
        return dialog.FileName;
    }

    private void ConfigurePython_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? path = PickPython(TrainedModel.ConfiguredPython());
            if (path != null)
                ShowNote("训练模型的 Python 环境 · " + path);
        }
        catch (Exception ex)
        {
            ShowNote("配置 Python 失败 · " + ex.Message, true);
        }
    }

    private async Task BrowseTrainedModel()
    {
        if (!CanEdit || _loadingModel || _predicting)
        {
            if (!CanEdit)
                ShowNote("打开可编辑的图像后，可按当前标注任务加载训练模型。");
            return;
        }
        var dialog = new OpenFileDialog
        {
            Title = "加载训练好的 YOLO 模型",
            Filter = "YOLO ONNX 或 TensorRT (*.onnx;*.engine)|*.onnx;*.engine|ONNX (*.onnx)|*.onnx|TensorRT (*.engine)|*.engine"
        };
        if (_trainedModel != null)
            dialog.InitialDirectory = Path.GetDirectoryName(_trainedModel.Path);
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        var task = _dataset!.Options.Task;
        _loadingModel = true;
        UpdateButtons();
        try
        {
            string? python = TrainedModel.ConfiguredPython() ?? PickPython(null);
            if (python == null)
                return;
            ShowNote("正在加载训练模型…");
            var model = await TrainedModel.Open(python, dialog.FileName, task);
            if (_closed)
            {
                model.Dispose();
                return;
            }
            _trainedModel?.Dispose();
            _trainedModel = model;
            ClearModelCandidates();
            ShowNote("已加载 " + model.Runtime);
        }
        catch (Exception ex)
        {
            ShowNote("加载训练模型失败 · " + ex.Message, true);
            return;
        }
        finally
        {
            _loadingModel = false;
            if (!_closed)
                UpdateButtons();
        }
        if (!_closed && CanEdit && _trainedModel.Task == _dataset!.Options.Task)
        {
            SetTool(AnnotationTool.Model);
            await RunModelPrediction();
        }
    }

    private async Task ActivateDetector()
    {
        if (!CanEdit || _loadingModel)
            return;
        if (_trainedModel?.Task != _dataset!.Options.Task)
        {
            await BrowseTrainedModel();
            return;
        }
        SetTool(AnnotationTool.Model);
        await RunModelPrediction();
    }

    private void StartAutomaticPrediction()
    {
        if (_tool == AnnotationTool.Model && AutoPredict.IsChecked == true)
            _ = RunModelPrediction();
    }

    private async Task RunModelPrediction()
    {
        if (_closed || !CanEdit || _tool != AnnotationTool.Model || _trainedModel is not TrainedModel model ||
            model.Task != _dataset!.Options.Task)
            return;
        if (_predicting)
        {
            // 同一个 Python 进程按行串行收发。积压时只保留当前图像的一次待处理请求。
            _predictNext = true;
            return;
        }
        if (!double.TryParse(PredictionConfidence.Text, NumberStyles.Float, CultureInfo.InvariantCulture,
                             out double confidence) || !(confidence >= 0 && confidence <= 1))
        {
            ShowNote("请填写 0～1 之间的置信度，例如 0.25。", true);
            return;
        }
        ClearModelCandidates();
        int revision = _predictionRevision;
        string image = _dataset.Images[_imageIndex].Path;
        Size size = ImageSize;
        _predicting = true;
        UpdateButtons();
        ShowNote("正在推理当前图像…");
        try
        {
            var candidates = await model.Predict(image, size, confidence);
            if (_closed || revision != _predictionRevision || _tool != AnnotationTool.Model)
                return;
            _candidates = candidates;
            Surface.SetModelCandidates(_candidates);
            ShowNote(candidates.Length == 0 ? "当前置信度下没有有效候选。" :
                $"已生成 {candidates.Length} 个候选 · 单击虚线轮廓，或选择「全部采纳」。");
        }
        catch (Exception ex)
        {
            if (!_closed && revision == _predictionRevision)
                ShowNote("模型推理失败 · " + ex.Message, true);
        }
        finally
        {
            _predicting = false;
            if (!_closed)
            {
                UpdateButtons();
                if (_predictNext)
                {
                    _predictNext = false;
                    _ = RunModelPrediction();
                }
            }
        }
    }

    private void ClearModelCandidates()
    {
        _predictionRevision++;
        _predictNext = false;
        _candidates = [];
        Surface.SetModelCandidates(_candidates);
    }

    private void AcceptModelCandidate(int index) => AcceptPredictions([index]);

    private void AcceptPredictions(IEnumerable<int> indices)
    {
        if (!CanEdit || _tool != AnnotationTool.Model)
            return;
        var selected = new HashSet<int>();
        var newShapes = new List<AnnotationShape>();
        var missing = new Dictionary<int, string>();
        bool classConflict = false;
        foreach (int index in indices)
        {
            var candidate = _candidates[index];
            if (ResolveClass(candidate, missing) is not int id)
            {
                classConflict = true;
                continue;
            }
            newShapes.Add(new(id, candidate.Vertices, _useAngles));
            selected.Add(index);
        }
        if (newShapes.Count == 0)
        {
            if (classConflict)
                ShowNote("候选的类别与已配置的 ID 冲突。请选择当前类别后勾选「用当前类别」，或调整类别表。", true);
            return;
        }
        string? classError = null;
        try { _dataset!.SaveMissingClassNames(missing); }
        catch (Exception ex) { classError = ex.Message; }
        Surface.CancelDraft();
        Commit([.. _shapes, .. newShapes], _shapes.Length + newShapes.Count - 1);
        _candidates = _candidates.Where((_, index) => !selected.Contains(index)).ToArray();
        Surface.SetModelCandidates(_candidates);
        UpdateButtons();
        string note = $"已采纳 {newShapes.Count} 个对象。";
        if (classConflict)
            note += " 剩余候选存在类别 ID 冲突，可勾选「用当前类别」后采纳。";
        if (classError != null)
            note += " 类别名称保存失败 · " + classError;
        ShowNote(note, classConflict || classError != null);
    }

    // 优先按数据集中的同名类别匹配。模型 ID 已被其他名称占用时由用户决定归类。
    private int? ResolveClass(ModelCandidate candidate, Dictionary<int, string> missing)
    {
        if (UseCurrentCategory.IsChecked == true)
            return _classId;
        var names = _dataset!.ClassNames;
        if (string.IsNullOrWhiteSpace(candidate.Name))
            return candidate.ClassId;
        if (names.GetValueOrDefault(candidate.ClassId) == candidate.Name)
            return candidate.ClassId;
        var matching = names.Where(entry => entry.Value == candidate.Name).Select(entry => entry.Key).ToArray();
        if (matching.Length == 1)
            return matching[0];
        if (!string.IsNullOrWhiteSpace(names.GetValueOrDefault(candidate.ClassId)))
            return null;
        if (missing.TryGetValue(candidate.ClassId, out string? previous) && previous != candidate.Name)
            return null;
        missing[candidate.ClassId] = candidate.Name;
        return candidate.ClassId;
    }

    private async void LoadTrainedModel_Click(object sender, RoutedEventArgs e) => await BrowseTrainedModel();
    private async void Predict_Click(object sender, RoutedEventArgs e) => await ActivateDetector();
    private void PredictAll_Click(object sender, RoutedEventArgs e) => AcceptPredictions(Enumerable.Range(0, _candidates.Length));
    private void ClearPredictions_Click(object sender, RoutedEventArgs e)
    {
        ClearModelCandidates();
        UpdateButtons();
        ShowModeHint();
    }
}
