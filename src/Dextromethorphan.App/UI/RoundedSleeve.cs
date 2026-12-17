using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Dextromethorphan.App.UI;

/// <summary>A sleeve with uniform rounded corners. Border normally rounds its own paint,
/// not a full-bleed child image; one frozen geometry clips the placeholder and decoded art together.</summary>
public sealed class RoundedSleeve : Border
{
    // A virtualized gallery typically needs only one geometry per tile size/DPI.
    // Bound the cache even during repeated manual resize; clip has no frame callbacks.
    private static readonly Dictionary<(Size, double), RectangleGeometry> SharedClips = new();
    private static readonly object Gate = new();

    protected override Size ArrangeOverride(Size finalSize)
    {
        var arranged = base.ArrangeOverride(finalSize);
        RefreshClip(arranged);
        return arranged;
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == CornerRadiusProperty) RefreshClip(RenderSize);
    }

    private void RefreshClip(Size size)
    {
        var r = Math.Min(CornerRadius.TopLeft, .5 * Math.Min(size.Width, size.Height));
        if (r <= 0)
        {
            if (Clip is not null) ClearValue(ClipProperty);
            return;
        }
        RectangleGeometry? clip;
        lock (Gate)
        {
            if (!SharedClips.TryGetValue((size, r), out clip))
            {
                clip = new RectangleGeometry(new Rect(size), r, r);
                clip.Freeze();
                if (SharedClips.Count >= 32) SharedClips.Clear();
                SharedClips.Add((size, r), clip);
            }
        }
        if (!ReferenceEquals(Clip, clip)) SetCurrentValue(ClipProperty, clip);
    }
}
