using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Dextromethorphan.App.UI;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class GlassLeanTests
{
    [Theory]
    [InlineData(1, 1, 0)]
    [InlineData(1.04, .97, 0)]
    [InlineData(1.04, .97, -10)]
    [InlineData(.96, 1.05, 13)]
    public async Task EveryPointOfALeaningLensShowsTheShelfThatIsReallyBehindIt(double sx, double sy, double lean)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var shelf = new Border { Width = 900, Height = 700 };
                var lens = new Border
                {
                    Width = 296, Height = 280, RenderTransformOrigin = new Point(.5, .5),
                    RenderTransform = new TransformGroup { Children =
                    {
                        new ScaleTransform(sx, sy) { CenterY = -128 }, new SkewTransform(lean, 0) { CenterY = -128 }
                    } }
                };
                Canvas.SetLeft(lens, 300);
                Canvas.SetTop(lens, 200);
                var canvas = new Canvas { Children = { lens } };
                using var host = new HwndSource(new HwndSourceParameters("lean", 900, 700) { WindowStyle = unchecked((int)0x90000000), PositionX = -4000 })
                    { RootVisual = new Grid { Children = { shelf, canvas } } };
                ((UIElement)host.RootVisual).UpdateLayout();

                var plan = Assert.IsType<TransportBackdropPlan>(TransportBackdrop.TryGetPlan(lens, shelf, null));
                Assert.Equal(lean == 0, plan.Upright.IsIdentity);
                var drawn = plan.Upright;
                drawn.Invert();
                var center = new Point(148, 140);
                var toShelf = lens.TransformToVisual(shelf);
                foreach (var p in new Point[] { new(0, 0), new(296, 0), new(0, 280), new(296, 280), new(148, 12), new(40, 200) })
                {
                    var q = center + (p - center) * drawn;
                    var shown = new Point(plan.Crop.X + (q.X - plan.Destination.X) * plan.Crop.Width / plan.Destination.Width,
                        plan.Crop.Y + (q.Y - plan.Destination.Y) * plan.Crop.Height / plan.Destination.Height);
                    Assert.True((shown - toShelf.Transform(p)).Length < .01, $"{p}: {shown} is not {toShelf.Transform(p)}");
                }
                done.SetResult();
            }
            catch (Exception error) { done.SetException(error); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
    }
}
