using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Dextromethorphan.App.UI;
using Dextromethorphan.App.UI.Focus;

namespace Dextromethorphan.App;

/// <summary>
/// The first use of a large view loads its markup and compiles its code, which holds up the click
/// for a noticeable moment. Do that once beforehand, one view at a time, while nobody touches
/// the computer.
/// </summary>
public partial class MainWindow
{
    internal void RehearseViews()
    {
        var views = new Queue<Action>([RehearsePopup, () => FocusWindow.Rehearse(this, ViewModel), RehearseSettings]);
        var waited = 0d;
        var quiet = new DispatcherTimer(DispatcherPriority.ApplicationIdle, Dispatcher) { Interval = TimeSpan.FromSeconds(.5) };
        quiet.Tick += (_, _) =>
        {
            if (_allowClose || views.Count == 0) { quiet.Stop(); return; }
            // Rather wait for a real pause, but settle for a short one if the computer stays in use.
            waited += .5;
            if (SinceLastInput().TotalSeconds < Math.Max(.4, 1.5 - waited / 20) || SmoothScrollBehavior.IsBusy) return;
            try { views.Dequeue()(); }
            catch (Exception) { } // Opening the view for real reports what is wrong with it.
        };
        quiet.Start();
    }

    private void RehearsePopup()
    {
        if (_page != PlayerPage.None || PlayerPopup.IsVisible) return;
        foreach (var page in new FrameworkElement[] { TuningPanel, MorePanel })
        {
            page.Arrange(new Rect(PlayerPopup.SizeOf(page)));
            page.Visibility = Visibility.Collapsed;
        }
    }

    private void RehearseSettings()
    {
        if (_settingsWindow is not null) return;
        var window = new SettingsWindow(); // without the settings themselves: nothing here may change one
        try
        {
            if (window.Content is not UIElement content) return;
            var size = new Size(window.Width, window.Height);
            content.Measure(size);
            content.Arrange(new Rect(size));
        }
        finally
        {
            window.Close();
        }
    }

    private static TimeSpan SinceLastInput()
    {
        var info = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Tick)) : TimeSpan.MaxValue;
    }

    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Tick; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput info);
}
