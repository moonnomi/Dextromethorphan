using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace Dextromethorphan.App.UI;

/// <summary>
/// The one sheet of glass behind everything that opens from the player. It pours out of a button,
/// takes the shape of the page it shows and flows to the next page's place when another is chosen.
/// It asks for frames only while an edge is moving.
/// </summary>
[ContentProperty(nameof(Pages))]
public sealed class GlassPopup : Grid
{
    private const double Radius = 22, Smallest = 36;
    private readonly Border _shadow = new()
    {
        Background = new SolidColorBrush(Color.FromArgb(0xA5, 0x10, 0x12, 0x14)), IsHitTestVisible = false,
        Effect = new DropShadowEffect { ShadowDepth = 5, Direction = 270, BlurRadius = 26, Opacity = .4, Color = Colors.Black }
    };
    private readonly Border _matte = new() { BorderThickness = new Thickness(1), IsHitTestVisible = false };
    private readonly Border _ground = new() { Opacity = 0, IsHitTestVisible = false };
    private readonly Stage _stage;
    private readonly RectangleGeometry _clip = new();
    private Edge _left, _top, _right, _bottom;
    private FrameworkElement? _page;
    private Rect _anchor;
    private bool _awake, _closing;
    private TimeSpan _time;

    public GlassPopup()
    {
        Visibility = Visibility.Collapsed;
        Focusable = true; // somewhere for the keyboard to stand before a page's first control
        FocusVisualStyle = null;
        _stage = new Stage(this) { Background = Brushes.Transparent, Clip = _clip };
        _matte.SetResourceReference(Border.BackgroundProperty, "SurfaceRaisedBrush");
        _matte.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        _ground.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        Optics.SetResourceReference(StyleProperty, "UserGlassOptics");
        Optics.SetResourceReference(TransportOptics.ProfileProperty, "TransportOpticalProfile");
        // Where glass cannot run, the same sheet is matte.
        var glass = new DataTrigger { Binding = new Binding(nameof(TransportOptics.IsActive)) { Source = Optics }, Value = true };
        glass.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        _matte.Style = new Style(typeof(Border)) { Triggers = { glass } };
        foreach (var layer in new UIElement[] { _shadow, _matte, Optics, _ground, _stage }) Children.Add(layer);
        Unloaded += (_, _) => Finish();
    }

    /// <summary>The contents it can show, one at a time.</summary>
    public UIElementCollection Pages => _stage.Children;
    internal TransportOptics Optics { get; } = new();
    internal FrameworkElement? Page => _closing ? null : _page;
    internal bool IsMoving => _awake;
    internal Rect Shape => new(_left.At, _top.At, Math.Max(Smallest, _right.At - _left.At), Math.Max(Smallest, _bottom.At - _top.At));
    internal Rect Target => new(_left.To, _top.To, _right.To - _left.To, _bottom.To - _top.To);
    /// <summary>The page on show wants a different size.</summary>
    internal event EventHandler? PageResized;

    /// <summary>The room a page needs, whether or not it is on show.</summary>
    internal Size SizeOf(FrameworkElement page)
    {
        if (page.Visibility != Visibility.Visible)
        {
            page.BeginAnimation(OpacityProperty, null);
            page.Opacity = 0;
            page.Visibility = Visibility.Visible;
        }
        page.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return page.DesiredSize;
    }

    /// <summary>Show a page. An open sheet keeps its momentum and flows to the new place.</summary>
    /// <param name="ground">How much the glass is calmed for small text, 0 to 1.</param>
    internal void Show(FrameworkElement page, Rect anchor, Rect target, double ground, bool animate)
    {
        var opening = Visibility != Visibility.Visible;
        var returning = _closing;
        _closing = false;
        _anchor = Around(anchor);
        if (opening) Place(_anchor);
        Visibility = Visibility.Visible;
        if (!ReferenceEquals(page, _page))
        {
            if (_page is { } old) Leave(old, animate);
            _page = page;
            Enter(page, animate);
        }
        else if (returning) Enter(page, animate);
        Fade(_ground, ground, 200, 0, animate);
        Fade(this, 1, opening ? 90 : 60, 0, animate);
        Aim(target, animate);
    }

    /// <summary>Follow a page that has grown, or a button that has moved.</summary>
    internal void Aim(Rect target, bool animate)
    {
        // Whichever edge leads is quicker than the one it drags along, so the sheet stretches as it travels.
        _left.Aim(target.Left, leads: target.Left < _left.At);
        _top.Aim(target.Top, leads: target.Top < _top.At);
        _right.Aim(target.Right, leads: target.Right > _right.At);
        _bottom.Aim(target.Bottom, leads: target.Bottom > _bottom.At);
        if (animate) Wake();
        else Arrive();
    }

    internal void Close(Rect anchor, bool animate)
    {
        if (Visibility != Visibility.Visible || _closing && animate) return;
        _closing = true;
        IsHitTestVisible = false;
        if (!animate) { Finish(); return; }
        if (_page is { } page) Fade(page, 0, 80, 0, true);
        Aim(Around(anchor), true);
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(120)) { BeginTime = TimeSpan.FromMilliseconds(70) };
        fade.Completed += (_, _) => { if (_closing) Finish(); };
        BeginAnimation(OpacityProperty, fade);
    }

    private void Finish()
    {
        Sleep();
        _closing = false;
        _page = null;
        foreach (UIElement page in Pages)
        {
            page.BeginAnimation(OpacityProperty, null);
            page.Opacity = 0;
            page.Visibility = Visibility.Collapsed;
        }
        BeginAnimation(OpacityProperty, null);
        Opacity = 0;
        Visibility = Visibility.Collapsed; // releases the glass surfaces
    }

    // A round drop centred on the button.
    private static Rect Around(Rect button) =>
        new(button.X + (button.Width - Smallest) / 2, button.Y + (button.Height - Smallest) / 2, Smallest, Smallest);

    private static void Enter(FrameworkElement page, bool animate)
    {
        page.Visibility = Visibility.Visible;
        page.IsHitTestVisible = true;
        Fade(page, 1, 170, 60, animate);
        if (!animate) { page.RenderTransform = Transform.Identity; return; }
        var scale = new ScaleTransform(1, 1);
        page.RenderTransform = scale;
        page.RenderTransformOrigin = new Point(.5, 1);
        PressSpring.Pop(scale, 1, .93, 480);
    }

    private void Leave(FrameworkElement page, bool animate)
    {
        page.IsHitTestVisible = false;
        if (!animate) { page.BeginAnimation(OpacityProperty, null); page.Opacity = 0; page.Visibility = Visibility.Collapsed; return; }
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(90));
        fade.Completed += (_, _) => { if (!ReferenceEquals(page, _page)) page.Visibility = Visibility.Collapsed; };
        page.BeginAnimation(OpacityProperty, fade);
    }

    private static void Fade(UIElement element, double to, int milliseconds, int wait, bool animate)
    {
        if (animate)
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(milliseconds)) { BeginTime = TimeSpan.FromMilliseconds(wait) });
        else
        {
            element.BeginAnimation(OpacityProperty, null);
            element.Opacity = to;
        }
    }

    private void Place(Rect shape)
    {
        _left.Rest(shape.Left);
        _top.Rest(shape.Top);
        _right.Rest(shape.Right);
        _bottom.Rest(shape.Bottom);
        Apply();
    }

    private void Arrive()
    {
        Sleep();
        Place(Target);
        IsHitTestVisible = !_closing;
    }

    /// <summary>Returns false once every edge is home.</summary>
    internal bool Step(double seconds)
    {
        var moving = _left.Step(seconds, _closing) | _top.Step(seconds, _closing)
            | _right.Step(seconds, _closing) | _bottom.Step(seconds, _closing);
        Apply();
        return moving;
    }

    private void Apply()
    {
        var shape = Shape;
        Canvas.SetLeft(this, shape.X);
        Canvas.SetTop(this, shape.Y);
        (Width, Height) = (shape.Width, shape.Height);
        var radius = Math.Min(Radius, Math.Min(shape.Width, shape.Height) / 2);
        _shadow.CornerRadius = _matte.CornerRadius = _ground.CornerRadius = new CornerRadius(radius);
        Optics.CornerRadius = radius;
        _clip.Rect = new Rect(shape.Size);
        _clip.RadiusX = _clip.RadiusY = radius;
        // Still pouring over its button: the button must keep the pointer.
        IsHitTestVisible = !_closing && !shape.IntersectsWith(Rect.Inflate(_anchor, -8, -8));
    }

    private void Wake()
    {
        if (_awake) return;
        _awake = true;
        _time = TimeSpan.Zero;
        CompositionTarget.Rendering += Frame;
    }

    private void Sleep()
    {
        if (!_awake) return;
        _awake = false;
        CompositionTarget.Rendering -= Frame;
    }

    private void Frame(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (now == _time) return;
        var seconds = _time == TimeSpan.Zero ? 1 / 120d : Math.Min(.04, (now - _time).TotalSeconds);
        _time = now;
        if (!Step(seconds)) Arrive();
    }

    private struct Edge
    {
        private Spring _spring;
        private double _frequency;
        internal double To { get; private set; }
        internal readonly double At => _spring.Value;
        internal void Rest(double at) => (_spring, To) = (new Spring { Value = at }, at);
        internal void Aim(double to, bool leads) => (To, _frequency) = (to, leads ? 27 : 20);
        internal bool Step(double seconds, bool closing)
        {
            _spring.Step(To, seconds, closing ? 34 : _frequency, closing ? .96 : .74);
            return !_spring.IsAtRest(To, .1);
        }
    }

    // Pages keep their natural size however the glass around them is stretched, and stand on its lower edge.
    private sealed class Stage(GlassPopup owner) : Panel
    {
        private FrameworkElement? _measured;
        private Size _size;

        protected override Size MeasureOverride(Size availableSize)
        {
            foreach (UIElement page in InternalChildren) page.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (owner.Page is { } current)
            {
                if (ReferenceEquals(current, _measured) && current.DesiredSize != _size) owner.PageResized?.Invoke(owner, EventArgs.Empty);
                (_measured, _size) = (current, current.DesiredSize);
            }
            return default;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            foreach (UIElement page in InternalChildren)
                page.Arrange(new Rect(new Point((finalSize.Width - page.DesiredSize.Width) / 2, finalSize.Height - page.DesiredSize.Height), page.DesiredSize));
            return finalSize;
        }
    }
}
