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
        var moved = MiniPlayerGeometry.Drag(size, detached, new(415, 232), new(15, -40), new(15, -40), false).Frame;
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
        var b = MiniPlayerGeometry.Drag(stage, new(a, 1), new(a.X - x, a.Top - y), new(-x, -y), new(80, 0), true).Frame;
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

    [Theory]
    [InlineData(.22)]
    [InlineData(.51)]
    [InlineData(.82)]
    public void ReleasingPartWayAndUsingTheDockButtonFollowTheHeldContour(double initialMix)
    {
        var stage = new Size(1000, 700);
        var dock = new TransportPose(MiniPlayerGeometry.Dock(stage), 0);
        var mini = new TransportPose(MiniPlayerGeometry.DefaultSquare(stage), 1);
        var travel = mini.Frame.Height - dock.Frame.Height + 28;
        TransportPose Held(double mix) => MiniPlayerGeometry.Pull(stage, dock, new(0, -mix * travel), true);
        var held = Held(initialMix);
        foreach (var (from, to) in new[] { (held, mini), (held, dock), (dock, mini), (mini, dock) })
        {
            Assert.Equal(from, MiniPlayerGeometry.Settle(from, to, 0, stage));
            foreach (var t in new[] { .035, .1, .2, .3, .4 }) // the approach, before the rebound
            {
                var coast = MiniPlayerGeometry.Settle(from, to, t, stage);
                var manuallyHeld = Held(coast.Mix);
                Assert.Equal(manuallyHeld.Frame.Width, coast.Frame.Width, 7);
                Assert.Equal(manuallyHeld.Frame.Height, coast.Frame.Height, 7);
            }
            Assert.Equal(to, MiniPlayerGeometry.Settle(from, to, 1, stage));
        }
    }

    [Fact]
    public void DownwardPressureSpreadsTheActualSquareAndCanBeScrubbedBack()
    {
        var stage = new Size(980, 660);
        var grip = new Point(stage.Width / 2, stage.Height - 12 - MiniPlayerGeometry.Side(stage));
        var square = new TransportPose(MiniPlayerGeometry.SquareAt(stage, grip), 1);
        var dock = new TransportPose(MiniPlayerGeometry.Dock(stage), 0);
        var travel = square.Frame.Height - dock.Frame.Height + 28;
        TransportPose Push(double distance, bool motion = true) => MiniPlayerGeometry.Drag(stage, square,
            grip + new Vector(0, distance), new(0, distance), new(0, 8), motion);
        var shallow = Push(30);
        var halfway = Push(travel / 2);
        Assert.True(MiniPlayerGeometry.ShouldDock(stage, square.Frame, grip + new Vector(0, 30), new(0, 30)));
        Assert.InRange(halfway.Mix, .4999, .5001);
        Assert.True(shallow.Frame.Width > square.Frame.Width && shallow.Frame.Height < square.Frame.Height);
        Assert.True(halfway.Frame.Width > shallow.Frame.Width && halfway.Frame.Height < shallow.Frame.Height);
        var heldUp = MiniPlayerGeometry.Pull(stage, dock, new(0, -travel / 2), true);
        Assert.Equal(heldUp.Frame.Width, halfway.Frame.Width, 7);
        Assert.Equal(heldUp.Frame.Height, halfway.Frame.Height, 7);
        Assert.Equal(dock, Push(travel + 1));
        Assert.Equal(shallow, Push(30)); // reverse the same contact, no latched "hot" shape
        Assert.Equal(square, Push(0));
        Assert.Equal(square.Frame.Size, Push(travel, motion: false).Frame.Size);
    }

    [Fact]
    public void SidewaysAndOutsideTheDockMouthRemainFreeMoves()
    {
        var stage = new Size(1480, 720);
        var grip = new Point(740, stage.Height - 12 - MiniPlayerGeometry.Side(stage));
        var start = new TransportPose(MiniPlayerGeometry.SquareAt(stage, grip), 1);
        foreach (var delta in new[] { new Vector(127, 0), new Vector(-660, 95), new Vector(660, 95) })
        {
            var point = grip + delta;
            Assert.False(MiniPlayerGeometry.ShouldDock(stage, start.Frame, point, delta));
            Assert.Equal(1, MiniPlayerGeometry.Drag(stage, start, point, delta, default, true).Mix);
        }
    }

    [Fact]
    public void AGrabDuringSettleKeepsTheDisplayedGeometryInsteadOfSnappingToCommittedSquare()
    {
        var stage = new Size(964, 698);
        var dock = new TransportPose(MiniPlayerGeometry.Dock(stage), 0);
        var mini = new TransportPose(MiniPlayerGeometry.DefaultSquare(stage), 1);
        foreach (var t in new[] { .12, .36, .57, .84 })
        {
            var current = MiniPlayerGeometry.Settle(dock, mini, t, stage);
            var grip = new Point(current.Frame.X + current.Frame.Width / 2, current.Frame.Top + 8);
            Assert.Equal(current, MiniPlayerGeometry.Drag(stage, current, grip, default, default, true));
            var delta = new Vector(.01, -.01);
            var next = MiniPlayerGeometry.Drag(stage, current, grip + delta, delta, delta, true);
            Assert.InRange(Math.Abs(current.Frame.Width - next.Frame.Width), 0, .12);
            Assert.InRange(Math.Abs(current.Frame.Height - next.Frame.Height), 0, .12);
            Assert.InRange((current.Frame.Location - next.Frame.Location).Length, 0, .12);
            Assert.Equal(current, MiniPlayerGeometry.Settle(current, dock, 0, stage)); // escape/reversal
        }
    }

    [Fact]
    public void ActivationShowsTheMiddleAndMovingReleaseCanCarryItsForwardVelocity()
    {
        var stage = new Size(980, 700);
        var dock = new TransportPose(MiniPlayerGeometry.Dock(stage), 0);
        var mini = new TransportPose(MiniPlayerGeometry.DefaultSquare(stage), 1);
        Assert.InRange(MiniPlayerGeometry.Settle(dock, mini, .17, stage).Mix, .35, .65); // ~125 ms of 730
        const double dt = .0001;
        Assert.InRange(MiniPlayerGeometry.Settle(dock, mini, dt, stage, 1.4).Mix / dt, 1.39, 1.41);
        Assert.InRange(MiniPlayerGeometry.Settle(dock, mini, dt, stage).Mix / dt, 0, .01);
        Assert.Equal(mini, MiniPlayerGeometry.Settle(dock, mini, 1, stage, 1.4));
    }

    [Fact]
    public void AThrownSquareCarriesPastItsSpotAndACarefulDropDoesNotCoast()
    {
        var stage = new Size(1200, 730);
        var from = new TransportPose(MiniPlayerGeometry.SquareAt(stage, new(300, 200)), 1);
        var to = new TransportPose(MiniPlayerGeometry.SquareAt(stage, new(700, 200)), 1);
        var path = Enumerable.Range(0, 101).Select(i => MiniPlayerGeometry.Settle(from, to, i / 100d, stage, 4).Frame).ToArray();
        Assert.InRange(path.Max(f => f.X), to.Frame.X + 4, to.Frame.X + 18);
        Assert.All(path, f => Assert.Equal(from.Frame.Size, f.Size));
        Assert.Equal(to.Frame, path[^1]);
        Assert.Equal(default, MiniPlayerGeometry.Coast(new(.1, .1)));
        var flick = MiniPlayerGeometry.Coast(new(1.2, 0));
        Assert.True(flick.X > 100 && flick.Y == 0);
        Assert.InRange(MiniPlayerGeometry.Coast(new(-40, 40)).Length, 300, 321);
    }

    [Fact]
    public void DockFeedbackIsThePlayerNotAnOverlayAndTheGripAloneOpensAndDocksIt()
    {
        var doc = AccessibilityXamlContractTests.Load("src/Dextromethorphan.App/MainWindow.xaml");
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var stage = Assert.Single(doc.Descendants(), n => (string?)n.Attribute(x + "Name") == "TransportStage");
        var visualChildren = stage.Elements().Where(e => !e.Name.LocalName.Contains('.'));
        Assert.Equal("FloatingTransport", (string?)Assert.Single(visualChildren).Attribute(x + "Name"));
        var button = Assert.Single(stage.Descendants(), n => (string?)n.Attribute(x + "Name") == "TransportGrip");
        Assert.Equal("TransportGrip_Click", (string?)button.Attribute("Click"));
        Assert.False(string.IsNullOrEmpty((string?)button.Attribute("AutomationProperties.HelpText")));
        Assert.DoesNotContain(stage.Descendants(), n => (string?)n.Attribute(x + "Name") == "MiniDockButton");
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
        foreach (var name in new[] { "SeekSlider", "TransportCoverImage", "PlaybackButtons", "TransportGrip" })
        {
            var el = Named(name);
            Assert.Contains(player, el.Ancestors());
            Assert.DoesNotContain(lens, el.Ancestors()); // text & controls do not enter the shader
        }
        Assert.Equal("Button", Named("TransportGrip").Name.LocalName);
        Assert.Single(Named("PlaybackButtons").Descendants(), e => (string?)e.Attribute("Command") == "{Binding TogglePlaybackCommand}");
    }
}
