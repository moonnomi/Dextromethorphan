using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Dextromethorphan.App.UI;

namespace Dextromethorphan.App;

public partial class MainWindow
{
    private const double CompactPlayerWidth = 645;
    private string? _seekGesturePath;

    private void TransportSlider_LostCapture(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(sender, SeekSlider) && !SeekSlider.IsMouseCaptured) CancelPointerSeek();
        if (ReferenceEquals(sender, VolumeSlider) && !VolumeSlider.IsMouseCaptured) CancelPointerVolume();
    }

    private bool CancelPointerSeek()
    {
        if (!_isSeekDragging) return false;
        _isSeekDragging = false;
        _seekGesturePath = null;
        if (SeekSlider.IsMouseCaptured) SeekSlider.ReleaseMouseCapture();
        ViewModel.CancelSeekPreview(); // never commit an abandoned preview to the engine
        SeekSlider.GetBindingExpression(System.Windows.Controls.Primitives.RangeBase.ValueProperty)?.UpdateTarget();
        return true;
    }

    private bool CancelPointerVolume()
    {
        if (!_isVolumeDragging) return false;
        _isVolumeDragging = false;
        // Volume is live; keep the last applied value and relinquish only our own capture.
        if (VolumeSlider.IsMouseCaptured) VolumeSlider.ReleaseMouseCapture();
        RefreshVolumeReveal();
        return true;
    }

    private bool CancelTransportSliderInput()
    {
        var sought = CancelPointerSeek();
        return CancelPointerVolume() || sought;
    }

    private void FloatingTransport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && ViewModel is not null)
            ApplyTransportLayout(e.NewSize.Width, ResponsiveShellMetrics.ForWidth(ActualWidth));
    }

    private void ApplyTransportLayout(double width, ResponsiveShellMetrics shell)
    {
        if (width <= 0 || PlayerBody is null || _squareFace) return;
        var compact = width < CompactPlayerWidth;
        // The shelf, not the monitor, owns the transport. A left or right inspector
        // can make it compact while the main window is still quite wide.
        // Equal sides keep Play in the true centre of the glass.
        var side = Math.Min(shell.PlayerIdentityWidth, Math.Clamp(width * .265, 186, 300));
        var first = compact ? new GridLength(1, GridUnitType.Star) : new GridLength(side);
        var middle = compact ? new GridLength(width < 372 ? 136 : 200) : new GridLength(1, GridUnitType.Star);
        var utility = compact ? 0 : side;
        PlayerBody.ColumnDefinitions[0].Width = first;
        PlayerBody.ColumnDefinitions[1].Width = middle;
        PlayerBody.ColumnDefinitions[2].Width = new GridLength(utility);
        Grid.SetRowSpan(PlayerIdentity, compact ? 1 : 2);
        Grid.SetColumn(TransportSeek, compact ? 0 : 1);
        TransportSeek.Margin = compact ? new Thickness(2, 0, 9, 0) : new Thickness(9, 0, 9, 0);
        Grid.SetColumn(PlayerUtilities, compact ? 1 : 2);
        Grid.SetRow(PlayerUtilities, compact ? 1 : 0);
        Grid.SetRowSpan(PlayerUtilities, compact ? 1 : 2);
        // Below this the title would have no room left; both modes then move to More.
        ShuffleButton.Visibility = RepeatButton.Visibility = width < 372 ? Visibility.Collapsed : Visibility.Visible;
        ShuffleButton.Width = RepeatButton.Width = compact ? 32 : 40;
        foreach (var button in new[] { VolumeButton, TransportQueueButton, FocusViewButton, PlaybackMenuButton })
        {
            button.Width = compact ? 27 : 32;
            button.Height = compact ? 24 : 32;
        }
    }

    // A wheel notch over the glass should move the shelf just as it does in the
    // open gutter. Route the wheel, never a click, to the UI under this point.
    private void FloatingTransport_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0 || Mouse.Captured is not null) return;
        if (VolumeButton.IsMouseOver) { WheelVolume(e); return; }
        var hit = TransportBackdropSource.InputHitTest(e.GetPosition(TransportBackdropSource));
        if (hit is not DependencyObject target) return;
        var element = target as UIElement ?? DependencyObjectTree.FindAncestor<UIElement>(target);
        if (element is null) return;
        MouseWheelEventArgs Wheel(RoutedEvent routed) => new(e.MouseDevice, e.Timestamp, e.Delta)
            { RoutedEvent = routed, Source = element };
        var preview = Wheel(Mouse.PreviewMouseWheelEvent);
        element.RaiseEvent(preview);
        if (!preview.Handled)
        {
            var wheel = Wheel(Mouse.MouseWheelEvent);
            element.RaiseEvent(wheel);
            e.Handled = wheel.Handled;
        }
        else e.Handled = true;
    }

    // Standard scroll-into-view only knows the list's physical viewport. When
    // keyboard navigation lands behind the card, reveal the focus target above it.
    private void BrowseSurface_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is not FrameworkElement target) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!target.IsKeyboardFocusWithin || !target.IsVisible || !FloatingTransport.IsVisible
                || DependencyObjectTree.FindAncestor<ScrollViewer>(target) is not { } viewer
                || viewer.ScrollableHeight <= 0 || !TransportBackdropSource.IsAncestorOf(viewer)) return;
            try
            {
                var focus = target.TransformToVisual(viewer).TransformBounds(new Rect(target.RenderSize));
                var card = FloatingTransport.TransformToVisual(viewer).TransformBounds(new Rect(FloatingTransport.RenderSize));
                if (!focus.IntersectsWith(card)) return;
                if (_miniDetached)
                {
                    // A floating square may sit at the top, unlike a docked footer:
                    // revealing the target beneath it can be the shorter (or only) route.
                    var below = card.Bottom + 6 - focus.Top;
                    var above = focus.Bottom - card.Top + 6;
                    if (focus.Bottom + below <= viewer.ActualHeight &&
                        below <= viewer.VerticalOffset && (below < above || above > viewer.ScrollableHeight - viewer.VerticalOffset))
                    {
                        viewer.ScrollToVerticalOffset(viewer.VerticalOffset - below);
                        return;
                    }
                }
                var heightAboveCard = Math.Max(0, card.Top - 6);
                var shift = focus.Height > heightAboveCard ? focus.Top : focus.Bottom - heightAboveCard;
                if (shift > 0) viewer.ScrollToVerticalOffset(Math.Min(viewer.ScrollableHeight, viewer.VerticalOffset + shift));
            }
            catch (InvalidOperationException) { /* Recycled or navigated away before focus settled. */ }
        }, DispatcherPriority.Loaded);
    }

    private void AppendTransportOptions(ContextMenu menu)
    {
        if (_squareFace)
        {
            // The square keeps its face uncluttered. Its menu still reaches the docked
            // bar's volume and fullscreen controls, as well as its normal playback options.
            var volume = new MenuItem { Header = $"Volume ({ViewModel.Volume:P0})" };
            foreach (var level in new[] { 0d, .25, .5, .75, 1d })
            {
                var item = new MenuItem { Header = level == 0 ? "Mute" : $"{level:P0}", IsCheckable = true,
                    IsChecked = Math.Abs(ViewModel.Volume - level) < .001 };
                item.Click += (_, _) => ViewModel.Volume = level;
                volume.Items.Add(item);
            }
            menu.Items.Add(volume);
            var focus = new MenuItem { Header = "Focus view" };
            focus.Click += FocusView_Click;
            menu.Items.Add(focus);
            menu.Items.Add(new MenuItem { Header = ViewModel.QueueButtonText, Command = ViewModel.ToggleQueueCommand });
        }
        var full = new MenuItem { Header = _isFullScreen ? "Exit full screen" : "Full screen", InputGestureText = "F11" };
        full.Click += async (_, _) => await ToggleFullScreenAsync();
        menu.Items.Add(full);
        menu.Items.Add(new MenuItem { Header = ViewModel.LoveText, Command = ViewModel.LoveCommand });
        if (ShuffleButton.Visibility != Visibility.Visible)
        {
            menu.Items.Add(new MenuItem { Header = "Shuffle", Command = ViewModel.ToggleShuffleCommand,
                IsCheckable = true, IsChecked = ViewModel.IsShuffleEnabled });
            menu.Items.Add(new MenuItem { Header = ViewModel.RepeatText, Command = ViewModel.CycleRepeatCommand,
                IsCheckable = true, IsChecked = ViewModel.IsRepeatEnabled });
        }
        var ratings = new MenuItem { Header = "Rate current track" };
        for (var value = 1; value <= 5; value++)
        {
            ratings.Items.Add(new MenuItem { Header = value == 1 ? "1 star" : $"{value} stars",
                Command = ViewModel.SetCurrentRatingCommand, CommandParameter = value,
                IsCheckable = true, IsChecked = ViewModel.CurrentRating == value });
        }
        menu.Items.Add(ratings);
        menu.Items.Add(new Separator());
    }
}
