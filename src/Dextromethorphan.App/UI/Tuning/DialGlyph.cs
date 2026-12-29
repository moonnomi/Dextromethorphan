using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Dextromethorphan.App.UI.Tuning;

/// <summary>The speed dial as a button's icon; its pointer turns to the current speed.</summary>
public sealed class DialGlyph : FrameworkElement
{
    public static readonly DependencyProperty SpeedProperty = DependencyProperty.Register(
        nameof(Speed), typeof(double), typeof(DialGlyph), new PropertyMetadata(1d, (d, _) => ((DialGlyph)d).Turn()));
    public static readonly DependencyProperty AnimatedProperty = DependencyProperty.Register(
        nameof(Animated), typeof(bool), typeof(DialGlyph), new PropertyMetadata(true));
    private static readonly DependencyProperty PointerProperty = DependencyProperty.Register(
        nameof(Pointer), typeof(double), typeof(DialGlyph), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty InkProperty = TextElement.ForegroundProperty.AddOwner(typeof(DialGlyph),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    public DialGlyph()
    {
        Width = Height = 18;
        IsHitTestVisible = false;
    }

    public double Speed { get => (double)GetValue(SpeedProperty); set => SetValue(SpeedProperty, value); }
    public bool Animated { get => (bool)GetValue(AnimatedProperty); set => SetValue(AnimatedProperty, value); }
    internal double Pointer => (double)GetValue(PointerProperty);

    private void Turn()
    {
        var turn = DialScale.TurnOf(DialKind.Speed, Speed);
        if (Animated && IsVisible)
            BeginAnimation(PointerProperty, new DoubleAnimation(turn, TimeSpan.FromMilliseconds(460)) { EasingFunction = new SpringEase() });
        else
        {
            BeginAnimation(PointerProperty, null);
            SetValue(PointerProperty, turn);
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        const double centre = 9, ring = 7.2;
        var ink = (Brush)GetValue(InkProperty);
        Point At(double turn, double radius)
        {
            var (sin, cos) = Math.SinCos(turn * 135 * Math.PI / 180);
            return new Point(centre + sin * radius, centre + .8 - cos * radius);
        }
        Pen Line(double width) => new(ink, width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        var arc = new StreamGeometry();
        using (var pen = arc.Open())
        {
            pen.BeginFigure(At(-1, ring), false, false);
            pen.ArcTo(At(1, ring), new Size(ring, ring), 0, true, SweepDirection.Clockwise, true, false);
        }
        dc.DrawGeometry(null, Line(1.3), arc);
        dc.DrawLine(Line(2), At(Pointer, .4), At(Pointer, 4));
    }
}
