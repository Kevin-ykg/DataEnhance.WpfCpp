using System.IO;
using System.Text.Json;
using System.Windows;

namespace DataEnhance.Annotations;

public partial class AnnotationEditor
{
    private BatchPredictionStore? _batchStore;
    private BatchReviewHeader? _batchReview;
    private ModelCandidate[] _batchSavedCandidates = [];
    private readonly SortedSet<int> _batchPending = new();
    private readonly Dictionary<int, string> _batchClassNames = new();
    private bool BatchDecisionsChanged => _batchReview != null && !ReferenceEquals(_candidates, _batchSavedCandidates);
    private bool BatchReviewIncomplete => _batchReview != null && _candidates.Length > 0;

    private void SetBatchHeaders(BatchReviewHeader?[] headers)
    {
        _batchPending.Clear();
        for (int i = 0; i < headers.Length; i++)
            SetBatchHeader(i, headers[i]);
    }

    private void SetBatchHeader(int index, BatchReviewHeader? header)
    {
        _dataset!.Images[index].SetBatchReview(header);
        if (header?.State == BatchReviewState.Pending)
            _batchPending.Add(index);
        else
            _batchPending.Remove(index);
    }

    private void UpdateBatchPredictionActions()
    {
        BatchPredict.IsEnabled = !_loading && !_loadingModel && !_predicting && !Dirty &&
            !BatchDecisionsChanged && !Surface.HasDraft && _dataset != null &&
            _trainedModel is { IsRunning: true } model && model.Task == _dataset.Options.Task;
        BatchReviewOptions.Visibility = _batchPending.Count > 0 || _batchReview != null
            ? Visibility.Visible : Visibility.Collapsed;
        BatchReviewSummary.Text = $"待审图像 {_batchPending.Count}";
        NextBatchReview.IsEnabled = !_loading && (_batchPending.Count > 1 ||
            (_batchPending.Count == 1 && !_batchPending.Contains(_imageIndex)));
        FinishBatchReview.IsEnabled = CanEdit && _batchReview != null && _candidates.Length == 0 && !Surface.HasDraft &&
            (!Dirty || _shapes.Length > 0) && (BatchDecisionsChanged || Dirty || NextBatchReview.IsEnabled);
    }

    private async Task RunBatchPrediction()
    {
        if (_loading || _loadingModel || _predicting || Dirty || BatchDecisionsChanged || Surface.HasDraft ||
            _dataset is not AnnotationDataset dataset || _trainedModel is not { IsRunning: true } model ||
            model.Task != dataset.Options.Task || !TryGetPredictionConfidence(out double confidence))
            return;

        BatchPredictionStore store;
        try { store = _batchStore ?? new BatchPredictionStore(dataset); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowNote("无法打开待审缓存 · " + ex.Message, true);
            return;
        }
        var retry = dataset.Images.Where(image => image.BatchReview?.State == BatchReviewState.Failed)
            .Select(image => image.Index).ToHashSet();
        var result = await RunDatasetOperationAsync("批量预标注",
            (progress, token) => BatchPrediction.Run(dataset, store, model, confidence, retry, progress, token),
            "正在停止批量预标注 · 等待当前图像完成…");
        if (_closed || !ReferenceEquals(_dataset, dataset))
            return;

        // 即使磁盘写入中途出错，已经提交的待审文件也可立即复核。
        try
        {
            _batchStore = store;
            if (result == null)
                SetBatchHeaders(store.ReadHeaders());
            else
                SetBatchHeaders(result.Headers);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowNote("无法读取待审缓存 · " + ex.Message, true);
            return;
        }

        ClearModelCandidates();
        ClearBatchReview();
        LoadBatchReview();
        RefreshImageFilter();
        if (result == null)
            return;
        string status = result.Canceled ? "批量预标注已停止" : result.WorkerStopped ?
            "推理进程已退出，请重新加载模型" : "批量预标注完成";
        ShowNote($"{status} · 已处理 {result.Processed}/{result.Total} 张 · 复用 {result.Cached} · " +
                 $"失败 {result.Failed} · 待审 {_batchPending.Count} · {result.Elapsed.TotalSeconds:F2} 秒",
            result.WorkerStopped || result.Failed > 0);
    }

    private void ClearBatchReview()
    {
        _batchReview = null;
        _batchSavedCandidates = [];
        _batchClassNames.Clear();
    }

    private void LoadBatchReview()
    {
        if (_batchStore == null ||
            _dataset!.Images[_imageIndex].BatchReview is not { State: BatchReviewState.Pending } known)
            return;
        if (_snapshot == null || _image?.Stamp is not BatchImageStamp stamp)
        {
            SetBatchHeader(_imageIndex, known with { State = BatchReviewState.Failed, Error = _image?.Error });
            return;
        }
        try
        {
            var stored = _batchStore.ReadPending(_imageIndex);
            if (stored == null)
            {
                SetBatchHeader(_imageIndex, _batchStore.ReadHeader(_imageIndex));
                return;
            }
            var (header, candidates) = stored.Value;
            if (header.Stamp != stamp || header.Width != ImageSize.Width || header.Height != ImageSize.Height)
                throw new InvalidDataException("图像已变更，请重新运行批量预标注。");
            if (candidates.Any(candidate => candidate == null || candidate.ClassId < 0 || !double.IsFinite(candidate.Score) ||
                candidate.Vertices == null ||
                !AnnotationGeometry.IsEditableShape(_dataset.Options.Task, candidate.Vertices, ImageSize)))
                throw new InvalidDataException("候选缓存中的几何无效，请重新运行批量预标注。");
            _batchReview = header;
            _batchSavedCandidates = candidates;
            _candidates = WithoutExactMatches(candidates);
            _tool = AnnotationTool.Model;
            Surface.SetTool(_tool);
            ObjectTabs.SelectedItem = CandidatesTab;
            RefreshCandidateList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            SetBatchHeader(_imageIndex, known with { State = BatchReviewState.Failed, Error = ex.Message });
        }
    }

    private IEnumerable<KeyValuePair<int, string>> BatchClassNamesToSave()
    {
        var used = _shapes.Select(shape => shape.ClassId).ToHashSet();
        return _batchClassNames.Where(entry => used.Contains(entry.Key));
    }

    private void SaveBatchDecisions(Action? saveLabels = null)
    {
        if (!BatchDecisionsChanged || _batchStore == null || _batchReview == null)
        {
            saveLabels?.Invoke();
            return;
        }

        using var writeLock = _batchStore.LockWrites();
        if (_batchStore.ReadHeader(_imageIndex)?.Version != _batchReview.Version)
            throw new IOException("待审候选已被另一窗口更新。请重新打开数据。");
        if (BatchImageStamp.Read(_dataset!.Images[_imageIndex].Path) != _batchReview.Stamp)
            throw new IOException("图像已修改。请重新打开数据并生成候选。");

        saveLabels?.Invoke();
        var next = _batchReview with
        {
            Version = Guid.NewGuid(),
            State = _candidates.Length == 0 ? BatchReviewState.Reviewed : BatchReviewState.Pending,
            Count = _candidates.Length
        };
        _batchStore.Write(_imageIndex, next, _candidates);
        _batchReview = next;
        _batchSavedCandidates = _candidates;
        SetBatchHeader(_imageIndex, next);
    }

    private bool SaveBatchDecisionsForLeave()
    {
        if (!BatchDecisionsChanged)
            return true;
        try
        {
            SaveBatchDecisions();
            RefreshImageFilter();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ShowNote("待审状态保存失败 · " + ex.Message, true);
            return false;
        }
    }

    private int NextPendingImage()
    {
        if (_dataset == null)
            return -1;
        foreach (int index in _batchPending.GetViewBetween(_imageIndex + 1, _dataset.Images.Length))
            return index;
        return _batchPending.FirstOrDefault(index => index != _imageIndex, -1);
    }

    private async Task OpenNextBatchReview()
    {
        int next = NextPendingImage();
        if (next >= 0)
            await Navigate(next);
        else
            ShowNote("没有其他待审图像。");
    }

    private async Task CompleteBatchReview()
    {
        if (!CanEdit || _batchReview == null || _candidates.Length != 0 || Surface.HasDraft)
            return;
        if (Dirty ? !PersistCurrent(markNegative: false) : !SaveBatchDecisionsForLeave())
            return;
        int next = NextPendingImage();
        if (next >= 0)
            await Navigate(next);
        else
            ShowNote("当前图像已复核。没有其他待审图像。");
    }

    private async void BatchPredict_Click(object sender, RoutedEventArgs e) => await RunBatchPrediction();
    private async void NextBatchReview_Click(object sender, RoutedEventArgs e) => await OpenNextBatchReview();
    private async void FinishBatchReview_Click(object sender, RoutedEventArgs e) => await CompleteBatchReview();
}
