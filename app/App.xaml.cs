using System.Windows;
using System.Windows.Controls;
using System.Runtime.InteropServices;
namespace DataEnhance;
public partial class App : Application
{
    private void CopyCaption_Click(object sender, RoutedEventArgs e)
    {
        var menu = ItemsControl.ItemsControlFromItemContainer((MenuItem)sender) as ContextMenu;
        string? caption = menu?.PlacementTarget switch
        {
            HeaderedContentControl item => item.Header as string,
            ContentControl item => item.Content as string,
            _ => null
        };
        if (string.IsNullOrWhiteSpace(caption) && menu?.PlacementTarget is DependencyObject control)
            caption = System.Windows.Automation.AutomationProperties.GetName(control);
        if (string.IsNullOrWhiteSpace(caption))
            return;
        try { Clipboard.SetText(caption); }
        catch (ExternalException) { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }
}
