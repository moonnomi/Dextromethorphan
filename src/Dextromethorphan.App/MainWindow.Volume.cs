using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Dextromethorphan.App;

/// <summary>One volume icon on the bar; a vertical glass pill rises from it on hover or keyboard focus.</summary>
public partial class MainWindow
{
    private const double VolumeThumb = 14;
    private readonly DispatcherTimer _volumeWait = new();
    private readonly ScaleTransform _volumeScale = new(.7, .5);
    private bool _volumeOpen;
    private double _volumeBeforeMute = .5;

    private void InitializeVolumePill()
    {
        VolumePill.RenderTransform = _volumeScale;
        VolumePill.Opacity = 0;
        _volumeWait.Tick -= VolumeWait_Tick;
        _volumeWait.Tick += VolumeWait_Tick;
    }

    // A mouse click also leaves focus behind; only focus from the keyboard or an
    // assistive tool should hold the pill open once the pointer has gone.
    private bool VolumeFocused => (VolumeButton.IsKeyboardFocused || VolumePill.IsKeyboardFocusWithin) &&
        InputManager.Current.MostRecentInputDevice is not MouseDevice;
    private bool VolumeWanted => _isVolumeDragging || VolumeButton.IsMouseOver || VolumePill.IsMouseOver || VolumeFocused;

    private void VolumeHover_Changed(object sender, MouseEventArgs e) => RefreshVolumeReveal();
    private void VolumeFocus_Changed(object sender, DependencyPropertyChangedEventArgs e) => RefreshVolumeReveal();

    private void RefreshVolumeReveal()
    {
        if (!VolumeWanted)
        {
            // Long enough to cross from the icon to the pill, short enough not to linger.
            WaitForVolume(220);
            return;
        }
        // On a narrow bar the pill rises over Play, so passing across the icon on the way
        // there must not open it. Resting on the icon still does.
        if (!_volumeOpen && FloatingTransport.ActualWidth < CompactPlayerWidth && !VolumeFocused)
        {
            WaitForVolume(350);
            return;
        }
        _volumeWait.Stop();
        OpenVolume();
    }

    private void WaitForVolume(int milliseconds)
    {
        _volumeWait.Stop();
        _volumeWait.Interval = TimeSpan.FromMilliseconds(milliseconds);
        _volumeWait.Start();
    }

    private void VolumeWait_Tick(object? sender, EventArgs e)
    {
        _volumeWait.Stop();
        if (VolumeWanted) OpenVolume();
        else CloseVolume(AnimateMiniPlayer);
    }

    private void OpenVolume()
    {
        if (_volumeOpen || !VolumeButton.IsVisible) return;
        _volumeOpen = true;
        var icon = VolumeButton.TranslatePoint(new Point(VolumeButton.ActualWidth / 2, 0), VolumeLayer);
        Canvas.SetLeft(VolumePill, Math.Clamp(icon.X - VolumePill.Width / 2, 4, Math.Max(4, VolumeLayer.ActualWidth - VolumePill.Width - 4)));
        Canvas.SetTop(VolumePill, Math.Max(4, icon.Y - VolumePill.Height));
        VolumeOptics.Visibility = IsClassicLayout ? Visibility.Collapsed : Visibility.Visible; // the classic bar has no glass
        VolumePill.Visibility = Visibility.Visible;
        MoveVolumePill(open: true, AnimateMiniPlayer);
    }

    private void CloseVolume(bool animate)
    {
        _volumeWait.Stop();
        if (!_volumeOpen) return;
        _volumeOpen = false;
        if (VolumePill.IsKeyboardFocusWithin && VolumeButton.IsVisible) VolumeButton.Focus();
        MoveVolumePill(open: false, animate);
    }

    private void MoveVolumePill(bool open, bool animate)
    {
        var (x, y, opacity) = open ? (1d, 1d, 1d) : (.7, .5, 0d);
        if (!animate)
        {
            _volumeScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _volumeScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            VolumePill.BeginAnimation(OpacityProperty, null);
            (_volumeScale.ScaleX, _volumeScale.ScaleY, VolumePill.Opacity) = (x, y, opacity);
            FinishVolumePill();
            return;
        }
        IEasingFunction ease = open ? new BackEase { Amplitude = .45, EasingMode = EasingMode.EaseOut }
            : new CubicEase { EasingMode = EasingMode.EaseIn };
        DoubleAnimation To(double value, int milliseconds, IEasingFunction? easing) =>
            new(value, TimeSpan.FromMilliseconds(milliseconds)) { EasingFunction = easing };
        var stretch = To(y, open ? 330 : 150, ease);
        // A render transform schedules no layout, so the glass is told about each step.
        stretch.CurrentTimeInvalidated += (_, _) => VolumeOptics.RefreshBackdropPosition();
        stretch.Completed += (_, _) => { if (_volumeOpen == open) FinishVolumePill(); };
        _volumeScale.BeginAnimation(ScaleTransform.ScaleXProperty, To(x, open ? 260 : 150, ease));
        _volumeScale.BeginAnimation(ScaleTransform.ScaleYProperty, stretch);
        VolumePill.BeginAnimation(OpacityProperty, To(opacity, open ? 110 : 140, null));
    }

    private void FinishVolumePill()
    {
        if (_volumeOpen) VolumeOptics.RefreshBackdropPosition();
        else VolumePill.Visibility = Visibility.Collapsed; // releases its glass surfaces
    }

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
    }

    private void VolumeButton_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down)) return;
        OpenVolume();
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
