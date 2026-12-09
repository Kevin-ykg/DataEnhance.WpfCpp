using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DataEnhance.Controls;

public sealed class CopyableText : TextBox
{
    private sealed class ReadOnlyTextPeer(TextBox owner) : TextBoxAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;
    }

    public static readonly DependencyProperty ActivateListItemProperty = DependencyProperty.Register(
        nameof(ActivateListItem), typeof(bool), typeof(CopyableText));

    private Point _press;

    public bool ActivateListItem
    {
        get => (bool)GetValue(ActivateListItemProperty);
        set => SetValue(ActivateListItemProperty, value);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ReadOnlyTextPeer(this);

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        _press = e.GetPosition(this);
        base.OnPreviewMouseLeftButtonDown(e);
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        Vector delta = e.GetPosition(this) - _press;
        if (!ActivateListItem || SelectionLength > 0 ||
            Math.Abs(delta.X) >= SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(delta.Y) >= SystemParameters.MinimumVerticalDragDistance)
            return;
        // 单击行内文字可选择条目，拖动文字时保留当前图像和文本选区。
        for (DependencyObject? parent = this; parent != null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is ListBoxItem item)
            {
                item.IsSelected = true;
                break;
            }
    }
}
