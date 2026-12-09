using System.IO;
using System.Windows;

namespace DataEnhance.Annotations;

public partial class ExportAnnotations : Window
{
    internal ExportOptions? Options { get; private set; }

    internal ExportAnnotations(AnnotationTask task, string defaultDirectory)
    {
        InitializeComponent();
        FormatList.ItemsSource = AnnotationExporter.Choices(task);
        FormatList.SelectedIndex = 0;
        Destination.Editor.Text = defaultDirectory;
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        string directory = Destination.Editor.Text.Trim();
        if (!Directory.Exists(directory))
        {
            ErrorText.Text = "请选择有效的导出目录。";
            return;
        }
        var format = (AnnotationExporter.FormatChoice)FormatList.SelectedItem;
        Options = new(format.Value, directory, CurrentImageOnly.IsChecked == true, CopyImages.IsChecked == true);
        DialogResult = true;
    }
}
