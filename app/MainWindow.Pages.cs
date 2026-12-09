using System.IO;
using System.Windows;
using System.Windows.Controls;
using DataEnhance.Controls;

namespace DataEnhance;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, Page> _pages = new();

    private sealed class Page
    {
        public readonly List<UIElement> Inputs = new();
        public readonly Dictionary<string, TextBox> Fields = new();
        public readonly Dictionary<string, CheckBox> Checks = new();
        public readonly Dictionary<string, (double Min, double Max, bool Int)> Rules = new();
        // Det、Seg、Obb 分别记录执行状态。重载路径会清除该页所有任务类型的记录。
        public readonly HashSet<string> ExecutedTasks = new(StringComparer.Ordinal);
        public Button? StartButton;
        public TextBox? ExecutionStatus;
    }

    /// <summary>从 XAML 的 Tag 注册表单字段。字段名直接对应 worker 参数，卡片和容器仅影响布局。</summary>
    private void RegisterPages()
    {
        foreach (TabItem tab in _tabs.Items)
        {
            if (tab.Tag is not string key)
                continue;
            var page = new Page();
            _pages.Add(key, page);
            Visit((DependencyObject)tab.Content, page, key);
            if (page.StartButton != null)
                page.StartButton.Click += async (_, _) => await Run(page, key);
        }
        RefreshAllActions();
    }

    private void Visit(DependencyObject node, Page page, string op)
    {
        if (node is PathField path)
        {
            string pathKey = (string)path.Tag;
            page.Inputs.Add(path);
            page.Fields.Add(pathKey, path.Editor);
            path.PathReloaded += (_, _) =>
            {
                page.ExecutedTasks.Clear();
                RefreshAction(page);
                if (op == "preview")
                    ClearPreview("数据路径已更改，请重新加载数据");
                else if ((op is "tile" or "augment") && (pathKey is "images" or "labels"))
                    TryAutoOutputs(page, op);
            };
            return;
        }
        if (node is NumberField number)
        {
            string key = (string)number.Tag;
            page.Inputs.Add(number);
            page.Fields.Add(key, number.Editor);
            page.Rules.Add(key, (number.Minimum, number.Maximum, number.Whole));
            return;
        }
        if (node is CheckBox check && check.Tag is string checkKey)
        {
            page.Inputs.Add(check);
            page.Checks.Add(checkKey, check);
        }
        else if (node is Button button && Equals(button.Tag, "start"))
            page.StartButton = button;
        else if (node is TextBox text && Equals(text.Tag, "executionStatus"))
            page.ExecutionStatus = text;

        if (op == "preview" && node is UIElement input && (node is Button || node is TextBox and not Controls.CopyableText))
            page.Inputs.Add(input);

        foreach (var child in LogicalTreeHelper.GetChildren(node))
            if (child is DependencyObject obj)
                Visit(obj, page, op);
    }

    /// <summary>两个源目录有效时创建同级输出目录。手动输出路径保留到下次重载输入。</summary>
    private void TryAutoOutputs(Page page, string op)
    {
        string img = page.Fields["images"].Text.Trim(), lbl = page.Fields["labels"].Text.Trim();
        if (!Path.IsPathFullyQualified(img) || !Path.IsPathFullyQualified(lbl) || !Directory.Exists(img) ||
            !Directory.Exists(lbl))
            return;
        try
        {
            img = Path.TrimEndingDirectorySeparator(Path.GetFullPath(img));
            lbl = Path.TrimEndingDirectorySeparator(Path.GetFullPath(lbl));
            string? ip = Directory.GetParent(img)?.FullName, lp = Directory.GetParent(lbl)?.FullName;
            if (ip == null || lp == null)
                throw new IOException("原始目录为磁盘根目录，无法自动生成同级输出目录。");
            string suffix = op == "tile" ? "crop" : "aug";
            string oi = Path.Combine(ip, "images_" + suffix), ol = Path.Combine(lp, "labels_" + suffix);
            try { DatasetFiles.ValidateOutputDirectories(img, lbl, oi, ol); }
            catch (Exception ex) { throw new IOException("自动输出目录与原始数据冲突或不安全：" + ex.Message, ex); }
            Directory.CreateDirectory(oi);
            Directory.CreateDirectory(ol);
            page.Fields["outImages"].Text = oi;
            page.Fields["outLabels"].Text = ol;
        }
        catch (Exception ex)
        {
            page.Fields["outImages"].Text = "";
            page.Fields["outLabels"].Text = "";
            // 日志默认折叠。路径冲突时展开，用户可以继续填写独立的输出目录。
            if (!_busy)
                _logExpander.IsExpanded = true;
            Append("自动生成输出目录失败：" + ex.Message + " 可手动指定输出目录。", true);
        }
    }

    private void RefreshAction(Page page)
    {
        if (page.StartButton == null)
            return;
        bool executed = page.ExecutedTasks.Contains(TaskName);
        page.StartButton.IsEnabled = !executed && !_busy && !_previewBusy && !_checkingHalcon;
        page.StartButton.ToolTip = _busy ? "已有任务在执行，请等待完成或停止后再启动。" :
            executed ? "已执行过。重新选择或修改路径后才能再次执行。" : null;
        if (page.ExecutionStatus != null)
        {
            bool running = _busy && ReferenceEquals(page, _activePage);
            page.ExecutionStatus.Text = running ? "任务执行中 · 参数已锁定，可切换其他页面查看" :
                executed ? "已执行 · 重新选择或修改文件路径后可再次执行" : "";
            page.ExecutionStatus.Visibility = (running || executed) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // 同时考虑批处理和预览的状态，避免一方结束时解锁另一方正在使用的输入。
    private void UpdateInteractionState()
    {
        _tabs.IsEnabled = CanBrowseDuringBatch;
        _annotationTab.IsEnabled = !_busy;
        _task.IsEnabled = !_busy && !_previewBusy;
        _obb.IsEnabled = !_busy && !_previewBusy;
        _cancel.IsEnabled = _busy && !_stopping;
        foreach (var (key, page) in _pages)
        {
            bool locked = (_busy && ReferenceEquals(page, _activePage)) ||
                          (_previewBusy && key == "preview");
            foreach (UIElement input in page.Inputs)
                input.IsEnabled = !locked;
        }
        RefreshAllActions();
    }

    private void RefreshAllActions()
    {
        foreach (var page in _pages.Values)
            RefreshAction(page);
    }
}
