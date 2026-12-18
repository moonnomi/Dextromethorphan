using System.Windows;
using System.Windows.Media;

namespace Dextromethorphan.App.UI;

/// <summary>All rectangles are in device-independent pixels. No raster or desktop is read back.</summary>
internal readonly record struct TransportBackdropPlan(Rect Crop, Rect Destination, Size Lens, Vector SourceOffset)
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
            var bounds = lens.TransformToVisual(source).TransformBounds(new Rect(lens.RenderSize));
            Rect? scope = null;
            if (viewport is not null)
            {
                if (!viewport.IsVisible || !ReferenceEquals(source, viewport) && !source.IsAncestorOf(viewport)) return null;
                scope = viewport.TransformToVisual(source).TransformBounds(new Rect(viewport.RenderSize));
            }
            return TransportBackdropPlan.Create(bounds, source.RenderSize, lens.RenderSize, scope,
                VisualTreeHelper.GetOffset(source));
        }
        catch (InvalidOperationException) { return null; } // The view was unloaded or reparented.
    }

    internal static DrawingBrush CreateBrush(FrameworkElement source, TransportBackdropPlan plan, TransportOpticalProfile profile)
    {
        // Explicit source and destination crops prevent the tile brush from sizing
        // the source to the transport (or the GPU effect to the entire shelf).
        // An absolute VisualBrush viewbox includes the source's in-parent layout offset.
        var crop = plan.Crop;
        crop.Offset(plan.SourceOffset);
        var live = new VisualBrush(source)
        {
            AutoLayoutContent = false, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = crop,
            Stretch = Stretch.Fill, TileMode = TileMode.None
        };
        // Retain only vector instructions plus a reference to the live sibling.
        // WPF propagates scrolling, image arrival and navigation through that visual.
        var bounds = new Rect(plan.Lens);
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.DrawRectangle(new SolidColorBrush(profile.Matte), null, bounds);
            dc.DrawRectangle(new SolidColorBrush(profile.Viewport), null, plan.Destination);
            dc.DrawRectangle(live, null, plan.Destination);
        }
        return new DrawingBrush(drawing)
        {
            ViewboxUnits = BrushMappingMode.Absolute, Viewbox = bounds,
            Stretch = Stretch.Fill, TileMode = TileMode.None
        };
    }
}
