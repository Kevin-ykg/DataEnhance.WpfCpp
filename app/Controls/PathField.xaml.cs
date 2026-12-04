using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace DataEnhance.Controls;

/// <summary>A reusable path picker with a display-only watermark and explicit reload notification.</summary>
public partial class PathField : UserControl
{
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(PathField), new PropertyMetadata(""));
    public static readonly DependencyProperty PlaceholderProperty =
        DependencyProperty.Register(nameof(Placeholder), typeof(string), typeof(PathField), new PropertyMetadata(""));
    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }
    public string Placeholder
    {
        get => (string)GetValue(PlaceholderProperty);
        set => SetValue(PlaceholderProperty, value);
    }
    public string Kind { get; set; } = "dir";
    public TextBox Editor => Input;
    public event EventHandler? PathReloaded;

    public PathField()
    {
        InitializeComponent();
        UpdateWatermark();
    }

    private void UpdateWatermark()
    {
        if (Watermark != null && Input != null)
            Watermark.Visibility = string.IsNullOrWhiteSpace(Input.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Input_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateWatermark();
        PathReloaded?.Invoke(this, EventArgs.Empty);
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? selected = null;
            if (Kind == "dir")
            {
                var dialog = new OpenFolderDialog { Title = Title };
                if (Directory.Exists(Input.Text))
                    dialog.InitialDirectory = Input.Text;
                if (dialog.ShowDialog(Window.GetWindow(this)) == true)
                    selected = dialog.FolderName;
            }
            else if (Kind == "save")
            {
                var dialog = new SaveFileDialog { Filter = "HALCON 字典 (*.hdict)|*.hdict", DefaultExt = ".hdict",
                                                  OverwritePrompt = true };
                if (dialog.ShowDialog(Window.GetWindow(this)) == true)
                    selected = dialog.FileName;
            }
            else
            {
                var dialog = new OpenFileDialog { Filter = Kind switch {
                    "hdict" => "HALCON 字典 (*.hdict)|*.hdict", "json" => "类别信息 (*.json)|*.json",
                    _ => "图像|*.jpg;*.jpeg;*.png;*.bmp;*.tif;*.tiff|所有文件|*.*"
                } };
                if (dialog.ShowDialog(Window.GetWindow(this)) == true)
                    selected = dialog.FileName;
            }
            if (selected != null)
            {
                // Selecting the same path is an explicit reload (e.g. new data in an existing directory).
                bool same = string.Equals(Input.Text, selected, StringComparison.Ordinal);
                Input.Text = selected;
                if (same)
                    PathReloaded?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "路径选择错误");
        }
    }
}
