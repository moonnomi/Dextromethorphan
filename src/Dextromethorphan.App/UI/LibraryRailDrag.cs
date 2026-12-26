using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Dextromethorphan.App.UI;

/// <summary>One travelling optical plate for the sidebar. Native radio buttons own
/// click, keyboard, automation and selection; a pointer drag commits only on release.</summary>
public static class LibraryRailDrag
{
    public static readonly DependencyProperty LensProperty = DependencyProperty.RegisterAttached(
        "Lens", typeof(FrameworkElement), typeof(LibraryRailDrag), new PropertyMetadata(null, OnLensChanged));

    // Pass the label-free rail inlay through either navigation group's control templates.
    public static readonly DependencyProperty BackdropSourceProperty = DependencyProperty.RegisterAttached(
        "BackdropSource", typeof(FrameworkElement), typeof(LibraryRailDrag),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));

    // Only the moving proxy needs explicit registration after a render-only transform.
    public static readonly DependencyProperty DragOpticsProperty = DependencyProperty.RegisterAttached(
        "DragOptics", typeof(TransportOptics), typeof(LibraryRailDrag), new PropertyMetadata(null));

    public static readonly DependencyProperty AnimationsEnabledProperty = DependencyProperty.RegisterAttached(
        "AnimationsEnabled", typeof(bool), typeof(LibraryRailDrag), new PropertyMetadata(true, OnAnimationsEnabledChanged));

    private static readonly DependencyPropertyKey SelectionSuppressedPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "SelectionSuppressed", typeof(bool), typeof(LibraryRailDrag), new PropertyMetadata(false));

    public static readonly DependencyProperty SelectionSuppressedProperty = SelectionSuppressedPropertyKey.DependencyProperty;

    private static readonly DependencyPropertyKey IsDropTargetPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "IsDropTarget", typeof(bool), typeof(LibraryRailDrag), new PropertyMetadata(false));

    public static readonly DependencyProperty IsDropTargetProperty = IsDropTargetPropertyKey.DependencyProperty;

    private static readonly DependencyPropertyKey IsLensInFlightPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "IsLensInFlight", typeof(bool), typeof(LibraryRailDrag), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
    public static readonly DependencyProperty IsLensInFlightProperty = IsLensInFlightPropertyKey.DependencyProperty;
    public static bool GetIsLensInFlight(DependencyObject element) => (bool)element.GetValue(IsLensInFlightProperty);

    private static readonly DependencyProperty ControllerProperty = DependencyProperty.RegisterAttached(
        "Controller", typeof(Controller), typeof(LibraryRailDrag), new PropertyMetadata(null));

    public static void SetLens(DependencyObject element, FrameworkElement value) => element.SetValue(LensProperty, value);
    public static FrameworkElement? GetLens(DependencyObject element) => (FrameworkElement?)element.GetValue(LensProperty);
    public static void SetBackdropSource(DependencyObject element, FrameworkElement? value) => element.SetValue(BackdropSourceProperty, value);
    public static FrameworkElement? GetBackdropSource(DependencyObject element) => (FrameworkElement?)element.GetValue(BackdropSourceProperty);
    public static void SetDragOptics(DependencyObject element, TransportOptics? value) => element.SetValue(DragOpticsProperty, value);
    public static TransportOptics? GetDragOptics(DependencyObject element) => (TransportOptics?)element.GetValue(DragOpticsProperty);
    public static void SetAnimationsEnabled(DependencyObject element, bool value) => element.SetValue(AnimationsEnabledProperty, value);
    public static bool GetAnimationsEnabled(DependencyObject element) => (bool)element.GetValue(AnimationsEnabledProperty);
    public static bool GetSelectionSuppressed(DependencyObject element) => (bool)element.GetValue(SelectionSuppressedProperty);
    public static bool GetIsDropTarget(DependencyObject element) => (bool)element.GetValue(IsDropTargetProperty);

    internal static Controller? GetController(Panel panel) => (Controller?)panel.GetValue(ControllerProperty);

    private static void OnLensChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not Panel rail) return;
        GetController(rail)?.Dispose();
        if (e.NewValue is FrameworkElement lens)
            rail.SetValue(ControllerProperty, new Controller(rail, lens));
        else
            rail.ClearValue(ControllerProperty);
    }

    private static void OnAnimationsEnabledChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false && sender is Panel rail) GetController(rail)?.RestoreLens();
    }

    internal sealed class Controller : IDisposable
    {
        private readonly Panel _rail;
        private readonly FrameworkElement _lens;
        private readonly TranslateTransform _position = new();
        private readonly ScaleTransform _stretch = new();
        private readonly Func<bool> _canFloat;
        private Window? _window;
        private RadioButton? _selected;
        private double _dragOriginY;
        private RadioButton? _source;
        private RadioButton? _candidate;
        private RadioButton? _suppressedSource;
        private RadioButton? _suppressedDestination;
        private Point _press;
        private Rect _origin;
        private bool _takingCapture;
        private bool _dragging;
        private readonly RailFlight _flight = new();
        private RadioButton? _pressedRow;
        private double _heldY;
        private double _destinationY;
        private bool _flying;
        private bool _awake;
        private TimeSpan _lastFrame;

        internal Controller(Panel rail, FrameworkElement lens, Func<bool>? motionPolicy = null)
        {
            _rail = rail;
            _lens = lens;
            _canFloat = motionPolicy ?? (() => MotionPolicy.IsEnabled(GetAnimationsEnabled(_rail))
                                               && !SystemParameters.HighContrast
                                               && (GetDragOptics(_lens)?.MayRefract ?? true));
            _selected = _rail.Children.OfType<RadioButton>().FirstOrDefault(tab => tab.IsChecked == true);
            _lens.IsHitTestVisible = false;
            _lens.RenderTransformOrigin = new Point(.5, .5);
            _lens.RenderTransform = new TransformGroup { Children = { _stretch, _position } };
            _lens.Visibility = Visibility.Collapsed;
            _rail.AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler(OnSelectionChanged), true);
            _rail.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnMouseDown), true);
            _rail.AddHandler(Mouse.PreviewMouseMoveEvent, new MouseEventHandler(OnMouseMove), true);
            _rail.AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler(OnMouseUp), true);
            _rail.AddHandler(Mouse.LostMouseCaptureEvent, new MouseEventHandler(OnLostCapture), true);
            _rail.PreviewMouseWheel += OnWheel;
            _rail.IsVisibleChanged += OnRailVisibilityChanged;
            _rail.IsEnabledChanged += OnRailVisibilityChanged;
            _rail.SizeChanged += OnRailSizeChanged;
            _rail.Loaded += OnLoaded;
            _rail.Unloaded += OnUnloaded;
            if (_rail.IsLoaded) AttachWindow();
        }

        internal bool IsDragging => _dragging;
        internal bool IsAwake => _awake;

        // The bound CurrentView (or RadioButton's native click) is the only source of truth.
        // A checked event observes that transition without adding input handlers that
        // re-execute Navigate or delay keyboard/UIA selection.
        private void OnSelectionChanged(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is not RadioButton tab || !ReferenceEquals(VisualTreeHelper.GetParent(tab), _rail))
                return;
            var previous = _selected;
            _selected = tab;
            if (ReferenceEquals(previous, tab) || (_flying && ReferenceEquals(_suppressedDestination, tab)))
                return;

            // First selection, reduced motion, or navigation to an off-screen row:
            // reveal the real checked indicator directly, never fly in from nowhere.
            if (previous is null || !_canFloat() || !HasVisibleBounds(previous) || !HasVisibleBounds(tab)
                || !VisibleRailBounds().IntersectsWith(BoundsOf(tab))
                || (!_flying && !VisibleRailBounds().IntersectsWith(BoundsOf(previous))))
            {
                RestoreLens();
                return;
            }

            // Late input during a flight retargets *the existing visible plate*.
            // The old source/destination remain real, hittable radio buttons throughout.
            if (_suppressedSource is null)
            {
                _origin = BoundsOf(previous);
                ShowLens(previous);
            }
            SnapTo(tab);
        }

        private void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left)
            {
                Cancel();
                return;
            }
            if (e.Handled) return;
            PressRow(HitTarget(e.GetPosition(_rail), command: null));
            if (e.ClickCount == 1 && Keyboard.Modifiers == ModifierKeys.None)
                Press(e.GetPosition(_rail));
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (_source is not null && Move(e.GetPosition(_rail), e.LeftButton == MouseButtonState.Pressed))
                e.Handled = true;
        }

        private void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            PressRow(null);
            if (e.ChangedButton == MouseButton.Left && _source is not null && Release(e.GetPosition(_rail)))
                e.Handled = true;
        }

        private void OnLostCapture(object sender, MouseEventArgs e)
        {
            if (!_takingCapture) PressRow(null);
            if (_takingCapture || _source is null) return;
            if (_dragging && Mouse.Captured != _rail || !_dragging && e.OriginalSource == _source && Mouse.Captured != _source)
                Cancel();
        }

        private void OnWheel(object sender, MouseWheelEventArgs e)
        {
            if (_source is not null) Cancel();
            // Do not consume the wheel; the rail's ScrollViewer still handles it.
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _selected = _rail.Children.OfType<RadioButton>().FirstOrDefault(tab => tab.IsChecked == true);
            AttachWindow();
        }
        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            Cancel();
            DetachWindow();
        }

        private void OnRailVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is false) Cancel();
        }

        private void OnRailSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_source is not null || _suppressedSource is not null) Cancel();
        }

        private void OnSourceUnchecked(object sender, RoutedEventArgs e) => Cancel();
        private void OnWindowDeactivated(object? sender, EventArgs e) => Cancel();

        private void OnWindowKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && CancelActivePress()) e.Handled = true;
        }

        private void AttachWindow()
        {
            var window = Window.GetWindow(_rail);
            if (ReferenceEquals(window, _window)) return;
            DetachWindow();
            _window = window;
            if (_window is null) return;
            _window.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnWindowKeyDown), true);
            _window.Deactivated += OnWindowDeactivated;
        }

        private void DetachWindow()
        {
            if (_window is null) return;
            _window.RemoveHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnWindowKeyDown));
            _window.Deactivated -= OnWindowDeactivated;
            _window = null;
        }

        // Shared coordinate entry points: tests can exercise the WPF layouts and commands
        // without delivering mouse input to a foreground window on the user's desktop.
        internal void Press(Point point)
        {
            if (_source is not null) return;
            var source = HitTarget(point, command: null);
            if (source?.IsChecked != true || source.ClickMode != ClickMode.Release) return;
            _press = point;
            _origin = BoundsOf(source);
            _source = source;
            source.Unchecked += OnSourceUnchecked;
            // Leave down unhandled, so an ordinary click keeps native focus and capture.
        }

        internal bool Move(Point point, bool leftButtonDown, Func<bool>? capture = null)
        {
            if (_source is not { } source) return false;
            if (!leftButtonDown || !CanActivate(source))
            {
                var consumed = _dragging;
                Cancel();
                return consumed;
            }

            if (!_dragging)
            {
                if (!PassedThreshold(point - _press, SystemParameters.MinimumVerticalDragDistance))
                    return false;
                _takingCapture = true;
                try
                {
                    // A ButtonBase releases its native press when we take capture.
                    _dragging = capture is null ? _rail.CaptureMouse() : capture();
                }
                finally { _takingCapture = false; }
                if (!_dragging)
                {
                    ClearSource();
                    return false;
                }
                _rail.SetCurrentValue(FrameworkElement.CursorProperty, Cursors.SizeNS);
                if (_canFloat())
                {
                    // Catch the glass where it is if a drag interrupts a tap mid-flight.
                    _dragOriginY = _flying ? _position.Y : _origin.Top;
                    RestoreLens();
                    ShowLens(source);
                    _flight.Place(_dragOriginY);
                    _position.Y = _dragOriginY;
                }
            }

            var target = HitTarget(point, source.Command);
            SetCandidate(ReferenceEquals(target, source) ? null : target);
            if (_suppressedSource is not null)
            {
                if (!_canFloat()) RestoreLens();
                else
                {
                    // Past either end the rail gives a little and pulls back, instead of stopping dead.
                    var wanted = _dragOriginY + point.Y - _press.Y;
                    var top = Math.Clamp(wanted, 0, Math.Max(0, _rail.ActualHeight - _origin.Height));
                    _heldY = top + 7 * Math.Tanh((wanted - top) / 40);
                    Wake();
                }
            }
            return true;
        }

        internal bool Release(Point point)
        {
            if (_source is not { } source) return false;
            var moved = _dragging;
            var hit = moved && CanActivate(source) ? HitTarget(point, source.Command) : null;
            var destination = ReferenceEquals(hit, source) ? null : hit;
            ClearSource();
            if (!moved) return false; // Native mouse-up still owns a simple click.

            SetCandidate(null);
            ReleaseRailCapture();
            SnapTo(destination ?? source);
            if (destination is not null)
            {
                if (source.IsKeyboardFocusWithin) destination.Focus();
                Invoke(destination);
            }
            return true;
        }

        internal bool CancelActivePress() => _source is not null && Cancel();

        internal bool Cancel()
        {
            var source = _source;
            var moved = _dragging;
            ClearSource();
            SetCandidate(null);
            RestoreLens();
            if (moved) ReleaseRailCapture();
            else if (source?.IsMouseCaptured == true) source.ReleaseMouseCapture();
            return source is not null;
        }

        private void ClearSource()
        {
            if (_source is not null) _source.Unchecked -= OnSourceUnchecked;
            _source = null;
            _dragging = false;
        }

        private void ReleaseRailCapture()
        {
            _rail.ClearValue(FrameworkElement.CursorProperty);
            if (_rail.IsMouseCaptured) _rail.ReleaseMouseCapture();
        }

        private void ShowLens(RadioButton source)
        {
            _suppressedSource = source;
            _rail.SetValue(IsLensInFlightPropertyKey, true);
            source.SetValue(SelectionSuppressedPropertyKey, true);
            _lens.Width = _origin.Width;
            _lens.Height = _origin.Height;
            _position.X = _origin.Left;
            _position.Y = _heldY = _origin.Top;
            _flight.Place(_origin.Top);
            _stretch.ScaleX = _stretch.ScaleY = 1;
            _lens.Visibility = Visibility.Visible;
        }

        private void SnapTo(RadioButton tab)
        {
            if (_suppressedSource is null || !_canFloat() || !HasVisibleBounds(tab))
            {
                RestoreLens();
                return;
            }
            if (!ReferenceEquals(_suppressedDestination, _suppressedSource))
                _suppressedDestination?.ClearValue(SelectionSuppressedPropertyKey);
            _suppressedDestination = tab;
            tab.SetValue(SelectionSuppressedPropertyKey, true);
            _destinationY = BoundsOf(tab).Top;
            _flight.Aim(_destinationY);
            _flying = true;
            if (GlyphOf(tab) is { } glyph) PressSpring.Pop(glyph, 1, from: .72, milliseconds: 620);
            Wake();
        }

        // One callback moves the plate, its stretch and its sampled crop together; separate
        // compositor animations can show the plate a frame ahead of what it refracts.
        // Subscribed only in flight or while a held lens is still reacting.
        private void OnRendering(object? sender, EventArgs e)
        {
            var now = ((RenderingEventArgs)e).RenderingTime;
            if (now == _lastFrame) return;
            var seconds = _lastFrame == TimeSpan.Zero ? 1 / 60d : (now - _lastFrame).TotalSeconds;
            _lastFrame = now;
            Advance(seconds);
        }

        internal void Advance(double seconds)
        {
            if (_suppressedSource is null || !_canFloat()) { RestoreLens(); return; }
            if (!_flying)
            {
                if (!_flight.Hold(_heldY, seconds)) Sleep();
                ShowFrame();
                return;
            }
            if (_flight.Fly(_destinationY, seconds)) ShowFrame();
            else RestoreLens(); // hand over to the real, checked row beneath
        }

        private void ShowFrame()
        {
            _position.Y = _flight.Y;
            _stretch.ScaleX = _flight.ScaleX;
            _stretch.ScaleY = _flight.ScaleY;
            if (GetDragOptics(_lens) is not { } optics) return;
            optics.Magnification = Math.Clamp(_flight.Lift, 0, 1.2) * .10;
            optics.RefreshBackdropPosition();
        }

        private void Wake()
        {
            if (_awake) return;
            _awake = true;
            _lastFrame = TimeSpan.Zero;
            CompositionTarget.Rendering += OnRendering;
        }

        private void Sleep()
        {
            if (!_awake) return;
            _awake = false;
            CompositionTarget.Rendering -= OnRendering;
        }

        internal void RestoreLens()
        {
            Sleep();
            _flying = false;
            if (_suppressedSource is null && _suppressedDestination is null) return;
            _lens.Visibility = Visibility.Collapsed;
            _rail.ClearValue(IsLensInFlightPropertyKey);
            _suppressedSource?.ClearValue(SelectionSuppressedPropertyKey);
            _suppressedDestination?.ClearValue(SelectionSuppressedPropertyKey);
            _suppressedSource = null;
            _suppressedDestination = null;
        }

        // Rows react through a transform inside their template. The row itself keeps its layout
        // and hit bounds, and the live lens sees the reaction because it samples the real ink.
        private static ScaleTransform? InkOf(RadioButton tab) => TransformOf(tab, "RowInk");
        private static ScaleTransform? GlyphOf(RadioButton tab) => TransformOf(tab, "Glyph");
        private static ScaleTransform? TransformOf(RadioButton tab, string part)
        {
            if (tab.Template?.FindName(part, tab) is not FrameworkElement element) return null;
            if (element.RenderTransform is ScaleTransform { IsFrozen: false } existing) return existing;
            var scale = new ScaleTransform(1, 1);
            element.RenderTransformOrigin = part == "Glyph" ? new Point(.5, .5) : new Point(.12, .5);
            element.RenderTransform = scale;
            return scale;
        }

        private void PressRow(RadioButton? tab)
        {
            if (_pressedRow is { } old && InkOf(old) is { } released)
            {
                if (_canFloat()) PressSpring.Pop(released, 1);
                else PressSpring.Stop(released);
            }
            _pressedRow = null;
            if (tab is null || !_canFloat() || InkOf(tab) is not { } ink) return;
            _pressedRow = tab;
            PressSpring.Squeeze(ink, .93);
        }

        private void SetCandidate(RadioButton? target)
        {
            if (ReferenceEquals(target, _candidate)) return;
            _candidate?.ClearValue(IsDropTargetPropertyKey);
            _candidate = target;
            _candidate?.SetValue(IsDropTargetPropertyKey, true);
        }

        private RadioButton? HitTarget(Point point, ICommand? command)
        {
            var viewport = VisibleRailBounds();
            if (!viewport.Contains(point)) return null;
            foreach (UIElement child in _rail.Children)
            {
                if (child is RadioButton tab && HasVisibleBounds(tab)
                    && (command is null || ReferenceEquals(tab.Command, command))
                    && BoundsOf(tab).Contains(point) && CanActivate(tab))
                    return tab;
            }
            return null;
        }

        private Rect VisibleRailBounds()
        {
            var viewport = new Rect(_rail.RenderSize);
            for (Visual? visual = _rail; visual is not null; visual = VisualTreeHelper.GetParent(visual) as Visual)
            {
                if (visual is UIElement { Visibility: not Visibility.Visible }) return Rect.Empty;
                if (visual == _rail || visual is not FrameworkElement element
                                    || (!element.ClipToBounds && element is not ScrollContentPresenter)) continue;
                var transform = visual.TransformToDescendant(_rail);
                if (transform is null) return Rect.Empty;
                viewport.Intersect(transform.TransformBounds(new Rect(element.RenderSize)));
            }
            return viewport;
        }

        private Rect BoundsOf(RadioButton tab) => new(tab.TranslatePoint(new Point(), _rail), tab.RenderSize);

        private bool HasVisibleBounds(RadioButton tab) =>
            tab.Visibility == Visibility.Visible && tab.RenderSize.Width > 0 && tab.RenderSize.Height > 0
            && ReferenceEquals(VisualTreeHelper.GetParent(tab), _rail);

        private static bool CanActivate(RadioButton tab) => tab.IsEnabled && (tab.Command switch
        {
            RoutedCommand routed => routed.CanExecute(tab.CommandParameter, tab.CommandTarget ?? tab),
            ICommand command => command.CanExecute(tab.CommandParameter),
            _ => false
        });

        private static void Invoke(RadioButton tab)
        {
            if (!CanActivate(tab)) return;
            if (tab.Command is RoutedCommand routed)
                routed.Execute(tab.CommandParameter, tab.CommandTarget ?? tab);
            else
                tab.Command?.Execute(tab.CommandParameter);
        }

        internal static bool PassedThreshold(Vector delta, double systemMinimum) =>
            Math.Abs(delta.Y) >= Math.Max(6, systemMinimum) && Math.Abs(delta.Y) >= Math.Abs(delta.X);

        public void Dispose()
        {
            Cancel();
            DetachWindow();
            _rail.RemoveHandler(ToggleButton.CheckedEvent, new RoutedEventHandler(OnSelectionChanged));
            _rail.RemoveHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnMouseDown));
            _rail.RemoveHandler(Mouse.PreviewMouseMoveEvent, new MouseEventHandler(OnMouseMove));
            _rail.RemoveHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler(OnMouseUp));
            _rail.RemoveHandler(Mouse.LostMouseCaptureEvent, new MouseEventHandler(OnLostCapture));
            _rail.PreviewMouseWheel -= OnWheel;
            _rail.IsVisibleChanged -= OnRailVisibilityChanged;
            _rail.IsEnabledChanged -= OnRailVisibilityChanged;
            _rail.SizeChanged -= OnRailSizeChanged;
            _rail.Loaded -= OnLoaded;
            _rail.Unloaded -= OnUnloaded;
        }
    }
}
