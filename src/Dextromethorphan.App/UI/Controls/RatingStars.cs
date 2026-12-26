using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace Dextromethorphan.App.UI.Controls;

/// <summary>Five stars for the playing track. Choosing the current rating again clears it.</summary>
public sealed class RatingStars : StackPanel
{
    public RatingStars()
    {
        Orientation = Orientation.Horizontal;
        for (var star = 1; star <= 5; star++)
        {
            var label = star == 1 ? "1 star" : $"{star} stars";
            var button = new Button { Width = 24, Height = 24, CommandParameter = star, ToolTip = $"Rate {label}" };
            button.SetResourceReference(StyleProperty, "IconButton");
            var glyph = new TextBlock { FontFamily = new FontFamily("Segoe UI Symbol"), FontSize = 14 };
            glyph.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            glyph.SetBinding(TextBlock.TextProperty, Rating(star));
            glyph.SetBinding(OpacityProperty, Rating(star));
            button.Content = glyph;
            button.SetBinding(Button.CommandProperty, new Binding("SetCurrentRatingCommand"));
            button.SetBinding(AutomationProperties.ItemStatusProperty,
                new Binding("CurrentRating") { StringFormat = "Current rating {0} of 5" });
            AutomationProperties.SetName(button, $"Rate current track {label}");
            Children.Add(button);
        }
    }

    private static Binding Rating(int star) =>
        new("CurrentRating") { Converter = StarGlyph.Instance, ConverterParameter = star };

    // An earned star is solid; the rest are quiet outlines of the same colour.
    private sealed class StarGlyph : IValueConverter
    {
        internal static readonly StarGlyph Instance = new();
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var earned = value is int rating && rating >= (int)parameter;
            return targetType == typeof(double) ? earned ? 1d : .5 : earned ? "\u2605" : "\u2606";
        }
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
