using System.Windows;
using Dextromethorphan.App.UI;

namespace Dextromethorphan.Tests;

public sealed class SpringMotionTests
{
    [Fact]
    public void TheSpringIsTheSameAtAnyFrameRateAndSurvivesALongStall()
    {
        double Run(int hz)
        {
            var spring = new Spring();
            for (var i = 0; i < hz / 5; i++) spring.Step(1, 1d / hz, 19, .5);
            return spring.Value;
        }
        Assert.Equal(Run(240), Run(30), 9);
        var stalled = new Spring { Velocity = 40 };
        stalled.Step(0, 30, 19, .5);
        Assert.True(stalled.IsAtRest(0, 1e-6));
    }

    [Fact]
    public void TheArrivalCurveOvershootsOnceAndLandsExactly()
    {
        var curve = Enumerable.Range(0, 1001).Select(i => SpringCurve.At(i / 1000d, 0, 6, 5.78)).ToArray();
        Assert.Equal(0, curve[0]);
        Assert.Equal(1, curve[^1]);
        Assert.InRange(curve.Max(), 1.02, 1.06);
        for (var i = 1; i < curve.Length; i++) Assert.InRange(Math.Abs(curve[i] - curve[i - 1]), 0, .006); // no snap
    }

    [Fact]
    public void AHeldBodySwellsTravelStretchesItAndItAlwaysComesToRestAtOneToOne()
    {
        var body = new GlassInertia();
        const double frame = 1 / 60d;
        for (var i = 0; i < 40; i++) body.Step(default, held: true, mix: 1, frame);
        Assert.InRange(body.ScaleX, 1.02, 1.05);
        Assert.Equal(body.ScaleX, body.ScaleY, 3);
        for (var i = 0; i < 20; i++) body.Step(new Vector(1600, 0), true, 1, frame);
        Assert.True(body.ScaleX > body.ScaleY + .06);
        for (var i = 0; i < 20; i++) body.Step(new Vector(0, 1600), true, 1, frame);
        Assert.True(body.ScaleX > body.ScaleY + .06); // going down, the late bottom edge squashes it
        for (var i = 0; i < 20; i++) body.Step(new Vector(0, -1600), true, 1, frame);
        Assert.True(body.ScaleY > body.ScaleX + .06); // and going up it draws out

        var wobbled = false;
        var frames = 0;
        while (body.Step(default, false, 1, frame))
        {
            wobbled |= body.ScaleX > body.ScaleY; // it swings back through round
            Assert.True(++frames < 180, "The body must go to sleep.");
        }
        Assert.True(wobbled);
        Assert.Equal(1, body.ScaleX, 2);
        // A violent throw or a stalled frame cannot turn the player inside out.
        body.Step(new Vector(9e6, 0), true, 1, 4);
        Assert.InRange(body.ScaleX, .8, 1.25);
        Assert.InRange(body.ScaleY, .8, 1.25);
    }

    [Fact]
    public void TheBottomEdgeFollowsLateWobblesAndEndsExactlyUpright()
    {
        const double frame = 1 / 60d;
        var body = new GlassInertia();
        body.Step(new Vector(1800, 0), true, 1, frame);
        Assert.InRange(body.Lean, -.03, 0); // it does not jump
        for (var i = 0; i < 30; i++) body.Step(new Vector(1800, 0), true, 1, frame);
        Assert.InRange(body.Lean, -GlassInertia.MaxLean, -.09); // moving right, the bottom is left behind
        double most = 0, back = 0;
        var frames = 0;
        while (body.Step(default, true, 1, frame))
        {
            most = Math.Max(most, body.Lean);
            if (most > .03) back = Math.Min(back, body.Lean);
            Assert.True(++frames < 240, "The body must go to sleep.");
        }
        Assert.InRange(most, .04, .2); // catches up, runs past...
        Assert.InRange(back, -.1, -.005); // ...and returns, smaller
        Assert.Equal(0, body.Lean);

        // Shaking cannot tear it, a vertical move does not lean it, and the docked bar stays firm.
        for (var i = 0; i < 300; i++)
        {
            body.Step(new Vector(i / 14 % 2 == 0 ? 9e4 : -9e4, 0), true, 1, frame);
            Assert.InRange(body.Lean, -GlassInertia.MaxLean, GlassInertia.MaxLean);
        }
        body.Reset();
        Assert.Equal(0, body.Lean);
        for (var i = 0; i < 30; i++) body.Step(new Vector(0, 1800), true, 1, frame);
        Assert.Equal(0, body.Lean);
        for (var i = 0; i < 30; i++) body.Step(new Vector(1800, 0), true, 0, frame);
        Assert.Equal(0, body.Lean);
    }
}
