using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace Dextromethorphan.App.UI.Tuning;

/// <summary>
/// A weighted dial for speed or pitch. Turn it, scroll over it, step it with the arrow keys, or
/// click its number and type. Shift gives fine steps and a double-click returns it to normal.
/// </summary>
public sealed class TuningDial : Grid
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(DialKind), typeof(TuningDial), new PropertyMetadata(DialKind.Speed, Changed));
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(TuningDial),
        new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, Changed));
    /// <summary>Whether the knob moves with weight or simply jumps into place.</summary>
    public static readonly DependencyProperty AnimatedProperty = DependencyProperty.Register(
        nameof(Animated), typeof(bool), typeof(TuningDial), new PropertyMetadata(true));
    private static readonly DependencyPropertyKey DescriptionKey = DependencyProperty.RegisterReadOnly(
        nameof(Description), typeof(string), typeof(TuningDial), new PropertyMetadata(""));
    public static readonly DependencyProperty DescriptionProperty = DescriptionKey.DependencyProperty;

    private const double Sweep = Math.PI * 1.5; // from stop to stop
    private readonly DialFace _face = new();
    private readonly TextBox _number = new() { Visibility = Visibility.Collapsed };
    private double _hand; // where an unhindered knob would be
    private Point _last, _press;
    private bool _moved, _onNumber, _turning;

    public TuningDial()
    {
        Focusable = true;
        FocusVisualStyle = null; // the face draws its own ring
        Background = Brushes.Transparent;
        Cursor = Cursors.Hand;
        ToolTip = "Turn or scroll. Click the number to type.\nHold Shift for fine steps, double-click to reset.";
        ToolTipService.SetInitialShowDelay(this, 900);
        _number.SetResourceReference(StyleProperty, "DialNumberBox");
        _number.LostKeyboardFocus += (_, _) => EndEdit(keep: true);
        _number.PreviewKeyDown += Number_PreviewKeyDown;
        Children.Add(_face);
        Children.Add(_number);
        IsVisibleChanged += (_, _) => { if (!IsVisible) EndEdit(keep: false); };
        Refresh(); // a value that never leaves its default raises no change
    }

    public DialKind Kind { get => (DialKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public bool Animated { get => (bool)GetValue(AnimatedProperty); set => SetValue(AnimatedProperty, value); }
    /// <summary>The setting in words, such as "25% faster".</summary>
    public string Description => (string)GetValue(DescriptionProperty);
    internal bool IsEditing => _number.IsVisible;
    internal DialFace Face => _face;

    /// <summary>Raised when a person moves the dial, not when its value is set from outside.</summary>
    public event EventHandler? Turned;

    private static void Changed(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((TuningDial)d).Refresh();

    private void Refresh()
    {
        SetValue(DescriptionKey, DialScale.Describe(Kind, Value));
        _face.Show(Kind, Value, _turning ? null : DialScale.TurnOf(Kind, Value), MotionPolicy.IsEnabled(Animated) && IsVisible);
        if (UIElementAutomationPeer.FromElement(this) is DialPeer peer) peer.Announce(Value);
    }

    private void Choose(double value)
    {
        value = DialScale.Clamp(Kind, value);
        if (Math.Abs(value - Value) < 1e-9) return;
        SetCurrentValue(ValueProperty, value);
        BindingOperations.GetBindingExpression(this, ValueProperty)?.UpdateSource();
        Turned?.Invoke(this, EventArgs.Empty);
    }

    public void Step(int direction, bool fine = false) => Choose(DialScale.Step(Kind, Value, direction, fine));
    public void Reset() => Choose(DialScale.Normal(Kind));

    private static bool Fine => Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
    private Vector FromCentre(Point point) => point - new Point(ActualWidth / 2, ActualHeight / 2);
    private double Unit => Math.Min(ActualWidth, ActualHeight) / DialFace.DesignSize;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (IsEditing) return;
        e.Handled = true;
        Focus();
        _press = _last = e.GetPosition(this);
        _onNumber = FromCentre(_press).Length < DialFace.Centre * Unit;
        if (e.ClickCount == 2 && !_onNumber)
        {
            Reset();
            return;
        }
        _moved = false;
        _hand = DialScale.TurnOf(Kind, Value);
        if (CaptureMouse()) _face.Hold(true);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!IsMouseCaptured) return;
        var point = e.GetPosition(this);
        if (!_moved && (point - _press).Length < 3) return;
        _moved = _turning = true;
        Drag(_last, point, Fine);
        _last = point;
    }

    /// <summary>Turns the knob the way the hand pulls its rim; from the middle, up and right mean more.</summary>
    internal void Drag(Point from, Point to, bool fine)
    {
        var (a, b) = (FromCentre(from), FromCentre(to));
        double turn;
        if (_onNumber) turn = (to.X - from.X - (to.Y - from.Y)) / (95 * Unit);
        else
        {
            // The further out the hand, the finer it turns, as with a real knob.
            var reach = Math.Max(a.Length * b.Length, 400 * Unit * Unit);
            turn = Math.Asin(Math.Clamp((a.X * b.Y - a.Y * b.X) / reach, -1, 1)) / (Sweep / 2);
        }
        _hand = Math.Clamp(_hand + turn * (fine ? .2 : 1), -1.04, 1.04); // a little give at the stops
        var (value, pointer) = DialScale.Feel(Kind, _hand, fine);
        _face.Point(pointer + (Math.Abs(_hand) > 1 ? _hand - Math.Sign(_hand) : 0));
        Choose(value);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!IsMouseCaptured) return;
        e.Handled = true;
        var click = !_moved;
        ReleaseMouseCapture();
        if (!click) return;
        if (_onNumber) BeginEdit();
        else if (FromCentre(_press) is { } spot && spot.Length > DialFace.Rim * Unit)
        {
            // A click on the ring brings the thumb there.
            var turn = Math.Atan2(spot.X, -spot.Y) / (Sweep / 2);
            if (Math.Abs(turn) <= 1.06) Choose(DialScale.Feel(Kind, turn, Fine).Value);
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _turning = false;
        _face.Hold(false);
        Refresh();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        e.Handled = true;
        if (e.Delta != 0 && !IsEditing && !_turning) Step(Math.Sign(e.Delta), Fine);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || IsEditing || (Keyboard.Modifiers & ~ModifierKeys.Shift) != 0) return;
        var fine = Fine || Kind == DialKind.Speed; // hundredths of the speed, whole semitones
        switch (e.Key)
        {
            case Key.Up or Key.Right: Step(1, fine); break;
            case Key.Down or Key.Left: Step(-1, fine); break;
            case Key.PageUp: Step(Kind == DialKind.Speed ? 2 : 1); break;
            case Key.PageDown: Step(Kind == DialKind.Speed ? -2 : -1); break;
            case Key.Home: Choose(DialScale.Lowest(Kind)); break;
            case Key.End: Choose(DialScale.Highest(Kind)); break;
            case Key.Back or Key.Delete: Reset(); break;
            case Key.Enter: BeginEdit(); break;
            default: return;
        }
        e.Handled = true;
    }

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        base.OnTextInput(e);
        if (e.Handled || IsEditing || e.Text.Length != 1 || !(char.IsDigit(e.Text[0]) || e.Text[0] is '+' or '-' or '.' or ',')) return;
        BeginEdit(e.Text);
        e.Handled = true;
    }

    protected override void OnIsKeyboardFocusedChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnIsKeyboardFocusedChanged(e);
        _face.Ring = IsKeyboardFocused && InputManager.Current.MostRecentInputDevice is KeyboardDevice;
    }

    internal void BeginEdit(string? typed = null)
    {
        _number.FontSize = DialFace.NumberSize * Unit;
        _number.Width = DialFace.Centre * 2 * Unit;
        _number.Margin = new Thickness(0, 0, 0, 10 * Unit); // over the drawn number, which sits above the middle
        _number.Text = typed ?? DialScale.Text(Kind, Value).TrimEnd('×');
        _number.Visibility = Visibility.Visible;
        _face.HideNumber = true;
        AutomationProperties.SetName(_number, AutomationProperties.GetName(this));
        _number.Focus();
        if (typed is null) _number.SelectAll();
        else _number.CaretIndex = typed.Length;
    }

    internal void EndEdit(bool keep)
    {
        if (_number.Visibility != Visibility.Visible) return;
        var text = _number.Text;
        var focused = _number.IsKeyboardFocusWithin;
        _number.Visibility = Visibility.Collapsed;
        _face.HideNumber = false;
        if (focused) Focus();
        if (keep && DialScale.TryRead(Kind, text, out var value)) Choose(value);
    }

    private void Number_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        EndEdit(keep: e.Key == Key.Enter);
        e.Handled = true;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new DialPeer(this);

    private sealed class DialPeer(TuningDial dial) : FrameworkElementAutomationPeer(dial), IRangeValueProvider
    {
        private double _announced = dial.Value;
        public double Value => dial.Value;
        public double Minimum => DialScale.Lowest(dial.Kind);
        public double Maximum => DialScale.Highest(dial.Kind);
        public double SmallChange => dial.Kind == DialKind.Speed ? .01 : 1;
        public double LargeChange => dial.Kind == DialKind.Speed ? .1 : 1;
        public bool IsReadOnly => !dial.IsEnabled;

        public void SetValue(double value)
        {
            if (!dial.IsEnabled) throw new ElementNotEnabledException();
            if (!(value >= Minimum && value <= Maximum)) throw new ArgumentOutOfRangeException(nameof(value));
            dial.Choose(value);
        }

        internal void Announce(double value)
        {
            if (value == _announced) return;
            RaisePropertyChangedEvent(RangeValuePatternIdentifiers.ValueProperty, _announced, value);
            _announced = value;
        }

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        protected override string GetClassNameCore() => nameof(TuningDial);
        protected override string GetItemStatusCore() => dial.Description;
        protected override bool IsControlElementCore() => true;
        protected override bool IsContentElementCore() => true;
        public override object? GetPattern(PatternInterface pattern) =>
            pattern == PatternInterface.RangeValue ? this : base.GetPattern(pattern);
    }
}
