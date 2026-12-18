using System.Windows;
using System.Windows.Media;

namespace Dextromethorphan.App.UI;

/// <summary>A stationary runout engraving, in the rail itself. It is visible beside the
/// lens, not painted in lens UV coordinates. The optional cover reuses an already
/// decoded image. No screenshots, files, text replicas or frame callbacks.</summary>
public sealed class RailInlay : FrameworkElement
{
    public static readonly DependencyProperty SurfaceProperty = Paint(nameof(Surface));
    public static readonly DependencyProperty GrooveInkProperty = Paint(nameof(GrooveInk));
    public static readonly DependencyProperty AccentInkProperty = Paint(nameof(AccentInk));
    public static readonly DependencyProperty OpticalProfileProperty = DependencyProperty.Register(
        nameof(OpticalProfile), typeof(TransportOpticalProfile), typeof(RailInlay), Render(null));
    public static readonly DependencyProperty ArtworkProperty = DependencyProperty.Register(
        nameof(Artwork), typeof(ImageSource), typeof(RailInlay), Render(null));
    public static readonly DependencyProperty ShowArtworkProperty = DependencyProperty.Register(
        nameof(ShowArtwork), typeof(bool), typeof(RailInlay), Render(false));

    private static FrameworkPropertyMetadata Render(object? value) => new(value, FrameworkPropertyMetadataOptions.AffectsRender);
    private static DependencyProperty Paint(string name) => DependencyProperty.Register(
        name, typeof(Brush), typeof(RailInlay), Render(null));

    public Brush? Surface { get => (Brush?)GetValue(SurfaceProperty); set => SetValue(SurfaceProperty, value); }
    public Brush? GrooveInk { get => (Brush?)GetValue(GrooveInkProperty); set => SetValue(GrooveInkProperty, value); }
    public Brush? AccentInk { get => (Brush?)GetValue(AccentInkProperty); set => SetValue(AccentInkProperty, value); }
    public TransportOpticalProfile? OpticalProfile { get => (TransportOpticalProfile?)GetValue(OpticalProfileProperty); set => SetValue(OpticalProfileProperty, value); }
    public ImageSource? Artwork { get => (ImageSource?)GetValue(ArtworkProperty); set => SetValue(ArtworkProperty, value); }
    public bool ShowArtwork { get => (bool)GetValue(ShowArtworkProperty); set => SetValue(ShowArtworkProperty, value); }

    public RailInlay()
    {
        IsHitTestVisible = false;
        Focusable = false;
        ClipToBounds = true;
        IsEnabledChanged += (_, _) => InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth; var h = ActualHeight;
        if (w < 1 || h < 1) return;
        var bounds = new Rect(0, 0, w, h);
        dc.DrawRectangle(Surface, null, bounds);
        if (!IsEnabled || OpticalProfile is null || GrooveInk is null) return;

        // Only the trailing margin carries the engraving. The caption column
        // stays quiet; an icon-only rail gets a narrow sliver, not a busy tile.
        var band = w < 75 ? Math.Min(13, w * .25) : Math.Min(53, w * .34);
        var aperture = new Rect(w - band, 0, band, h);
        var mask = new LinearGradientBrush(Colors.Transparent, Colors.White, new Point(0, .5), new Point(1, .5));
        // Scope the mask to the visible band, not the offstage bounds of the disc.
        dc.PushOpacityMask(mask);
        dc.PushClip(new RectangleGeometry(aperture));
        if (ShowArtwork && Artwork is { } art)
        {
            dc.PushOpacity(.20);
            dc.DrawRectangle(new ImageBrush(art) { Stretch = Stretch.UniformToFill }, null, aperture);
            dc.Pop();
        }

        // These are concentric *physical* grooves. The phase and curvature
        // remain registered as the lens crosses them, even in an empty library.
        var spindle = new Point(w + 23, .56 * h);
        var extent = Math.Sqrt(Math.Pow(band + 23, 2) + Math.Pow(.57 * h, 2)) + 8;
        var regular = new Pen(GrooveInk, 1.05);
        var lead = new Pen(AccentInk ?? GrooveInk, 1.55);
        dc.PushOpacity(.23);
        for (int i = 0; 15 + i * 6.1 < extent; i++)
        {
            double radius = 15 + i * 6.1;
            dc.DrawEllipse(null, (i % 5) == 0 ? lead : regular, spindle, radius, radius);
        }
        dc.Pop();
        dc.Pop();
        dc.Pop();
    }
}
