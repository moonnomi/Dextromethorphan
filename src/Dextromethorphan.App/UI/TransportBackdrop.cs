using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Dextromethorphan.App.UI;

/// <summary>
/// All rectangles are in device-independent pixels. No raster or desktop is read back. The
/// rectangles describe an upright lens; Upright undoes, about its center, how it is really sheared.
/// </summary>
internal readonly record struct TransportBackdropPlan(Rect Crop, Rect Destination, Size Lens, Vector SourceOffset, Matrix Upright = default)
{
    internal static TransportBackdropPlan? Create(Rect lensInSource, Size source, Size lens, Rect? permitted = null,
        Vector sourceOffset = default)
    {
        if (!Valid(lensInSource.Width) || !Valid(lensInSource.Height)
            || !Valid(lens.Width) || !Valid(lens.Height) || !Valid(source.Width) || !Valid(source.Height))
            return null;
        var visible = Rect.Intersect(lensInSource, new Rect(new Point(), source));
        if (permitted is { } scope) visible.Intersect(scope);
        if (visible.IsEmpty || visible.Width < 1 || visible.Height < 1) return null;

        var sx = lens.Width / lensInSource.Width;
        var sy = lens.Height / lensInSource.Height;
        return new(visible, new Rect((visible.X - lensInSource.X) * sx, (visible.Y - lensInSource.Y) * sy,
            visible.Width * sx, visible.Height * sy), lens, sourceOffset);
    }

    /// <summary>The same registration with a margin of surrounding shelf, for filters with a footprint.</summary>
    internal TransportBackdropPlan Inflate(double x, double y, Size source)
    {
        // Destination and Crop describe the visible overlap; recover the source-per-lens scale from it.
        double sx = Crop.Width / Destination.Width, sy = Crop.Height / Destination.Height;
        var wanted = new Rect(Crop.X - (Destination.X + x) * sx, Crop.Y - (Destination.Y + y) * sy,
            (Lens.Width + 2 * x) * sx, (Lens.Height + 2 * y) * sy);
        var size = new Size(Lens.Width + 2 * x, Lens.Height + 2 * y);
        // An explicit viewport may already have clipped an edge; do not look past that one.
        double left = Destination.X > 0 ? Crop.X : 0, top = Destination.Y > 0 ? Crop.Y : 0;
        double right = Destination.Right < Lens.Width ? Crop.Right : source.Width;
        double bottom = Destination.Bottom < Lens.Height ? Crop.Bottom : source.Height;
        return Create(wanted, source, size, new Rect(new Point(left, top), new Point(right, bottom)), SourceOffset) ?? this;
    }

    private static bool Valid(double value) => double.IsFinite(value) && value >= 1;
}

internal static class TransportBackdrop
{
    internal static TransportBackdropPlan? TryGetPlan(FrameworkElement lens, FrameworkElement source, FrameworkElement? viewport)
    {
        // Only same-HWND sibling content can ever be a source. The transport, all
        // its controls, the window, desktop and other applications are out of scope.
        if (ReferenceEquals(lens, source) || lens.IsAncestorOf(source) || source.IsAncestorOf(lens)
            || !source.IsVisible || PresentationSource.FromVisual(lens) is not { } host
            || !ReferenceEquals(host, PresentationSource.FromVisual(source)))
            return null;
        try
        {
            var toSource = lens.TransformToVisual(source);
            var bounds = toSource.TransformBounds(new Rect(lens.RenderSize));
            var upright = Matrix.Identity;
            Point corner = toSource.Transform(new Point());
            Vector across = toSource.Transform(new Point(lens.RenderSize.Width, 0)) - corner;
            Vector down = toSource.Transform(new Point(0, lens.RenderSize.Height)) - corner;
            var area = across.X * down.Y - across.Y * down.X;
            if ((Math.Abs(down.X) > .001 || Math.Abs(across.Y) > .001) && area > 1)
            {
                // Bounds of a leaning lens are too wide and would squash the shelf into it.
                double width = across.Length, height = area / width;
                double w = lens.RenderSize.Width, h = lens.RenderSize.Height;
                var center = corner + (across + down) / 2;
                bounds = new Rect(center.X - width / 2, center.Y - height / 2, width, height);
                upright = new Matrix(across.X / w, across.Y / w, down.X / h, down.Y / h, 0, 0);
                upright.Invert();
                upright.ScalePrepend(width / w, height / h);
            }
            Rect? scope = null;
            if (viewport is not null)
            {
                if (!viewport.IsVisible || !ReferenceEquals(source, viewport) && !source.IsAncestorOf(viewport)) return null;
                scope = viewport.TransformToVisual(source).TransformBounds(new Rect(viewport.RenderSize));
            }
            return TransportBackdropPlan.Create(bounds, source.RenderSize, lens.RenderSize, scope,
                VisualTreeHelper.GetOffset(source)) is { } plan ? plan with { Upright = upright } : null;
        }
        catch (InvalidOperationException) { return null; } // The view was unloaded or reparented.
    }
}

/// <summary>
/// The live textures one lens reads. The shelf crop is composed once into a retained surface that
/// feeds both the sharp and the blurred view, so scrolling pays for the library once, not twice.
/// Moving the lens slides a viewbox and leaning it changes one retained transform; nothing is
/// re-recorded until its size or clipping changes.
/// </summary>
internal sealed class GlassBackdrop
{
    // WPF's Gaussian reaches Radius DIPs; its visible softness is about a third of that.
    internal const double BlurRadius = 15;
    // The blur hides everything a full-size surface would add, at a quarter of the pixels.
    private const double BlurScale = .5;

    private readonly double _margin;
    private readonly DrawingVisual _crop = new();
    private readonly MatrixTransform _upright = new();
    private readonly DrawingVisual? _blurred;
    private readonly BitmapCache? _surface;
    private VisualBrush? _live;
    private FrameworkElement? _source;
    private TransportOpticalProfile? _profile;
    private Rect _destination;
    private Size _lens;

    internal GlassBackdrop(bool frosted)
    {
        Sharp = View(_crop);
        if (!frosted) return;
        // A margin beyond the lens, otherwise the Gaussian mixes in transparent black
        // near the contour and the glass grows a dirty inner edge.
        _margin = BlurRadius;
        _crop.CacheMode = _surface = new BitmapCache { SnapsToDevicePixels = false, EnableClearType = false };
        _blurred = new DrawingVisual
        {
            Effect = new BlurEffect { Radius = BlurRadius * BlurScale, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance }
        };
        Soft = View(_blurred);
    }

    internal VisualBrush Sharp { get; }
    internal VisualBrush? Soft { get; }
    /// <summary>How often the vector instructions were re-recorded, as opposed to slid.</summary>
    internal int RecordCount { get; private set; }

    internal void Update(FrameworkElement source, TransportBackdropPlan lens, TransportOpticalProfile profile, double pixelsPerDip)
    {
        var surface = new Rect(0, 0, lens.Lens.Width + 2 * _margin, lens.Lens.Height + 2 * _margin);
        // A leaning lens looks past its upright sides, so read a little more shelf while it does.
        var leaning = !lens.Upright.IsIdentity;
        var reach = leaning ? Math.Ceiling(surface.Height / 2 * GlassInertia.MaxLean) : 0;
        var plan = _margin + reach > 0 ? lens.Inflate(_margin + reach, _margin, source.RenderSize) : lens;
        if (leaning)
        {
            // The shelf stays upright while the glass leans over it.
            var level = lens.Upright;
            double cx = surface.Width / 2, cy = surface.Height / 2;
            level.Translate(cx, cy);
            level.TranslatePrepend(-cx, -cy);
            if (_upright.Matrix != level) _upright.Matrix = level;
        }
        // An absolute VisualBrush viewbox includes the source's in-parent layout offset.
        var viewbox = plan.Crop;
        viewbox.Offset(plan.SourceOffset);
        // A monitor change can alter the density without changing the size in DIPs.
        if (_surface is not null && _surface.RenderAtScale != pixelsPerDip) _surface.RenderAtScale = pixelsPerDip;
        if (_live is not null && ReferenceEquals(source, _source) && ReferenceEquals(profile, _profile)
            && Near(plan.Destination, _destination) && plan.Lens == _lens)
        {
            _live.Viewbox = viewbox;
            return;
        }
        if (_live is null || !ReferenceEquals(source, _source))
            _live = new VisualBrush(source) { AutoLayoutContent = false, ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill };
        _live.Viewbox = viewbox;
        _source = source;
        _profile = profile;
        _destination = plan.Destination;
        _lens = plan.Lens;
        RecordCount++;

        // Explicit source and destination crops prevent the tile brush from sizing
        // the source to the lens (or the GPU effect to the entire shelf).
        using (var dc = _crop.RenderOpen())
        {
            dc.DrawRectangle(Solid(profile.Matte), null, surface);
            var shelf = plan.Destination;
            if (leaning)
            {
                shelf.Offset(-reach, 0);
                dc.PushClip(new RectangleGeometry(surface)); // keeps the retained surface its usual size
                dc.PushTransform(_upright);
            }
            dc.DrawRectangle(Solid(profile.Viewport), null, shelf);
            dc.DrawRectangle(_live, null, shelf);
        }
        Sharp.Viewbox = new Rect(new Point(_margin, _margin), lens.Lens);
        if (_blurred is null || Soft is null) return;
        var small = new Size(surface.Width * BlurScale, surface.Height * BlurScale);
        var whole = View(_crop);
        whole.Viewbox = surface;
        using (var dc = _blurred.RenderOpen()) dc.DrawRectangle(whole, null, new Rect(small));
        Soft.Viewbox = new Rect(_margin * BlurScale, _margin * BlurScale, lens.Lens.Width * BlurScale, lens.Lens.Height * BlurScale);
    }

    private static bool Near(Rect a, Rect b) => Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y)
        + Math.Abs(a.Right - b.Right) + Math.Abs(a.Bottom - b.Bottom) < .001;
    private static VisualBrush View(Visual visual) => new(visual)
    {
        AutoLayoutContent = false, ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill, TileMode = TileMode.None
    };
    private static SolidColorBrush Solid(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
