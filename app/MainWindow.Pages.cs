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

public sealed partial class MainWindow
{
    private static TextBlock Label(string text) => new() { Text = text,
                                                           Foreground = new SolidColorBrush(Color.FromRgb(51, 51, 51)),
                                                           VerticalAlignment = VerticalAlignment.Center,
                                                           Margin = new Thickness(4),
                                                           FontWeight = FontWeights.Normal,
                                                           TextWrapping = TextWrapping.Wrap };
    private static Button Btn(string text, Action click, bool secondary = false)
    {
        var b = new Button { Content = text };
        if (secondary)
            b.Background = Gray;
        b.Click += (_, _) => click();
        return b;
    }
    // The selected tab scrolls independently; primary actions stay visible below the scroll viewport.
    private Page NewPage(string key, string title)
    {
        var p = new Page();
        _pages[key] = p;
        var scroll =
            new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                               HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = p.Body };
        var layout = new DockPanel();
        DockPanel.SetDock(p.Actions, Dock.Bottom);
        layout.Children.Add(p.Actions);
        layout.Children.Add(scroll);
        _tabs.Items.Add(new TabItem { Header = title, Content = layout });
        return p;
    }
    private static void Group(Page p, string title, UIElement content)
    {
        p.Body.Children.Add(new GroupBox { Header = title, Content = content });
    }
    private static StackPanel Stack() => new() { Orientation = Orientation.Vertical };
    // A path field is identified by a worker protocol key and has an accessible label for UI tests.
    private void PathRow(Page p, Panel container, string key, string title, string kind = "dir", bool optional = false)
    {
        var row = new Grid { Margin = new Thickness(2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(155) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(Label(title + (optional ? "（可选）" : "")));
        var box = new TextBox();
        System.Windows.Automation.AutomationProperties.SetName(box, title);
        p.Fields[key] = box;
        Grid.SetColumn(box, 1);
        row.Children.Add(box);
        var browse =
            Btn("浏览...",
                () =>
                {
                    try
                    {
                        if (kind == "dir")
                        {
                            var d = new OpenFolderDialog { Title = title };
                            if (Directory.Exists(box.Text))
                                d.InitialDirectory = box.Text;
                            if (d.ShowDialog() == true)
                                box.Text = d.FolderName;
                        }
                        else if (kind == "save")
                        {
                            var d = new SaveFileDialog { Filter = "HALCON 字典 (*.hdict)|*.hdict",
                                                         DefaultExt = ".hdict", OverwritePrompt = true };
                            if (d.ShowDialog() == true)
                                box.Text = d.FileName;
                        }
                        else
                        {
                            var d = new OpenFileDialog {
                                Filter = kind == "hdict"  ? "HALCON 字典 (*.hdict)|*.hdict"
                                         : kind == "json" ? "类别信息 (*.json)|*.json"
                                                          : "图像|*.jpg;*.jpeg;*.png;*.bmp;*.tif;*.tiff|所有文件|*.*"
                            };
                            if (d.ShowDialog() == true)
                                box.Text = d.FileName;
                        }
                    }
                    catch (Exception e)
                    {
                        MessageBox.Show(e.Message);
                    }
                },
                true);
        Grid.SetColumn(browse, 2);
        row.Children.Add(browse);
        container.Children.Add(row);
    }
    // Store validation rules next to the generated UI control rather than duplicate them in the scheduler.
    private void Num(Page p, Panel container, string key, string title, double value, double min, double max,
                     bool whole = false)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2) };
        row.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center,
                                         Margin = new Thickness(4), Foreground = Brushes.Black, Width = 135,
                                         FontWeight = FontWeights.Normal });
        var box = new TextBox { Text = value.ToString(CultureInfo.InvariantCulture), Width = 82 };
        System.Windows.Automation.AutomationProperties.SetName(box, title);
        row.Children.Add(box);
        p.Fields[key] = box;
        p.Rules[key] = (min, max, whole);
        container.Children.Add(row);
    }
    private void Check(Page p, Panel container, string key, string title, bool value)
    {
        var control = new CheckBox { Content = title, IsChecked = value };
        p.Checks[key] = control;
        container.Children.Add(control);
    }
    private static WrapPanel Wrap() => new() { Orientation = Orientation.Horizontal };
    private void ImagePaths(Page p, bool outputs)
    {
        var s = Stack();
        PathRow(p, s, "images", "原始图像目录");
        PathRow(p, s, "labels", "原始标签目录");
        if (outputs)
        {
            PathRow(p, s, "outImages", "输出图像目录");
            PathRow(p, s, "outLabels", "输出标签目录");
        }
        Group(p, "路径配置", s);
    }
    private void Start(Page p, string text, string op)
    {
        var b = new Button { Content = text, Height = 38, Margin = new Thickness(0, 8, 0, 4) };
        b.Click += async (_, _) => await Run(p, op);
        p.Actions.Children.Add(b);
    }
    private static void Help(Page p, string text) => p.Body.Children.Add(new TextBlock {
        Text = text, Foreground = Gray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 8, 4, 8)
    });
    private void BuildExport()
    {
        var p = NewPage("export", "HALCON 转 YOLO");
        var s = Stack();
        PathRow(p, s, "hdict", "hdict 文件", "hdict");
        PathRow(p, s, "output", "输出目录");
        PathRow(p, s, "imageOverride", "图像根目录", "dir", true);
        Group(p, "文件路径", s);
        Help(p, "读取 HALCON DL dataset .hdict，导出 images / labels / class_info.json。支持检测矩形、实例 " +
                "mask、旋转矩形；图像根目录可用于修复迁移后无效的 image_dir。");
        Start(p, "开始转换", "export");
    }
    private void BuildImport()
    {
        var p = NewPage("import", "YOLO 转 HALCON");
        ImagePaths(p, false);
        var s = Stack();
        PathRow(p, s, "classes", "类别信息文件", "json");
        PathRow(p, s, "output", "输出 .hdict 文件", "save");
        Group(p, "转换配置", s);
        var w = Wrap();
        Check(p, w, "missingEmpty", "缺失标签按负样本处理（默认不启用）", false);
        Group(p, "标注规则", w);
        Help(p, "按类别信息、图像尺寸和 YOLO 坐标生成 HALCON DL " +
                "dataset；记录真实图像扩展名。错误样本跳过并记录日志，不覆盖已有字典。");
        Start(p, "开始转换", "import");
    }
    private void BuildTile()
    {
        var p = NewPage("tile", "图像裁切");
        ImagePaths(p, true);
        var w = Wrap();
        Num(p, w, "width", "裁切宽度 (px)", 640, 1, 8192, true);
        Num(p, w, "height", "裁切高度 (px)", 640, 1, 8192, true);
        Num(p, w, "strideX", "水平步长 (px)", 600, 1, 8192, true);
        Num(p, w, "strideY", "垂直步长 (px)", 600, 1, 8192, true);
        Num(p, w, "minArea", "最小面积 (px²)", 100, 0, 1e9);
        Num(p, w, "workers", "并行图像数 (1-4)", 1, 1, 4, true);
        Group(p, "裁切参数", w);
        w = Wrap();
        Check(p, w, "keepEmpty", "保留无标注图块（_empty 后缀）", true);
        Check(p, w, "keepPartial", "保留部分落入裁切块的对象", true);
        Check(p, w, "missingEmpty", "缺失标签按负样本处理", false);
        Check(p, w, "recursive", "递归扫描子目录", false);
        Group(p, "输出规则", w);
        Help(p, "滑动窗口覆盖边缘；小图或不足尺寸的块以黑色补齐。标注同步裁切和归一化，输出目录必须与输入分离。并行数" +
                "越高内存占用越大，大图建议先用 1。");
        Start(p, "开始裁切", "tile");
    }
    private void BuildAugment()
    {
        var p = NewPage("augment", "数据增强");
        ImagePaths(p, true);
        var w = Wrap();
        Num(p, w, "count", "每张图像增强倍数", 5, 1, 100, true);
        Num(p, w, "minArea", "最小面积 (px²)", 10, 0, 1e9);
        Num(p, w, "seed", "随机种子", 42, 0, int.MaxValue, true);
        Num(p, w, "workers", "并行图像数 (1-4)", 1, 1, 4, true);
        Check(p, w, "keepEmpty", "保留无标注图像", true);
        Check(p, w, "missingEmpty", "缺失标签按负样本处理", false);
        Check(p, w, "recursive", "递归扫描子目录", false);
        Group(p, "基本参数", w);
        var s = Stack();
        string[] keys = { "rotate", "perspective", "shift", "flip", "brightness", "contrast", "noise", "cutout" };
        string[] names = { "旋转", "透视变换", "平移", "翻转", "亮度调整", "对比度调整", "添加噪声", "随机遮挡" };
        double[] rates = { .3, .3, .3, .3, .5, .3, .3, .1 };
        for (int i = 0; i < keys.Length; i++)
        {
            var row = Wrap();
            Check(p, row, keys[i], names[i], i == 0 || i == 1 || i == 3 || i == 4);
            Num(p, row, keys[i] + "Rate", "概率", rates[i], 0, 1);
            switch (i)
            {
            case 0:
                Num(p, row, "maxAngle", "最大旋转角度", 20, 0, 360);
                break;
            case 1:
                Num(p, row, "offset", "最大透视偏移", .1, 0, .5);
                break;
            case 2:
                Num(p, row, "shiftRatio", "最大平移比例", .15, 0, .5);
                break;
            case 4:
                Num(p, row, "brightnessMin", "亮度最小因子", .8, .1, 3);
                Num(p, row, "brightnessMax", "亮度最大因子", 1.2, .1, 3);
                break;
            case 5:
                Num(p, row, "contrastMin", "对比度最小因子", .7, .1, 3);
                Num(p, row, "contrastMax", "对比度最大因子", 1.3, .1, 3);
                break;
            case 6:
                Num(p, row, "sigma", "噪声标准差", 10, 0, 100);
                break;
            case 7:
                Num(p, row, "holeSize", "遮挡块大小", 20, 1, 500, true);
                Num(p, row, "holes", "遮挡块数量", 1, 1, 20, true);
                Num(p, row, "iou", "遮挡 IoU 阈值", .2, 0, 1);
                break;
            }
            s.Children.Add(row);
        }
        Group(p, "增强功能选择及详细参数", s);
        Help(
            p,
            "按概率组合开启的增强项（至少选择一项）；逐图处理，不缓存整个数据集，随机种子便于复现；可调整并行图像数。");
        Start(p, "开始数据增强", "augment");
    }
    private void BuildPreview()
    {
        var p = NewPage("preview", "标注可视化");
        var s = Stack();
        PathRow(p, s, "images", "图像目录");
        PathRow(p, s, "labels", "标签目录");
        PathRow(p, s, "single", "单张图像", "image", true);
        Group(p, "数据路径", s);
        var row = Wrap();
        var load = new Button { Content = "加载数据" };
        load.Click += async (_, _) => await LoadPreview();
        row.Children.Add(load);
        var prev = new Button { Content = "◀ 上一张 (A)" };
        prev.Click += async (_, _) => await MovePreview(-1);
        row.Children.Add(prev);
        var next = new Button { Content = "下一张 (D) ▶" };
        next.Click += async (_, _) => await MovePreview(1);
        row.Children.Add(next);
        var num = new TextBox { Width = 65, Text = "1" };
        row.Children.Add(num);
        var jump = new Button { Content = "跳转" };
        jump.Click += async (_, _) =>
        {
            if (int.TryParse(num.Text, out int n) && n >= 1 && n <= _previewFiles.Count)
            {
                _previewIndex = n - 1;
                await ShowPreview();
            }
        };
        row.Children.Add(jump);
        p.Body.Children.Add(row);
        p.Body.Children.Add(_previewInfo);
        _previewFrame = new Border { Background = new SolidColorBrush(Color.FromRgb(44, 44, 44)), Height = 300,
                                     BorderBrush = Gray, BorderThickness = new Thickness(1), Child = _image };
        p.Body.Children.Add(_previewFrame);
        Help(p, "使用 A/D 或方向键浏览，图像按比例缩放，显示当前文件及对象数量。");
    }
}
