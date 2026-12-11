using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace DataEnhance.Annotations;

public partial class OpenAnnotationDataset : Window
{
    internal AnnotationOptions? Options { get; private set; }

    internal OpenAnnotationDataset(AnnotationOptions defaults, bool showOutputFormat = true)
    {
        InitializeComponent();
        SourcePath.Text = defaults.Source;
        LabelPath.Editor.Text = defaults.Labels;
        ClassPath.Editor.Text = defaults.Classes;
        IncludeSubfolders.IsChecked = defaults.Recursive;
        TaskType.SelectedIndex = (int)defaults.Task;
        AngleUnit.SelectedIndex = defaults.Degrees ? 1 : 0;
        NewObbFormat.SelectedIndex = defaults.AngleOutput ? 1 : 0;
        NewObbFormatLabel.Visibility = NewObbFormat.Visibility = showOutputFormat ? Visibility.Visible : Visibility.Collapsed;
        UpdateAngleOptions();
        TaskType.SelectionChanged += (_, _) => UpdateAngleOptions();
    }

    private void UpdateAngleOptions() =>
        AngleOptions.Visibility = TaskType.SelectedIndex == (int)AnnotationTask.Obb ? Visibility.Visible : Visibility.Collapsed;

    private void ChooseDirectory_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择图像目录" };
        if (Directory.Exists(SourcePath.Text))
            dialog.InitialDirectory = SourcePath.Text;
        if (dialog.ShowDialog(this) == true)
            SourcePath.Text = dialog.FolderName;
    }

    private void ChooseImage_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择图像文件",
            Filter = "图像 (*.jpg;*.jpeg;*.png;*.bmp;*.tif;*.tiff)|*.jpg;*.jpeg;*.png;*.bmp;*.tif;*.tiff"
        };
        if (Directory.Exists(SourcePath.Text))
            dialog.InitialDirectory = SourcePath.Text;
        if (dialog.ShowDialog(this) == true)
            SourcePath.Text = dialog.FileName;
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        string source = SourcePath.Text.Trim();
        if (!Directory.Exists(source) && !File.Exists(source))
        {
            OpenError.Text = "请选择存在的图像目录或文件。";
            SourcePath.Focus();
            return;
        }
        Options = new(source, LabelPath.Editor.Text.Trim(), ClassPath.Editor.Text.Trim(),
                      (AnnotationTask)TaskType.SelectedIndex, IncludeSubfolders.IsChecked == true,
                      AngleUnit.SelectedIndex == 1, NewObbFormat.SelectedIndex == 1);
        DialogResult = true;
    }
}
