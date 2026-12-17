using System;

namespace Dextromethorphan.App.UI;

internal readonly record struct NowPlayingLayoutMetrics(
    bool ShowHeroArtwork,
    bool ShowCompactStrip,
    bool ShowInspector,
    bool IsCompactStripActive,
    double ArtworkSize,
    double OuterMarginHorizontal,
    double OuterMarginVertical,
    double PaneGap)
{
    internal const double TwoPaneMinimumWidth = 760d;
    internal const double TwoPaneMinimumHeight = 360d;

    public static NowPlayingLayoutMetrics Compute(
        double availableWidth,
        double availableHeight,
        bool showArtwork,
        bool showInspector)
    {
        var width = Math.Max(0, availableWidth);
        var height = Math.Max(0, availableHeight);

        var outerH = width < 680 ? 16d : width < 980 ? 24d : 34d;
        var outerV = height < 520 ? 14d : 24d;
        var gap = showArtwork && showInspector ? (width < 980 ? 18d : 26d) : 0d;

        var innerWidth = Math.Max(0, width - (outerH * 2));
        var innerHeight = Math.Max(0, height - (outerV * 2));

        if (!showArtwork && !showInspector)
        {
            return new NowPlayingLayoutMetrics(false, false, false, false, 0, outerH, outerV, 0);
        }

        if (!showArtwork)
        {
            return new NowPlayingLayoutMetrics(false, false, true, false, 0, outerH, outerV, 0);
        }

        if (!showInspector)
        {
            var artMaxWidth = Math.Max(120, innerWidth - 24);
            var artMaxHeight = Math.Max(120, innerHeight - 118);
            var soloSize = Math.Clamp(Math.Min(artMaxWidth, artMaxHeight), 120, 520);
            return new NowPlayingLayoutMetrics(true, false, false, false, soloSize, outerH, outerV, 0);
        }

        var useCompactStrip = width > 0 && (width < TwoPaneMinimumWidth || height < TwoPaneMinimumHeight);
        if (useCompactStrip)
        {
            return new NowPlayingLayoutMetrics(false, true, true, true, 68, outerH, outerV, 0);
        }

        // Left pane is weighted 0.95 / (0.95 + 1.2) = ~0.442 of remaining horizontal budget.
        var leftPaneWidth = Math.Max(0, (innerWidth - gap) * (0.95 / 2.15) - 16);
        var artHeightBudget = Math.Max(140, innerHeight - 118);
        var size = Math.Clamp(Math.Min(leftPaneWidth, artHeightBudget), 140, 470);
        return new NowPlayingLayoutMetrics(true, false, true, false, size, outerH, outerV, gap);
    }
}
