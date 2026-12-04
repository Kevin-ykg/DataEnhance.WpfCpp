using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace DataEnhance;

/// <summary>Single WPF window for all tasks. Partial files separate the page layout,
/// batch lifecycle and preview lifecycle; no native SDK is loaded into this process.</summary>
public sealed partial class MainWindow : Window
{
    private static readonly Brush Gray = new SolidColorBrush(Color.FromRgb(108, 117, 125));
    private readonly ComboBox _task =
        new() { ItemsSource = new[] { "Det - 目标检测", "Seg - 实例分割", "Obb - 旋转矩形" }, SelectedIndex = 0,
                MinWidth = 175 };
    private readonly ComboBox _angle =
        new() { ItemsSource = new[] { "rad（弧度）", "deg（角度）" }, SelectedIndex = 0 };
    private readonly ComboBox _format =
        new() { ItemsSource = new[] { "xyxyxyxy（四点）", "xywha（中心+角度）" }, SelectedIndex = 0 };
    private readonly WrapPanel _obb = new() { Orientation = Orientation.Horizontal };
    private readonly TabControl _tabs = new();
    private readonly TextBox _log = new() { IsReadOnly = true,
                                            AcceptsReturn = true,
                                            TextWrapping = TextWrapping.Wrap,
                                            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                                            FontFamily = new FontFamily("Consolas"),
                                            FontSize = 12 };
    private readonly ProgressBar _progress =
        new() { Height = 14, Minimum = 0, Maximum = 100, Margin = new Thickness(5, 3, 0, 3) };
    private readonly TextBlock _status =
        new() { Text = "就绪", VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly Button _cancel = new() { Content = "停止任务", IsEnabled = false, Background = Gray };
    private readonly TextBlock _title =
        new() { Text = "YOLO 数据处理工具集", FontSize = 25, FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(0, 102, 204)), Margin = new Thickness(0, 0, 0, 5) };
    private readonly Expander _logExpander =
        new() { Header = "处理日志", IsExpanded = true, Margin = new Thickness(0, 3, 0, 0) };
    private readonly TextBlock _previewInfo =
        new() { Text = "请先加载数据", Margin = new Thickness(6), TextWrapping = TextWrapping.Wrap };
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private Border? _previewFrame;
    private readonly List<string> _previewFiles = new();
    private int _previewIndex;
    private bool _busy, _stopping, _previewBusy;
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

    /// <summary>All fields on one operation page, with the validation rule keyed by native argument name.</summary>
    private sealed class Page
    {
        public readonly StackPanel Body = new() { Margin = new Thickness(10) };
        public readonly StackPanel Actions = new() { Margin = new Thickness(10, 0, 10, 4) };
        public readonly Dictionary<string, TextBox> Fields = new();
        public readonly Dictionary<string, CheckBox> Checks = new();
        public readonly Dictionary<string, (double Min, double Max, bool Int)> Rules = new();
    }

    public MainWindow()
    {
        Title = "YOLO 数据处理工具集 · Det / Seg / Obb";
        Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/DataEnhance.ico"));
        // Windows maximizes into the monitor's usable work area, not over the taskbar.
        // The fallback restore size is measured in WPF DIPs, not physical pixels.
        Rect work = SystemParameters.WorkArea;
        Width = Math.Min(1150, work.Width * 0.94);
        Height = Math.Min(930, work.Height * 0.94);
        MinWidth = Math.Min(620, Width);
        MinHeight = Math.Min(400, Height);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowState = WindowState.Maximized;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 13;
        Background = new SolidColorBrush(Color.FromRgb(240, 243, 247));
        var root = new DockPanel { Margin = new Thickness(12) };
        Content = root;

        // Use wrapping panels instead of a fixed-width horizontal stack. OBB parameters
        // can move to a second row on narrow or high-DPI displays.
        var header = new StackPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        header.Children.Add(_title);
        var taskRow = new WrapPanel();
        header.Children.Add(taskRow);
        taskRow.Children.Add(Label("任务类型："));
        System.Windows.Automation.AutomationProperties.SetName(_task, "任务类型");
        taskRow.Children.Add(_task);
        _obb.Children.Add(Label("OBB 角度单位："));
        _obb.Children.Add(_angle);
        _obb.Children.Add(Label("OBB 输出格式："));
        _obb.Children.Add(_format);
        header.Children.Add(_obb);
        _obb.Visibility = Visibility.Collapsed;

        _task.SelectionChanged += (_, _) =>
        {
            _obb.Visibility = TaskName == "Obb" ? Visibility.Visible : Visibility.Collapsed;
            _previewFiles.Clear();
            _image.Source = null;
            _previewInfo.Text = "任务已切换，请重新加载数据";
        };

        var footer =
            new TextBlock { Text = "南京海研  |  数据增强工具 C++ / WPF  |  x64", Foreground = Gray,
                            Margin = new Thickness(4, 5, 4, 0), TextWrapping = TextWrapping.Wrap, FontSize = 11 };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        // The bottom area has no fixed width. Status, progress and stop controls remain visible,
        // while the log can collapse; the selected page receives all remaining height.
        var bottom = new StackPanel();
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);
        var statusRow = new DockPanel { Margin = new Thickness(0, 3, 0, 0) };
        DockPanel.SetDock(_cancel, Dock.Right);
        statusRow.Children.Add(_cancel);
        statusRow.Children.Add(_status);
        bottom.Children.Add(statusRow);
        bottom.Children.Add(_progress);
        _cancel.Click += (_, _) => RequestStop();

        var logContent = new DockPanel();
        var openLog = Btn("打开日志目录",
                          () =>
                          {
                              try
                              {
                                  Directory.CreateDirectory(LogFolder);
                                  Process.Start(new ProcessStartInfo(LogFolder) { UseShellExecute = true });
                              }
                              catch (Exception e)
                              {
                                  MessageBox.Show(e.Message);
                              }
                          },
                          true);
        DockPanel.SetDock(openLog, Dock.Right);
        logContent.Children.Add(openLog);
        logContent.Children.Add(_log);
        _logExpander.Content = logContent;
        bottom.Children.Add(_logExpander);

        root.Children.Add(_tabs);
        BuildExport();
        BuildImport();
        BuildTile();
        BuildAugment();
        BuildPreview();

        Loaded += (_, _) =>
        {
            ApplyResponsiveLayout();
            if (ActualHeight < 650)
                _logExpander.IsExpanded = false;
        };
        SizeChanged += (_, _) => ApplyResponsiveLayout();
        PreviewKeyDown += async (_, e) =>
        {
            if (_tabs.SelectedIndex == 4 && !_busy && !_previewBusy && Keyboard.FocusedElement is not TextBox &&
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

    /// <summary>Adapt vertical density and preview height to the actual WPF layout.
    /// No transform/zoom is applied to text, so controls retain readable DPI-scaled sizes.</summary>
    private void ApplyResponsiveLayout()
    {
        if (ActualHeight <= 0)
            return;
        _log.Height = Math.Clamp(ActualHeight * .14, 52, 150);
        _title.FontSize = ActualHeight < 650 ? 19 : 25;
        if (_previewFrame != null)
            _previewFrame.Height = Math.Clamp(ActualHeight * .42, 140, 540);
    }

    /// <summary>The cancellation marker is shared by the running native processes.
    /// Each worker stops at its next safe image/output checkpoint.</summary>
    private void RequestStop()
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
            Append("停止标记写入失败：" + ex.Message, true);
        }
    }
}
