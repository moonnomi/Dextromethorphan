using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Dextromethorphan.App;

/// <summary>One volume icon on the bar; its slider rises from it on hover or keyboard focus.</summary>
public partial class MainWindow
{
    private const double VolumeThumb = 14;
    private double _volumeBeforeMute = .5;

    // A mouse click also leaves focus behind; only focus from the keyboard or an
    // assistive tool should hold the pill open once the pointer has gone.
    private bool VolumeFocused => (VolumeButton.IsKeyboardFocused || VolumePill.IsKeyboardFocusWithin) &&
        InputManager.Current.MostRecentInputDevice is not MouseDevice;
    private bool VolumeCalled => VolumeButton.IsMouseOver || VolumeButton.IsKeyboardFocused && VolumeFocused;
    private bool VolumeWanted => _isVolumeDragging || VolumeButton.IsMouseOver || PlayerPopup.IsMouseOver || VolumeFocused;

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VolumeButton is null) return; // raised once while the markup is still loading
        VolumeButton.Content = e.NewValue switch { <= 0 => "\uE74F", < .34 => "\uE993", < .67 => "\uE994", _ => "\uE995" };
        var label = e.NewValue <= 0 ? "Unmute" : "Mute";
        VolumeButton.ToolTip = label;
        AutomationProperties.SetName(VolumeButton, label);
    }

    private void VolumeButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Volume > 0)
        {
            _volumeBeforeMute = ViewModel.Volume;
            ViewModel.Volume = 0;
        }
        else ViewModel.Volume = _volumeBeforeMute;
        OpenPopup(PlayerPage.Volume, pinned: false);
    }

    private void VolumeButton_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down)) return;
        OpenPopup(PlayerPage.Volume, pinned: false);
        VolumeSlider.Focus();
        ViewModel.Volume += e.Key == Key.Up ? .05 : -.05;
        e.Handled = true;
    }

    private void VolumePill_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // The pill is not beside its icon in the element tree, so hand focus back explicitly.
        if (e.Key == Key.Escape) VolumeButton.Focus();
        else if (e.Key == Key.Tab)
            VolumeButton.MoveFocus(new TraversalRequest(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
                ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next));
        else return;
        e.Handled = true;
    }

    private void VolumePill_PreviewMouseWheel(object sender, MouseWheelEventArgs e) => WheelVolume(e);

    private void WheelVolume(MouseWheelEventArgs e)
    {
        ViewModel.Volume += e.Delta / 120d * .04;
        e.Handled = true;
    }

    private static double VerticalRatio(double y, double height) =>
        Math.Clamp(1 - (y - VolumeThumb / 2) / Math.Max(1, height - VolumeThumb), 0, 1);
}
