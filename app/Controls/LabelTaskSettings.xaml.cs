using System.Windows;
using System.Windows.Controls;
using DataEnhance.Annotations;

namespace DataEnhance.Controls;

/// <summary>每个处理页有自己的任务类型和角度选项。下拉条目顺序与 AnnotationTask 对应。</summary>
public partial class LabelTaskSettings : UserControl
{
    public LabelTaskSettings()
    {
        InitializeComponent();
        TaskSelector.SelectionChanged += (_, _) =>
        {
            AngleOptions.Visibility = Task == AnnotationTask.Obb ? Visibility.Visible : Visibility.Collapsed;
            Changed?.Invoke();
        };
        AngleUnit.SelectionChanged += (_, _) => Changed?.Invoke();
        FormatSelector.SelectionChanged += (_, _) => Changed?.Invoke();
    }

    public bool ShowOutputFormat
    {
        get => OutputFormat.Visibility == Visibility.Visible;
        set => OutputFormat.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    internal AnnotationTask Task => (AnnotationTask)TaskSelector.SelectedIndex;
    internal bool Degrees => AngleUnit.SelectedIndex == 1;
    internal bool AngleOutput => ShowOutputFormat && FormatSelector.SelectedIndex == 1;
    internal event Action? Changed;

    internal void SetOptions(AnnotationOptions options)
    {
        TaskSelector.SelectedIndex = (int)options.Task;
        AngleUnit.SelectedIndex = options.Degrees ? 1 : 0;
        FormatSelector.SelectedIndex = options.AngleOutput ? 1 : 0;
    }
}
