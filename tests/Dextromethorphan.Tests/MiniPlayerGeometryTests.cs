using System.Windows;
using System.Xml.Linq;
using Dextromethorphan.App.UI;

namespace Dextromethorphan.Tests;

public sealed class MiniPlayerGeometryTests
{
    [Theory]
    [InlineData(460, 540, 20, 420)]
    [InlineData(980, 746, 20, 940)]
    [InlineData(1300, 820, 180, 940)]
    public void ClosedPlayerKeepsTheOldShelfGutters(double width, double height, double x, double w)
    {
        var dock = MiniPlayerGeometry.Dock(new(width, height));
        Assert.Equal(new Rect(x, height - 112, w, 94), dock);
    }

    [Theory]
    [InlineData(0, -43, false)]
    [InlineData(0, -44, true)]
    [InlineData(80, -54, true)]
    [InlineData(280, -44, false)]
    [InlineData(10, 40, false)]
    public void DetachRequiresAnUpwardPull(double x, double y, bool accept) =>
        Assert.Equal(accept, MiniPlayerGeometry.ShouldDetach(new(x, y)));

    [Fact]
    public void DirectPullNecksInHeightensAndKeepsItsHandleOnThePointer()
    {
        var stage = new Size(920, 650);
        var dock = MiniPlayerGeometry.Dock(stage);
        var origin = new TransportPose(dock, 0);
        Assert.Equal(origin, MiniPlayerGeometry.Pull(stage, origin, default, motion: true));
        var half = MiniPlayerGeometry.Pull(stage, origin, new(0, -110), true);
        var free = MiniPlayerGeometry.Pull(stage, origin, new(85, -260), true);
        Assert.InRange(half.Mix, .2, .8);
        Assert.InRange(half.Frame.Width, free.Frame.Width + 1, dock.Width - 1);
        Assert.InRange(half.Frame.Height, dock.Height + 1, free.Frame.Height - 1);
        Assert.Equal(dock.Top - 110, half.Frame.Top);
        Assert.Equal(1, free.Mix);
        Assert.Equal(MiniPlayerGeometry.PreferredSide, free.Frame.Height);
        Assert.Equal(free.Frame.Height, free.Frame.Width);
        Assert.Equal(dock.Top - 260, free.Frame.Top);
        Assert.Equal(dock.X + dock.Width / 2 + 85, free.Frame.X + free.Frame.Width / 2);
    }

    [Fact]
    public void ReducedMotionUsesOnlyStableShapes()
    {
        var size = new Size(800, 600);
        var origin = new TransportPose(MiniPlayerGeometry.Dock(size), 0);
        Assert.Equal(origin, MiniPlayerGeometry.Pull(size, origin, new(4, -42), false));
        var detached = MiniPlayerGeometry.Pull(size, origin, new(4, -48), false);
        Assert.Equal(1, detached.Mix);
        Assert.Equal(detached.Frame.Width, detached.Frame.Height);
        var moved = MiniPlayerGeometry.Drag(size, detached.Frame, new(15, -40), new(15, -40), false);
        Assert.Equal(moved.Width, moved.Height);
    }

    [Theory]
    [InlineData(1250, 720, -9999, 3000)]
    [InlineData(430, 540, 9999, -9000)]
    [InlineData(220, 250, 6000, 6000)]
    public void ResizingAndOffscreenDragCannotLoseTheSquare(double w, double h, double x, double y)
    {
        var stage = new Size(w, h);
        var a = MiniPlayerGeometry.SquareAt(stage, new(x, y));
        Assert.True(new Rect(stage).Contains(a));
        Assert.True(a.Left >= 12 && a.Right <= w - 12 && a.Top >= 12 && a.Bottom <= h - 12);
        Assert.Equal(a.Width, a.Height);
        var b = MiniPlayerGeometry.Drag(stage, a, new(-x, -y), new(80, 0), true);
        Assert.True(new Rect(stage).Contains(b));
    }

    [Fact]
    public void SlidingAlongLowerEdgeIsNotTheSameAsPushingIntoDock()
    {
        var stage = new Size(930, 620);
        var a = MiniPlayerGeometry.SquareAt(stage, new(450, 600));
        Assert.False(MiniPlayerGeometry.ShouldDock(stage, a, new(650, 600), new(200, 1)));
        Assert.False(MiniPlayerGeometry.ShouldDock(stage, a, new(450, a.Top + 20), new(0, 20)));
        Assert.True(MiniPlayerGeometry.ShouldDock(stage, a, new(450, a.Top + 40), new(0, 40)));
    }

    [Fact]
    public void SpringSlightlyOvershootsButNeverScalesOrMovesOutsideTheShelf()
    {
        var stage = new Size(1200, 730);
        var a = new TransportPose(MiniPlayerGeometry.Dock(stage), 0);
        var b = new TransportPose(MiniPlayerGeometry.DefaultSquare(stage), 1);
        var frames = Enumerable.Range(0, 101).Select(i => MiniPlayerGeometry.Settle(a, b, i / 100d, stage)).ToArray();
        Assert.Equal(a, frames[0]);
        Assert.Equal(b, frames[^1]);
        Assert.Contains(frames, f => f.Frame.Height > b.Frame.Height + 1);
        Assert.All(frames, f =>
        {
            Assert.True(new Rect(stage).Contains(f.Frame));
            Assert.InRange(f.Mix, 0, 1);
            Assert.InRange(f.Frame.Width, b.Frame.Width - 14, a.Frame.Width);
            Assert.InRange(f.Frame.Height, a.Frame.Height, b.Frame.Height + 14);
        });
    }

    [Fact]
    public void BothPosesUseOneExistingNativeTransportNotTwoSessions()
    {
        var doc = AccessibilityXamlContractTests.Load("src/Dextromethorphan.App/MainWindow.xaml");
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Named(string name) => Assert.Single(doc.Descendants(), e => (string?)e.Attribute(x + "Name") == name);
        var stage = Named("TransportStage");
        Assert.Equal("Canvas", stage.Name.LocalName);
        Assert.Null(stage.Attribute("Background")); // no input blocker over the rest of the app
        var player = Named("FloatingTransport");
        Assert.Same(stage, player.Parent);
        var lens = Named("PlayerOptics");
        Assert.Contains(player, lens.Ancestors());
        foreach (var name in new[] { "SeekSlider", "TransportCoverImage", "PlaybackButtons", "TransportGrip", "MiniDockButton" })
        {
            var el = Named(name);
            Assert.Contains(player, el.Ancestors());
            Assert.DoesNotContain(lens, el.Ancestors()); // text & controls do not enter the shader
        }
        Assert.Equal("Button", Named("TransportGrip").Name.LocalName);
        Assert.Single(Named("PlaybackButtons").Descendants(), e => (string?)e.Attribute("Command") == "{Binding TogglePlaybackCommand}");
    }
}
