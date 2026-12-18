using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using Dextromethorphan.App.UI;

namespace Dextromethorphan.App;

/// <summary>The floating bar and square are two poses of one native transport, not two players.</summary>
public partial class MainWindow
{
    private sealed class TransportGrab(Point press, TransportPose start, bool mini)
    {
        internal Point Press { get; } = press;
        internal Point Last { get; set; } = press;
        internal TransportPose Start { get; } = start;
        internal bool WasMini { get; } = mini;
        internal bool Moved { get; set; }
        internal long SampleTime { get; set; } = Environment.TickCount64;
        internal double MixPerMs { get; set; }
    }

    private TransportGrab? _transportGrab;
    private TransportPose _transportPose;
    private Point? _miniAnchor;
    private bool _miniDetached;
    private bool _squareFace;
    private bool _classicTransportFace;
    private bool _lastPoseWasClassic;
    private double _settleTangent;
    private AnimationClock? _transportSettle;
    private TransportPose _settleFrom;
    private TransportPose _settleTo;
    internal bool IsMiniPlayerDetached => _miniDetached;
    internal bool IsMiniPlayerAnimating => _transportSettle is not null;
    private bool IsClassicLayout => ViewModel?.SettingsWorkspace.IsClassicPlayerLayout == true;
    private bool AnimateMiniPlayer => !SystemParameters.HighContrast && ViewModel is not null
        && MotionPolicy.IsEnabled(ViewModel.AnimationsEnabled);

    private void TransportStage_Loaded(object sender, RoutedEventArgs e)
    {
        Deactivated -= TransportWindow_Deactivated;
        Deactivated += TransportWindow_Deactivated;
        RefitTransport();
    }

    private void TransportStage_Unloaded(object sender, RoutedEventArgs e)
    {
        Deactivated -= TransportWindow_Deactivated;
        CancelTransportSliderInput();
        StopTransportClock();
        ClearTransportGrab();
    }

    private void TransportWindow_Deactivated(object? sender, EventArgs e)
    {
        // Cancel only gestures owned by this transport, never another window's capture.
        CancelTransportSliderInput();
        if (_transportGrab is not null || IsMiniPlayerAnimating) RefitTransport();
    }

    private void TransportStage_SizeChanged(object sender, SizeChangedEventArgs e) => RefitTransport();

    private void RefitTransport()
    {
        if (TransportStage is null || FloatingTransport is null || TransportStage.ActualWidth < 1 ||
            TransportStage.ActualHeight < 1) return;
        StopTransportClock();
        ClearTransportGrab();
        ApplyPlayerLayoutChrome();
        SetTransportPose(CommittedTransportPose());
    }

    private void ApplyPlayerLayoutChrome()
    {
        var classic = IsClassicLayout;
        if (_classicTransportFace != classic)
        {
            _miniDetached = false;
            _classicTransportFace = classic;
            TransportGrip.Visibility = classic ? Visibility.Collapsed : Visibility.Visible;
            if (classic) PlayerOptics.Visibility = Visibility.Collapsed;
            else PlayerOptics.ClearValue(VisibilityProperty);
            AutomationProperties.SetName(TransportGrip, "Open mini-player");
            AutomationProperties.SetHelpText(TransportGrip, "Pull up, click, or press Enter to open the mini-player.");
            AutomationProperties.SetName(FloatingTransport, classic ? "Fixed playback controls" : "Floating playback controls");
            TransportGrip.ToolTip = "Pull up or click for mini-player";
            NoticeToast.Margin = classic ? new Thickness(0, 0, 0, 110) : new Thickness(0, 0, 0, 124);
        }
        NowPlayingHost.Margin = classic || _miniDetached ? default : ScrollTail.DockClearance;
    }

    private TransportPose CommittedTransportPose()
    {
        var size = TransportStage.RenderSize;
        if (IsClassicLayout) return new(MiniPlayerGeometry.ClassicDock(size), 0);
        return _miniDetached
            ? new(_miniAnchor is { } a ? MiniPlayerGeometry.SquareAt(size, a) : MiniPlayerGeometry.DefaultSquare(size), 1)
            : new(MiniPlayerGeometry.Dock(size), 0);
    }

    private void TransportGrip_Down(object sender, MouseButtonEventArgs e)
    {
        if (!e.Handled && e.ChangedButton == MouseButton.Left) BeginTransportGrip(e.GetPosition(TransportStage));
        // Native ButtonBase owns focus, capture, ordinary clicks, and UI Automation Invoke.
    }

    private void TransportGrip_Move(object sender, MouseEventArgs e)
    {
        if (_transportGrab is null) return;
        if (e.LeftButton != MouseButtonState.Pressed || !TransportGrip.IsMouseCaptured)
        {
            CancelTransportGrip();
            return;
        }
        if (MoveTransportGrip(e.GetPosition(TransportStage))) e.Handled = true;
    }

    private void TransportGrip_Up(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || !EndTransportGrip(e.GetPosition(TransportStage))) return;
        e.Handled = true; // Suppress the native click ONLY when the grip actually travelled.
        if (TransportGrip.IsMouseCaptured) TransportGrip.ReleaseMouseCapture();
    }

    private void TransportGrip_LostCapture(object sender, MouseEventArgs e)
    {
        if (!TransportGrip.IsMouseCaptured) CancelTransportGrip();
    }

    internal void BeginTransportGrip(Point point)
    {
        if (IsClassicLayout || _transportGrab is not null || _transportPose.Frame.Width < 1 ||
            Mouse.Captured is { } owner && !ReferenceEquals(owner, TransportGrip)) return;
        // Interrupt the spring at its displayed pose, never by jumping to its future endpoint.
        StopTransportClock();
        _transportGrab = new(point, _transportPose, _miniDetached);
    }

    internal bool MoveTransportGrip(Point point)
    {
        if (_transportGrab is not { } g) return false;
        if (point == g.Last) return g.Moved;
        var delta = point - g.Press;
        if (!g.Moved && !MiniPlayerGeometry.PassedDragThreshold(delta)) return false;
        if (!g.Moved) TransportGrip.Cursor = g.WasMini ? Cursors.SizeAll : Cursors.SizeNS;
        g.Moved = true;
        var stage = TransportStage.RenderSize;
        var pose = g.WasMini
            ? MiniPlayerGeometry.Drag(stage, g.Start, point, delta, point - g.Last, AnimateMiniPlayer)
            : MiniPlayerGeometry.Pull(stage, g.Start, delta, AnimateMiniPlayer);
        var now = Environment.TickCount64;
        g.MixPerMs = (pose.Mix - _transportPose.Mix) / Math.Max(8, now - g.SampleTime);
        g.SampleTime = now;
        SetTransportPose(pose);
        g.Last = point;
        return true;
    }

    internal bool EndTransportGrip(Point point)
    {
        if (_transportGrab is not { } g) return false;
        if (g.Last != point) MoveTransportGrip(point);
        _transportGrab = null;
        TransportGrip.Cursor = Cursors.Hand;
        if (!g.Moved)
        {
            // A paused mid-spring press can end just outside the native button without a click.
            SettleTransport();
            return false;
        }
        var delta = point - g.Press;
        var stage = TransportStage.RenderSize;
        var detached = g.WasMini ? !MiniPlayerGeometry.ShouldDock(stage, g.Start.Frame, point, delta)
            : MiniPlayerGeometry.ShouldDetach(delta);
        if (detached) _miniAnchor = new(g.Start.Frame.X + g.Start.Frame.Width / 2 + delta.X, g.Start.Frame.Y + delta.Y);
        // A held-still release eases out; a moving finger hands its remaining speed to
        // the contour. No second preview or transform is removed on mouse-up.
        var freshness = Math.Clamp(1 - (Environment.TickCount64 - g.SampleTime) / 100d, 0, 1);
        CommitMiniPlayer(detached, freshness * g.MixPerMs);
        return true;
    }

    private void ClearTransportGrab()
    {
        _transportGrab = null;
        if (TransportGrip is not null) TransportGrip.Cursor = Cursors.Hand;
        if (TransportGrip?.IsMouseCaptured == true) TransportGrip.ReleaseMouseCapture();
    }

    internal bool CancelTransportGrip()
    {
        if (_transportGrab is null) return false;
        ClearTransportGrab();
        SettleTransport();
        return true;
    }

    private void TransportGrip_Click(object sender, RoutedEventArgs e) => CommitMiniPlayer(!_miniDetached);
    private void MiniDockButton_Click(object sender, RoutedEventArgs e) => CommitMiniPlayer(false);

    private void CommitMiniPlayer(bool detached, double mixPerMs = 0)
    {
        if (IsClassicLayout || TransportStage.ActualWidth < 1) return;
        if (MiniDockButton.IsKeyboardFocusWithin || MiniOptionsButton.IsKeyboardFocusWithin ||
            detached && (PlayerUtilities.IsKeyboardFocusWithin || LoveButton.IsKeyboardFocusWithin ||
                TransportRating.IsKeyboardFocusWithin || ShuffleButton.IsKeyboardFocusWithin || RepeatButton.IsKeyboardFocusWithin))
            TransportGrip.Focus();
        _miniDetached = detached;
        // Fixed Now Playing content must end above the dock. When it becomes
        // a movable square, return this space without changing regular shelves.
        ApplyPlayerLayoutChrome();
        if (detached)
        {
            // Store a reachable position, not an unbounded coordinate after dragging outside the app.
            var rect = CommittedTransportPose().Frame;
            _miniAnchor = new(rect.X + rect.Width / 2, rect.Y);
        }
        AutomationProperties.SetName(TransportGrip, detached ? "Move or dock mini-player" : "Open mini-player");
        AutomationProperties.SetHelpText(TransportGrip, detached
            ? "Drag to move; pull down to dock. Arrow keys move the player. Enter or Escape docks."
            : "Pull up, click, or press Enter to open the mini-player.");
        TransportGrip.ToolTip = detached ? "Drag to move · click to dock" : "Pull up or click for mini-player";
        SettleTransport(mixPerMs);
    }

    // Called before the shell's normal fullscreen/Space shortcuts. Those shortcuts still
    // belong to the rest of the app; only the grip, explicit dock button or active drag wins.
    private bool TryHandleMiniPlayerKey(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape && CancelTransportGrip()) { e.Handled = true; return true; }
        if (key == Key.Escape && _miniDetached && FloatingTransport.IsKeyboardFocusWithin)
        {
            CommitMiniPlayer(false);
            e.Handled = true;
            return true;
        }
        var grip = TransportGrip.IsKeyboardFocused;
        if ((grip || MiniDockButton.IsKeyboardFocused) && Keyboard.Modifiers == ModifierKeys.None
            && key is Key.Space or Key.Return)
        {
            if (!e.IsRepeat && _transportGrab is null) CommitMiniPlayer(grip && !_miniDetached);
            e.Handled = true;
            return true;
        }
        if (!grip || !_miniDetached || _transportGrab is not null ||
            (Keyboard.Modifiers & ~ModifierKeys.Shift) != ModifierKeys.None) return false;
        var step = Keyboard.Modifiers == ModifierKeys.Shift ? 48d : 12d;
        var delta = key switch
        {
            Key.Left => new Vector(-step, 0), Key.Right => new Vector(step, 0),
            Key.Up => new Vector(0, -step), Key.Down => new Vector(0, step),
            _ => new Vector()
        };
        if (delta.LengthSquared == 0) return false;
        var current = CommittedTransportPose().Frame;
        _miniAnchor = new(current.X + current.Width / 2 + delta.X, current.Y + delta.Y);
        CommitMiniPlayer(true);
        e.Handled = true;
        return true;
    }

    // One finite WPF clock; no CompositionTarget.Rendering subscription, polling or idle timer.
    // Each tick changes actual layout, not a texture transform. The rounded clip, live sibling
    // crop and crisp controls therefore get the same arranged rectangle in the same layout pass.
    private void SettleTransport(double mixPerMs = 0)
    {
        StopTransportClock();
        var target = CommittedTransportPose();
        if (!AnimateMiniPlayer || !TransportStage.IsLoaded || _transportPose == target)
        {
            SetTransportPose(target);
            return;
        }
        _settleFrom = _transportPose;
        _settleTo = target;
        var remaining = target.Mix - _settleFrom.Mix;
        var time = Math.Round(170 + 150 * Math.Sqrt(Math.Abs(remaining)));
        _settleTangent = Math.Abs(remaining) > .001 ? Math.Clamp(mixPerMs * time / remaining, 0, 1.6) : 0;
        var animation = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(time)) { FillBehavior = FillBehavior.Stop };
        _transportSettle = (AnimationClock)animation.CreateClock(hasControllableRoot: true);
        _transportSettle.CurrentTimeInvalidated += TransportClock_Tick;
        _transportSettle.Completed += TransportClock_Completed;
        _transportSettle.Controller!.Begin();
    }

    private void TransportClock_Tick(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _transportSettle) || _transportSettle?.CurrentProgress is not { } t) return;
        if (!AnimateMiniPlayer) { TransportClock_Completed(sender, e); return; }
        SetTransportPose(MiniPlayerGeometry.Settle(_settleFrom, _settleTo, t, TransportStage.RenderSize, _settleTangent));
    }

    private void TransportClock_Completed(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _transportSettle)) return;
        StopTransportClock();
        SetTransportPose(CommittedTransportPose());
    }

    private void StopTransportClock()
    {
        if (_transportSettle is not { } clock) return;
        _transportSettle = null;
        clock.CurrentTimeInvalidated -= TransportClock_Tick;
        clock.Completed -= TransportClock_Completed;
        clock.Controller?.Remove();
    }

    private void SetTransportPose(TransportPose pose)
    {
        var previous = _transportPose;
        _transportPose = pose;
        var r = pose.Frame;
        if (r.X != previous.Frame.X || double.IsNaN(Canvas.GetLeft(FloatingTransport))) Canvas.SetLeft(FloatingTransport, r.X);
        if (r.Y != previous.Frame.Y || double.IsNaN(Canvas.GetTop(FloatingTransport))) Canvas.SetTop(FloatingTransport, r.Y);
        if (r.Width != previous.Frame.Width) FloatingTransport.Width = r.Width;
        if (r.Height != previous.Frame.Height) FloatingTransport.Height = r.Height;
        // Ordinary free dragging often changes only the location. Do not update unrelated
        // control values, dynamic resource bindings, art geometry or the shader in that path.
        var classic = IsClassicLayout;
        if (r.Size == previous.Frame.Size && pose.Mix == previous.Mix && classic == _lastPoseWasClassic) return;
        _lastPoseWasClassic = classic;
        var miniFace = pose.Mix >= .46;
        if (miniFace != _squareFace) SetTransportFace(miniFace, r.Width);
        if (classic) PlayerBody.Margin = new Thickness(14, 8, 14, 8);
        else if (!miniFace) PlayerBody.Margin = new Thickness(14, 16, 14, 6);
        var radius = classic ? 0 : 19 + Math.Round(5 * pose.Mix);
        var corner = new CornerRadius(radius);
        PlayerSleeve.CornerRadius = TransportGlass.CornerRadius = TransportShadow.CornerRadius = corner;
        PlayerOptics.CornerRadius = radius;
        if (miniFace)
        {
            // The painted grip stays small, but the blank header between More and Dock
            // is also a safe drag surface. The sleeve, title, controls and slider are not.
            TransportGrip.Width = Math.Clamp(r.Width - 92, 78, 224);
            var art = Math.Clamp(Math.Min(r.Height - 161, r.Width - 40), 12, 136);
            TransportArtworkButton.Width = TransportArtworkButton.Height = art + 2;
            TransportArtSleeve.Width = TransportArtSleeve.Height = art;
        }
        // Pass through an almost invisible midpoint instead of scaling text, icons or a
        // frozen screenshot. Never fade in high-contrast/reduced-motion mode.
        var distance = miniFace ? (pose.Mix - .46) / .32 : (.46 - pose.Mix) / .24;
        PlayerBody.Opacity = AnimateMiniPlayer ? Math.Clamp(distance, .06, 1) : 1;
    }

    private void SetTransportFace(bool mini, double width)
    {
        _squareFace = mini;
        var star = new GridLength(1, GridUnitType.Star);
        var zero = new GridLength(0);
        PlayerBody.Margin = mini ? new Thickness(18, 31, 18, 12) : new Thickness(14, 16, 14, 6);
        PlayerBody.RowDefinitions[1].Height = new GridLength(mini ? 48 : 24);
        PlayerBody.RowDefinitions[2].Height = new GridLength(mini ? 24 : 0);
        PlayerIdentity.RowDefinitions[1].Height = new GridLength(mini ? 42 : 0);
        PlayerIdentity.ColumnDefinitions[0].Width = mini ? star : GridLength.Auto;
        PlayerIdentity.ColumnDefinitions[1].Width = mini ? zero : star;
        PlayerIdentity.ColumnDefinitions[2].Width = mini ? zero : GridLength.Auto;
        Grid.SetColumn(TransportIdentityText, mini ? 0 : 1);
        Grid.SetRow(TransportIdentityText, mini ? 1 : 0);
        TransportIdentityText.Margin = mini ? default : new Thickness(6, 0, 0, 0);
        TransportTitleButton.HorizontalContentAlignment = mini ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        TransportTitle.TextAlignment = TransportArtist.TextAlignment = mini ? TextAlignment.Center : TextAlignment.Left;
        if (mini) TransportTitle.FontSize = 15;
        else TransportTitle.ClearValue(FontSizeProperty);
        MiniOptionsButton.Visibility = MiniDockButton.Visibility = MiniSleeveFallback.Visibility =
            mini ? Visibility.Visible : Visibility.Collapsed;
        PlayerUtilities.Visibility = TransportArtGlyph.Visibility = mini ? Visibility.Collapsed : Visibility.Visible;
        TransportGrip.Height = mini ? 24 : 16;
        if (!mini) TransportGrip.Width = 78;
        TransportArtSleeve.CornerRadius = new CornerRadius(mini ? 11 : 7);
        Grid.SetColumn(PlaybackButtons, mini ? 0 : 1);
        Grid.SetRow(PlaybackButtons, mini ? 1 : 0);
        Grid.SetRow(TransportSeek, mini ? 2 : 1);
        if (mini)
        {
            PlayerBody.ColumnDefinitions[0].Width = star;
            PlayerBody.ColumnDefinitions[1].Width = PlayerBody.ColumnDefinitions[2].Width = zero;
            Grid.SetRowSpan(PlayerIdentity, 1);
            Grid.SetColumn(TransportSeek, 0);
            TransportSeek.Margin = new Thickness(0);
            ShuffleButton.Visibility = RepeatButton.Visibility = LoveButton.Visibility =
                TransportRating.Visibility = Visibility.Collapsed;
            ViewModel.SetShellAllowsSpectrum(false);
        }
        else
        {
            TransportArtworkButton.Width = TransportArtworkButton.Height = 49;
            TransportArtSleeve.Width = TransportArtSleeve.Height = 46;
            ApplyTransportLayout(width, ResponsiveShellMetrics.ForWidth(ActualWidth));
        }
    }
}
