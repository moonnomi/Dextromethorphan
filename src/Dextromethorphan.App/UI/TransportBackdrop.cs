using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Dextromethorphan.App.UI;

/// <summary>Projects only an overlapping sibling's in-app pixels into a small frozen texture.</summary>
internal readonly record struct TransportBackdropPlan(Rect Crop, Rect Destination, int Width, int Height, double Overlap)
{
    internal const int MaximumWidth = 768;
    internal const int MaximumHeight = 88;

    internal static TransportBackdropPlan? Create(Rect lensInSource, Size source, Size lens, Rect? permitted = null)
    {
        if (lensInSource.IsEmpty || !double.IsFinite(lensInSource.Width) || !double.IsFinite(lensInSource.Height)
            || lensInSource.Width < 1 || lensInSource.Height < 1 || lens.Width < 1 || lens.Height < 1)
            return null;
        var visible = Rect.Intersect(lensInSource, new Rect(new Point(0, 0), source));
        if (permitted is { } scope) visible.Intersect(scope);
        if (visible.IsEmpty || visible.Width < 12 || visible.Height < 4) return null;

        var scale = Math.Min(.56, Math.Min(MaximumWidth / lens.Width, MaximumHeight / lens.Height));
        var w = Math.Min(MaximumWidth, Math.Max(1, (int)Math.Ceiling(lens.Width * scale)));
        var h = Math.Min(MaximumHeight, Math.Max(1, (int)Math.Ceiling(lens.Height * scale)));
        var sx = w / lensInSource.Width;
        var sy = h / lensInSource.Height;

        return new(visible, new Rect(
                (visible.X - lensInSource.X) * sx, (visible.Y - lensInSource.Y) * sy,
                visible.Width * sx, visible.Height * sy),
            w, h, (visible.Bottom - lensInSource.Top) * lens.Height / lensInSource.Height);
    }
}

internal readonly record struct TransportBackdropFrame(BitmapSource Image, TransportBackdropPlan Plan, double Milliseconds);

internal static class TransportBackdrop
{
    internal static Rect? GetLensBounds(FrameworkElement lens, FrameworkElement source)
    {
        // The opted-in sibling is the only permitted capture surface, never the
        // containing Window, shell, dock itself or a subtree behind another HWND.
        if (ReferenceEquals(lens, source) || lens.IsAncestorOf(source) || source.IsAncestorOf(lens)
            || PresentationSource.FromVisual(lens) is not { } host
            || !ReferenceEquals(host, PresentationSource.FromVisual(source)))
            return null;
        try
        {
            return lens.TransformToVisual(source).TransformBounds(new Rect(lens.RenderSize));
        }
        catch (InvalidOperationException) { return null; }
    }

    internal static TransportBackdropFrame? Capture(FrameworkElement lens, FrameworkElement source,
        FrameworkElement? viewport, Color matte, Color viewportBase)
    {
        if (GetLensBounds(lens, source) is not { } bounds) return null;
        Rect? permitted = null;
        if (viewport is not null)
        {
            if (!source.IsAncestorOf(viewport)) return null;
            Rect pane;
            try { pane = viewport.TransformToVisual(source).TransformBounds(new Rect(viewport.RenderSize)); }
            catch (InvalidOperationException) { return null; }
            // Only the actual library pane belongs in the lens lip; never refract
            // the person's Add Folder or queue-footer buttons into unreadability.
            permitted = new Rect(pane.X, 0, pane.Width, source.RenderSize.Height);
        }
        if (TransportBackdropPlan.Create(bounds, source.RenderSize, lens.RenderSize, permitted) is not { } plan)
            return null;
        var elapsed = Stopwatch.StartNew();
        var drawing = new DrawingVisual();
        // A VisualBrush's absolute viewbox is in the layout space of its
        // source parent, not the source-local space used for hit testing.
        var brushCrop = plan.Crop;
        brushCrop.Offset(VisualTreeHelper.GetOffset(source));
        var sample = new VisualBrush(source)
        {
            AutoLayoutContent = false,
            ViewboxUnits = BrushMappingMode.Absolute,
            Viewbox = brushCrop,
            Stretch = Stretch.Fill,
            TileMode = TileMode.None
        };
        var bitmap = new RenderTargetBitmap(plan.Width, plan.Height, 96, 96, PixelFormats.Pbgra32);
        using (var c = drawing.RenderOpen())
        {
            c.DrawRectangle(new SolidColorBrush(matte), null, new Rect(0, 0, plan.Width, plan.Height));
            c.DrawRectangle(new SolidColorBrush(viewportBase), null, plan.Destination);
            c.DrawRectangle(sample, null, plan.Destination);
        }
        try
        {
            bitmap.Render(drawing);
            bitmap.Freeze();
            return new TransportBackdropFrame(bitmap, plan, elapsed.Elapsed.TotalMilliseconds);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            // Some rendering hosts cannot supply a sibling visual. The old solid
            // native dock remains in place instead of trying to capture elsewhere.
            return null;
        }
    }
}
