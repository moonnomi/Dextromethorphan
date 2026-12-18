using System.Windows;
using System.Windows.Controls;

namespace Dextromethorphan.App.UI;

/// <summary>
/// Populates local view resources when a UserControl is instantiated in a
/// headless unit test where <see cref="Application.Current"/> is null.
/// Zero-cost at normal runtime.
/// </summary>
internal static class StandaloneResourceFallback
{
    public static void Ensure(ResourceDictionary resources)
    {
        var app = Application.Current;
        if (app is not null
            && !app.Dispatcher.HasShutdownStarted
            && !app.Dispatcher.HasShutdownFinished
            && app.Resources.Contains("BoolToVisibility"))
        {
            return;
        }

        if (!resources.Contains("BoolToVisibility"))
            resources["BoolToVisibility"] = new BooleanToVisibilityConverter();
        if (!resources.Contains("InverseBoolToVisibility"))
            resources["InverseBoolToVisibility"] = new InverseBooleanToVisibilityConverter();

        resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri(
                "/Dextromethorphan;component/UI/Styles/Theme.xaml",
                UriKind.Relative)
        });
    }
}
