using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Dextromethorphan.App.UI;

namespace Dextromethorphan.App;

/// <summary>
/// Volume, the dials and the three dots share one sheet of glass. Volume follows the pointer; the
/// others open on a click and stay until dismissed. Choosing another button moves the sheet there.
/// </summary>
public partial class MainWindow
{
    private enum PlayerPage { None, Volume, Tuning, More }
    private const double PopupGap = 8;
    private readonly DispatcherTimer _popupWait = new();
    private PlayerPage _page;
    private bool _popupPinned; // opened on purpose, so the pointer may leave

    private void InitializePopup()
    {
        PlayerPopup.Optics.BackdropSource = TransportShelf;
        PlayerPopup.PageResized += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_page != PlayerPage.None) PlayerPopup.Aim(PopupTarget(), AnimateMiniPlayer);
        });
        _popupWait.Tick += (_, _) =>
        {
            _popupWait.Stop();
            if (_page != PlayerPage.Volume && VolumeCalled) OpenPopup(PlayerPage.Volume, pinned: false);
            else if (_page != PlayerPage.None && !PopupHeld) ClosePopup(AnimateMiniPlayer);
        };
        MorePanel.SpeedRequested += (_, _) => OpenPopup(PlayerPage.Tuning, pinned: true);
        MorePanel.FocusViewRequested += (_, _) => ToggleFocusView();
        MorePanel.QueueRequested += (_, _) =>
        {
            ClosePopup(AnimateMiniPlayer);
            ViewModel.ToggleQueueCommand.Execute(null);
        };
        MorePanel.FullScreenRequested += async (_, _) =>
        {
            ClosePopup(AnimateMiniPlayer);
            await ToggleFullScreenAsync();
        };
    }

    private FrameworkElement PageOf(PlayerPage page) => page switch
    {
        PlayerPage.Volume => VolumePill,
        PlayerPage.Tuning => TuningPanel,
        _ => MorePanel
    };

    // The button a page belongs to; the three dots stand in for a knob that has no room.
    private FrameworkElement AnchorOf(PlayerPage page) =>
        page == PlayerPage.Volume ? VolumeButton
        : page == PlayerPage.Tuning && SpeedButton.IsVisible ? SpeedButton
        : PlaybackMenuButton.IsVisible ? PlaybackMenuButton
        : MiniOptionsButton.IsVisible ? MiniOptionsButton : FloatingTransport;

    private Rect InPopupLayer(FrameworkElement element) =>
        element.TransformToVisual(PopupLayer).TransformBounds(new Rect(element.RenderSize));

    private Rect PopupTarget()
    {
        var size = PlayerPopup.SizeOf(PageOf(_page));
        var button = InPopupLayer(AnchorOf(_page));
        var centre = button.X + button.Width / 2 - size.Width / 2;
        if (_page == PlayerPage.Volume) // rises straight from its icon
            return new Rect(new Point(Math.Clamp(centre, 4, Math.Max(4, PopupLayer.ActualWidth - size.Width - 4)), Math.Max(4, button.Y - size.Height)), size);
        var player = InPopupLayer(FloatingTransport);
        // Glass can only show what the shelf holds; the classic bar has none and reaches under the queue.
        var shelf = IsClassicLayout ? new Rect(PopupLayer.RenderSize) : InPopupLayer(TransportShelf);
        // Beside the mini-player when it would otherwise lie over it, three dots and all.
        var fits = Math.Max(player.Top, PopupLayer.ActualHeight - player.Bottom) >= size.Height + PopupGap + 4;
        var side = player.Right + PopupGap + size.Width <= shelf.Right ? player.Right + PopupGap : player.Left - PopupGap - size.Width;
        if (_squareFace && !fits && side >= shelf.Left)
            return new Rect(new Point(side, Math.Clamp(player.Top, 4, Math.Max(4, PopupLayer.ActualHeight - size.Height - 4))), size);
        // Above the player, or below it when the mini-player is near the top.
        var above = player.Top - size.Height - PopupGap >= 4 || player.Top > PopupLayer.ActualHeight - player.Bottom;
        var left = Math.Clamp(centre, shelf.Left + PopupGap, Math.Max(shelf.Left + PopupGap, shelf.Right - size.Width - PopupGap));
        var top = above ? player.Top - size.Height - PopupGap : player.Bottom + PopupGap;
        return new Rect(new Point(left, Math.Clamp(top, 4, Math.Max(4, PopupLayer.ActualHeight - size.Height - 4))), size);
    }

    private void OpenPopup(PlayerPage page, bool pinned)
    {
        _popupWait.Stop();
        if (_page == page)
        {
            _popupPinned |= pinned;
            return;
        }
        (_page, _popupPinned) = (page, pinned);
        PlaceNotice();
        if (page == PlayerPage.More) MorePanel.Prepare(_squareFace, ShuffleButton.Visibility != Visibility.Visible, _isFullScreen);
        PlayerPopup.Optics.Visibility = IsClassicLayout ? Visibility.Collapsed : Visibility.Visible; // the classic bar has no glass
        PlayerPopup.Show(PageOf(page), InPopupLayer(AnchorOf(page)), PopupTarget(), page == PlayerPage.Volume ? 0 : .5, AnimateMiniPlayer);
        if (!pinned) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_page != page || PlayerPopup.IsKeyboardFocusWithin && page == PlayerPage.Tuning && TuningPanel.IsKeyboardFocusWithin) return;
            if (page == PlayerPage.Tuning) TuningPanel.Speed.Focus();
            else PlayerPopup.Focus(); // Tab then starts at the first star
        });
    }

    // Notices appear where the larger pages open, so they step aside to the top meanwhile.
    private void PlaceNotice()
    {
        var aside = _page is PlayerPage.Tuning or PlayerPage.More;
        NoticeToast.VerticalAlignment = aside ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        NoticeToast.Margin = aside ? new Thickness(0, 14, 0, 0) : new Thickness(0, 0, 0, IsClassicLayout ? 110 : 124);
    }

    private void TogglePopup(PlayerPage page)
    {
        if (_page == page && _popupPinned) ClosePopup(AnimateMiniPlayer);
        else OpenPopup(page, pinned: true);
    }

    internal void ClosePopup(bool animate)
    {
        _popupWait.Stop();
        if (_page == PlayerPage.None)
        {
            if (!animate) PlayerPopup.Close(default, false); // it may still be on its way out
            return;
        }
        var anchor = AnchorOf(_page);
        (_page, _popupPinned) = (PlayerPage.None, false);
        PlaceNotice();
        if (PlayerPopup.IsKeyboardFocusWithin)
        {
            if (anchor.IsVisible && anchor.Focusable) anchor.Focus();
            else Keyboard.ClearFocus();
        }
        PlayerPopup.Close(InPopupLayer(anchor), animate);
    }

    private bool PopupHeld => _page switch
    {
        PlayerPage.Volume => VolumeWanted,
        PlayerPage.None => false,
        _ => _popupPinned || SpeedButton.IsMouseOver || PlayerPopup.IsMouseOver || PlayerPopup.IsKeyboardFocusWithin
    };

    /// <summary>Open, keep or put away whatever follows the pointer.</summary>
    private void RefreshPopup()
    {
        if (_page != PlayerPage.Volume && VolumeCalled)
        {
            // On a narrow bar the volume rises over Play, so passing across the icon on the way there must
            // not open it. Nor should it take the glass from something opened on purpose. Resting there does.
            var passing = !VolumeButton.IsKeyboardFocused &&
                (_popupPinned || _page == PlayerPage.None && FloatingTransport.ActualWidth < CompactPlayerWidth);
            if (passing) WaitForPopup(350);
            else OpenPopup(PlayerPage.Volume, pinned: false);
        }
        // Long enough to cross from the button to the glass, short enough not to linger.
        else if (_page != PlayerPage.None && !PopupHeld) WaitForPopup(_page == PlayerPage.Volume ? 220 : 600);
        else _popupWait.Stop();
    }

    private void WaitForPopup(int milliseconds)
    {
        _popupWait.Stop();
        _popupWait.Interval = TimeSpan.FromMilliseconds(milliseconds);
        _popupWait.Start();
    }

    private void PopupHover_Changed(object sender, MouseEventArgs e) => RefreshPopup();
    private void PopupFocus_Changed(object sender, DependencyPropertyChangedEventArgs e) => RefreshPopup();
    private void SpeedButton_Click(object sender, RoutedEventArgs e) => TogglePopup(PlayerPage.Tuning);
    private void MoreButton_Click(object sender, RoutedEventArgs e) => TogglePopup(PlayerPage.More);

    // Scrolling over the knob shows the dial turning; the glass leaves with the pointer.
    private void WheelSpeed(MouseWheelEventArgs e)
    {
        e.Handled = true;
        OpenPopup(PlayerPage.Tuning, pinned: false);
        TuningPanel.Speed.Step(Math.Sign(e.Delta), Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
    }

    private bool EscapePopup()
    {
        if (_page is PlayerPage.None or PlayerPage.Volume || TuningPanel.IsEditing) return false;
        if (_page == PlayerPage.More && MorePanel.IsListOpen) MorePanel.ShowHome();
        else ClosePopup(AnimateMiniPlayer);
        return true;
    }

    // A press elsewhere puts the glass away; it still reaches what was pressed. The player's own
    // buttons decide for themselves, and using a page the pointer brought up keeps it open.
    private void PressAroundPopup()
    {
        if (_page == PlayerPage.None) return;
        if (PlayerPopup.IsMouseOver) _popupPinned |= _page != PlayerPage.Volume;
        else if (!new FrameworkElement[] { VolumeButton, SpeedButton, PlaybackMenuButton, MiniOptionsButton }.Any(x => x.IsMouseOver))
            ClosePopup(AnimateMiniPlayer);
    }
}
