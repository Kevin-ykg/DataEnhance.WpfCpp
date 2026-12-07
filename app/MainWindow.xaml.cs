using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DataEnhance;

/// <summary>The XAML window owns presentation; partial classes handle operation state and behavior.</summary>
public sealed partial class MainWindow : Window
{
    private readonly List<string> _previewFiles = new();
    private int _previewIndex;
    private bool _busy, _stopping, _previewBusy;
    private Page? _activePage;
    private bool CanBrowseDuringBatch => !_busy || _activePage == _pages.GetValueOrDefault("tile") ||
                                         _activePage == _pages.GetValueOrDefault("augment");
    private bool CanPreview => CanBrowseDuringBatch && !_previewBusy;
    private string? _cancelPath;
    private StreamWriter? _writer;
    private string? _currentLog;
    private readonly Queue<string> _visible = new();
    private DateTime _lastPaint;
    private readonly Dictionary<string, Page> _pages = new();
    private string TaskName => _task.SelectedIndex switch {
        1 => "Seg",
        2 => "Obb",
        _ => "Det"
    };
    private string LogFolder => Path.Combine(AppContext.BaseDirectory, "logs");
    private static readonly HashSet<string> ImageExt =
        new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff" };

    private sealed class Page
    {
        public readonly List<UIElement> Inputs = new();
        public readonly Dictionary<string, TextBox> Fields = new();
        public readonly Dictionary<string, CheckBox> Checks = new();
        public readonly Dictionary<string, (double Min, double Max, bool Int)> Rules = new();
        // Completion is independent for Det, Seg and Obb, but reloading a path
        // invalidates all task completion markers for this page.
        public readonly HashSet<string> ExecutedTasks = new(StringComparer.Ordinal);
        public Button? StartButton;
        public TextBlock? ExecutionStatus;
    }

    public MainWindow()
    {
        InitializeComponent();
        Rect work = SystemParameters.WorkArea;
        Width = Math.Min(1150, work.Width * 0.94);
        Height = Math.Min(930, work.Height * 0.94);
        MinWidth = Math.Min(620, Width);
        MinHeight = Math.Min(400, Height);
        RegisterPages();

        _task.SelectionChanged += (_, _) =>
        {
            _obb.Visibility = TaskName == "Obb" ? Visibility.Visible : Visibility.Collapsed;
            ClearPreview("任务已切换，请重新加载数据");
            RefreshAllActions();
        };
        Loaded += (_, _) =>
        {
            ApplyResponsiveLayout();
            if (ActualHeight < 650)
                _logExpander.IsExpanded = false;
        };
        SizeChanged += (_, _) => ApplyResponsiveLayout();
        PreviewKeyDown += async (_, e) =>
        {
            if (_tabs.SelectedIndex == 4 && CanPreview && Keyboard.FocusedElement is not TextBox &&
                (e.Key == Key.A || e.Key == Key.D || e.Key == Key.Left || e.Key == Key.Right))
            {
                e.Handled = true;
                await MovePreview(e.Key == Key.A || e.Key == Key.Left ? -1 : 1);
            }
        };
        Closing += (_, e) =>
        {
            if (_busy || _previewBusy)
            {
                e.Cancel = true;
                MessageBox.Show("请先停止任务并等待当前操作结束。", "任务正在运行");
            }
        };
        Append("就绪。选择任务类型和功能页。HALCON 转换需要有效的 HALCON 运行环境。", true);
    }

    private void ApplyResponsiveLayout()
    {
        if (ActualHeight <= 0)
            return;
        _log.Height = Math.Clamp(ActualHeight * .14, 52, 150);
        _title.FontSize = ActualHeight < 650 ? 19 : 25;
        if (_previewFrame != null)
            _previewFrame.Height = Math.Clamp(ActualHeight * .42, 140, 540);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _stopping = true;
        _cancel.IsEnabled = false;
        _status.Text = "正在停止（等待安全检查点）";
        if (_cancelPath == null)
            return;
        try
        {
            File.WriteAllText(_cancelPath, "cancel");
        }
        catch (Exception ex)
        {
            _stopping = false;
            _cancel.IsEnabled = true;
            _status.Text = "停止请求失败，请重试";
            Append("停止标记写入失败：" + ex.Message, true);
        }
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(LogFolder);
            Process.Start(new ProcessStartInfo(LogFolder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "日志目录");
        }
    }

    private void ClearPreview(string message)
    {
        _previewFiles.Clear();
        _image.Source = null;
        _previewInfo.Text = message;
        _previewClasses.Clear();
        _previewClassSource = "请先加载数据";
        _classGrid.ItemsSource = null;
        _classInfoStatus.Text = _previewClassSource;
    }

    private async void LoadPreview_Click(object sender, RoutedEventArgs e) => await LoadPreview();
    private async void PrevPreview_Click(object sender, RoutedEventArgs e) => await MovePreview(-1);
    private async void NextPreview_Click(object sender, RoutedEventArgs e) => await MovePreview(1);
    private async void JumpPreview_Click(object sender, RoutedEventArgs e)
    {
        if (!CanPreview)
            return;
        if (int.TryParse(_jumpIndex.Text, out int n) && n >= 1 && n <= _previewFiles.Count)
        {
            _previewIndex = n - 1;
            await ShowPreview();
        }
    }
}
