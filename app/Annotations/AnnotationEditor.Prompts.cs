using System.Globalization;
using System.Windows;

namespace DataEnhance.Annotations;

public partial class AnnotationEditor
{
    private readonly List<SamPrompt> _smartPrompts = new();
    private bool MultiPromptActive => _tool == AnnotationTool.Smart && SmartMultiPrompt.IsChecked == true &&
                                      _smart.Model is { PromptCapacity: > 1 };

    private void UpdateSmartPromptActions()
    {
        bool active = MultiPromptActive;
        Surface.SetPromptMode(active);
        SmartMultiPrompt.IsEnabled = CanEdit && !_loadingModel && _smart.Model is { PromptCapacity: > 1 };
        SmartPromptOptions.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        int foreground = _smartPrompts.Count(prompt => prompt.Foreground);
        SmartPromptCount.Text = $"前景 {foreground} · 背景 {_smartPrompts.Count - foreground}";
        bool canEditPrompts = active && CanEdit && !_loadingModel && _smartPrompts.Count > 0;
        UndoSmartPrompt.IsEnabled = ClearSmartPrompt.IsEnabled = canEditPrompts;
        AcceptSmartPrompt.IsEnabled = canEditPrompts && _smart.CurrentProposal != null;
    }

    private void AddSmartPrompt(Point point, bool foreground)
    {
        if (!CanEdit || _loadingModel || !MultiPromptActive)
            return;
        if (_smartPrompts.Count == 0 && !foreground)
        {
            ShowNote("请先用左键在目标内部加一个前景点。");
            return;
        }
        if (_smartPrompts.Count >= _smart.Model!.PromptCapacity)
        {
            ShowNote($"当前模型已达到提示点上限（{_smart.Model.PromptCapacity}）。请撤回或清除部分点。", true);
            return;
        }
        Point pixel = new(Math.Clamp(Math.Floor(point.X), 0, ImageSize.Width - 1) + .5,
                          Math.Clamp(Math.Floor(point.Y), 0, ImageSize.Height - 1) + .5);
        int existing = _smartPrompts.FindIndex(prompt => prompt.Pixel == pixel);
        if (existing >= 0)
        {
            if (_smartPrompts[existing].Foreground != foreground)
                ShowNote("该像素已有相反提示。请先撤回对应的点，或选相邻像素。");
            return;
        }
        _smartPrompts.Add(new(pixel, foreground));
        RefreshSmartPrompts();
    }

    private void RefreshSmartPrompts()
    {
        var prompts = _smartPrompts.ToArray();
        Surface.SetPromptMarkers(prompts);
        UpdateSmartPromptActions();
        if (!MultiPromptActive || !CanEdit || _loadingModel || prompts.Length == 0)
        {
            _smart.Reset();
            ShowModeHint();
            return;
        }
        if (TryGetSmartOffset(out int offset))
            _smart.Refine(_image!.Photo!, _dataset!.Options.Task, prompts, SmallTarget.IsChecked == true, offset);
    }

    private void ResetSmartPrompts()
    {
        if (_smartPrompts.Count > 0)
        {
            _smartPrompts.Clear();
            Surface.SetPromptMarkers([]);
        }
        _smart.Reset();
        UpdateSmartPromptActions();
    }

    private void UndoPrompt()
    {
        if (!CanEdit || !MultiPromptActive || _smartPrompts.Count == 0)
            return;
        _smartPrompts.RemoveAt(_smartPrompts.Count - 1);
        RefreshSmartPrompts();
    }

    private void AcceptRefinedPrompt()
    {
        if (!CanEdit || !MultiPromptActive || _loadingModel)
            return;
        if (_smart.CurrentProposal is not Point[] shape)
        {
            ShowNote("候选轮廓可用后再采纳。");
            return;
        }
        ResetSmartPrompts();
        UpdateGeometry(-1, shape);
        ShowNote("已采纳轮廓 · Ctrl+S 保存标签。");
    }

    private bool TryGetSmartOffset(out int offset)
    {
        offset = 0;
        if (SmallTarget.IsChecked != true || ContourOffsetMode.SelectedIndex <= 0)
            return true;
        if (int.TryParse(ContourOffsetPixels.Text, NumberStyles.None, CultureInfo.InvariantCulture, out offset))
        {
            if (ContourOffsetMode.SelectedIndex == 2)
                offset = -offset;
            return true;
        }
        _smart.Reset();
        ShowNote("请输入非负的整数像素数。", true);
        return false;
    }

    private void SmartMultiPrompt_Click(object sender, RoutedEventArgs e)
    {
        ResetSmartPrompts();
        Surface.Focus();
        ShowModeHint();
    }

    private void UndoSmartPrompt_Click(object sender, RoutedEventArgs e) => UndoPrompt();
    private void AcceptSmartPrompt_Click(object sender, RoutedEventArgs e) => AcceptRefinedPrompt();
    private void ClearSmartPrompt_Click(object sender, RoutedEventArgs e)
    {
        ResetSmartPrompts();
        ShowModeHint();
    }
}
