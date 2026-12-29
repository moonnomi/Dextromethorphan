using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;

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
/// The live picture one lens reads. A frosted lens and the screen share one texture of the shelf
/// (its BitmapCache), so a scrolled frame draws the library once and the glass only reads it.
/// A VisualBrush there would build a temporary surface per use and per frame, and a BlurEffect
/// inside another effect's input two more; that took longer than a whole 144 Hz frame.
/// Moving the lens slides one retained transform and leaning it changes another; nothing is
/// re-recorded until its size or clipping changes.
/// </summary>
internal sealed class GlassBackdrop
{
    internal const double BlurRadius = 15;
    // A blur without an effect: the crop halves three times, which is what plain bilinear reads can
    // average without skipping a pixel (and shimmering as it scrolls), then grows once more, which rounds the squares off. Each step is one
    // rectangle in a texture far smaller than the lens, drawn in that texture's own pixels: a
    // fraction of a pixel left over at every step would add up to a visibly squeezed shelf.
    private static readonly double[] Steps = [.5, .25, .125, .17];

    private readonly double _margin;
    private readonly MatrixTransform _upright = new();
    private readonly MatrixTransform _slide = new();
    private readonly DrawingVisual[] _steps = [];
    private Brush? _live;
    private FrameworkElement? _source;
    private TransportOpticalProfile? _profile;
    private Rect _destination;
    private Size _lens, _shelf;
    private double _pixelsPerDip;

    internal GlassBackdrop(bool frosted)
    {
        if (!frosted) return;
        // A margin beyond the lens, otherwise its contour would blur into nothing.
        _margin = BlurRadius;
        _steps = [.. Steps.Select(_ => new DrawingVisual())];
        Soft = Read(_steps[^1]);
    }

    /// <summary>What the lens covers, in focus. The optics host it as their only content.</summary>
    internal DrawingVisual Sharp { get; } = new();
    internal BitmapCacheBrush? Soft { get; }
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
        if (!ReferenceEquals(source, _source))
        {
            Detach();
            _source = source;
            if (Soft is not null) Surfaces.GetOrCreateValue(source).Users++;
        }
        if (Soft is not null) ShareSurface(source, pixelsPerDip);
        var shelf = plan.Destination;
        if (leaning) shelf.Offset(-reach, 0);
        var known = _live is not null;
        if (!known)
            _live = Soft is not null
                ? new BitmapCacheBrush(source) { AutoLayoutContent = false }
                : new VisualBrush(source) { AutoLayoutContent = false, ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill };
        if (_live is VisualBrush crop)
        {
            // An absolute VisualBrush viewbox includes the source's in-parent layout offset.
            var viewbox = plan.Crop;
            viewbox.Offset(plan.SourceOffset);
            crop.Viewbox = viewbox;
        }
        else
        {
            // The whole shelf is laid under the lens and clipped to it; only the visible part is read.
            double sx = shelf.Width / plan.Crop.Width, sy = shelf.Height / plan.Crop.Height;
            var slide = new Matrix(sx, 0, 0, sy, shelf.X - plan.Crop.X * sx, shelf.Y - plan.Crop.Y * sy);
            if (_slide.Matrix != slide) _slide.Matrix = slide;
        }
        if (known && ReferenceEquals(profile, _profile) && Near(plan.Destination, _destination)
            && plan.Lens == _lens && source.RenderSize == _shelf && pixelsPerDip == _pixelsPerDip)
            return;
        _profile = profile;
        _destination = plan.Destination;
        _lens = plan.Lens;
        _shelf = source.RenderSize;
        _pixelsPerDip = pixelsPerDip;
        RecordCount++;

        // A cached picture is as large as its contents, so every clip is part of the drawing itself.
        var whole = new Rect(lens.Lens);
        using (var dc = Sharp.RenderOpen())
        {
            dc.PushClip(Frame(whole));
            if (_margin > 0) dc.PushTransform(new TranslateTransform(-_margin, -_margin));
            Paint(dc, surface, shelf, leaning, profile);
        }
        for (var i = 0; i < _steps.Length; i++)
        {
            // The last one drops the margin, so texture and shader share one set of coordinates.
            var shown = i == _steps.Length - 1 ? new Rect(_margin, _margin, whole.Width, whole.Height) : surface;
            var pixels = new Rect(0, 0, Math.Ceiling(shown.Width * pixelsPerDip * Steps[i]), Math.Ceiling(shown.Height * pixelsPerDip * Steps[i]));
            using var dc = _steps[i].RenderOpen();
            dc.PushClip(Frame(pixels));
            dc.PushTransform(new ScaleTransform(pixels.Width / shown.Width, pixels.Height / shown.Height));
            dc.PushTransform(new TranslateTransform(-shown.X, -shown.Y));
            if (i == 0) Paint(dc, surface, shelf, leaning, profile);
            else dc.DrawRectangle(Read(_steps[i - 1]), null, surface);
        }
    }

    private static BitmapCacheBrush Read(Visual picture) =>
        new(picture) { BitmapCache = new BitmapCache(1), AutoLayoutContent = false };

    private void Paint(DrawingContext dc, Rect surface, Rect shelf, bool leaning, TransportOpticalProfile profile)
    {
        dc.DrawRectangle(Solid(profile.Matte), null, surface);
        if (leaning)
        {
            dc.PushClip(Frame(surface));
            dc.PushTransform(_upright);
        }
        dc.DrawRectangle(Solid(profile.Viewport), null, shelf);
        if (_live is VisualBrush)
        {
            dc.DrawRectangle(_live, null, shelf);
            return;
        }
        dc.PushClip(Frame(shelf));
        dc.PushTransform(_slide);
        dc.DrawRectangle(_live, null, new Rect(_shelf));
    }

    // The dock and popup can both depend on one shelf. Only the last lens
    // removes its temporary cache. The shelf's own binding or style stays intact.
    private sealed class Surface
    {
        internal int Users;
        internal BitmapCache? Installed;
    }

    private static readonly ConditionalWeakTable<FrameworkElement, Surface> Surfaces = new();

    internal void Detach()
    {
        if (_source is not { } source) return;
        _source = null;
        if (_live is BitmapCacheBrush bitmap) bitmap.Target = null;
        if (_live is VisualBrush visual) visual.Visual = null;
        _live = null;
        if (Soft is null || !Surfaces.TryGetValue(source, out var surface) || --surface.Users != 0) return;
        Surfaces.Remove(source);
        if (surface.Installed is not null && ReferenceEquals(source.CacheMode, surface.Installed))
            source.InvalidateProperty(UIElement.CacheModeProperty);
    }

    // Opaque and on whole pixels, so the shelf's own text keeps its ClearType.
    private static void ShareSurface(FrameworkElement source, double pixelsPerDip)
    {
        if (source.CacheMode is BitmapCache cache && cache.RenderAtScale == pixelsPerDip) return;
        var installed = new BitmapCache(pixelsPerDip) { EnableClearType = true, SnapsToDevicePixels = true };
        Surfaces.GetOrCreateValue(source).Installed = installed;
        source.SetCurrentValue(UIElement.CacheModeProperty, installed);
    }

    private static bool Near(Rect a, Rect b) => Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y)
        + Math.Abs(a.Right - b.Right) + Math.Abs(a.Bottom - b.Bottom) < .001;
    private static RectangleGeometry Frame(Rect area)
    {
        var frame = new RectangleGeometry(area);
        frame.Freeze();
        return frame;
    }
    private static SolidColorBrush Solid(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
