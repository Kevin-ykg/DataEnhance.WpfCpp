using System.Windows;
using System.Windows.Controls;

namespace DataEnhance.Controls;

/// <summary>Numeric form field. Validation metadata lives alongside its XAML declaration.</summary>
public partial class NumberField : UserControl
{
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(NumberField), new PropertyMetadata(""));
    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(string), typeof(NumberField), new PropertyMetadata("0"));
    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }
    public string Value
    {
        get => (string)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }
    public double Minimum { get; set; }
    public double Maximum { get; set; }
    public bool Whole { get; set; }
    public TextBox Editor => Input;
    public NumberField() => InitializeComponent();
}
