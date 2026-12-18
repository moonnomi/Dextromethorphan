using Dextromethorphan.App.UI;

namespace Dextromethorphan.Tests;

public sealed class RecordShelfLayoutTests
{
    [Theory]
    [InlineData(800, 272, false)]
    [InlineData(1024, 0, false)]
    [InlineData(1200, 320, false)]
    [InlineData(1200, 0, true)]
    [InlineData(1200, 224, true)]
    [InlineData(1366, 320, true)]
    [InlineData(1366, 520, false)]
    [InlineData(1920, 520, true)]
    public void RailProtectsTheLibraryWhenAnInspectorOpens(double window, double occupied, bool labels)
    {
        var shelf = RecordShelfMetrics.ForWindow(window, occupied);
        Assert.Equal(labels, shelf.ShowRailLabels);
        Assert.Equal(labels ? 170d : 58d, shelf.RailWidth);
    }

    [Fact]
    public void ManualCompactRailStaysIconOnlyEvenOnWideWindows()
    {
        var shelf = RecordShelfMetrics.ForWindow(1920, 224, preferCompactRail: true);
        Assert.False(shelf.ShowRailLabels);
        Assert.Equal(58d, shelf.RailWidth);
    }

    [Theory]
    [InlineData(475, true)]
    [InlineData(619, true)]
    [InlineData(620, false)]
    [InlineData(760, false)]
    public void ToolbarUsesActualContentWidthRatherThanWindowSize(double content, bool stacks) =>
        Assert.Equal(stacks, RecordShelfMetrics.StackActions(content));
}
