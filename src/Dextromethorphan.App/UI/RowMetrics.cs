using System.Windows;

namespace Dextromethorphan.App.UI;

/// <summary>
/// Sizes handed down to virtualized rows by property inheritance. An ancestor binding inside an
/// item template resolves only after the row's first measure, so a virtualizing panel sees rows of
/// almost no height and builds several screens of them. Inherited values are there from the start.
/// </summary>
public static class RowMetrics
{
    public static readonly DependencyProperty HeightProperty = Register("Height");
    public static readonly DependencyProperty WidthProperty = Register("Width");
    public static readonly DependencyProperty TileSizeProperty = Register("TileSize");
    public static readonly DependencyProperty MetadataHeightProperty = Register("MetadataHeight");

    public static double GetHeight(DependencyObject element) => (double)element.GetValue(HeightProperty);
    public static void SetHeight(DependencyObject element, double value) => element.SetValue(HeightProperty, value);
    public static double GetWidth(DependencyObject element) => (double)element.GetValue(WidthProperty);
    public static void SetWidth(DependencyObject element, double value) => element.SetValue(WidthProperty, value);
    public static double GetTileSize(DependencyObject element) => (double)element.GetValue(TileSizeProperty);
    public static void SetTileSize(DependencyObject element, double value) => element.SetValue(TileSizeProperty, value);
    public static double GetMetadataHeight(DependencyObject element) => (double)element.GetValue(MetadataHeightProperty);
    public static void SetMetadataHeight(DependencyObject element, double value) => element.SetValue(MetadataHeightProperty, value);

    private static DependencyProperty Register(string name) => DependencyProperty.RegisterAttached(
        name, typeof(double), typeof(RowMetrics),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.Inherits));
}
