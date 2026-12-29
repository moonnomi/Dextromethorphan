using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Dextromethorphan.App.UI;
using Dextromethorphan.App.UI.Focus;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class UiMemoryLifetimeTests
{
    [Fact]
    public void InvalidationOnlyTracksLiveRequestsAndRejectsLateWorkers()
    {
        var versions = new ArtworkRequestVersions();
        for (var i = 0; i < 10_000; i++) versions.Invalidate($"album-{i}.png");
        Assert.Equal(0, versions.Count);

        var first = versions.Begin("A.png");
        Assert.Equal(first, versions.Begin("a.png"));
        versions.End("a.png", first);
        Assert.True(versions.IsCurrent("A.png", first));
        versions.Invalidate("a.png");
        var next = versions.Begin("A.png");
        versions.End("A.png", first);
        Assert.False(versions.IsCurrent("A.png", first));
        Assert.True(versions.IsCurrent("A.png", next));

        versions.End("A.png", next); // Last waiter cancelled while the worker was decoding.
        Assert.Equal(0, versions.Count);
        var current = versions.Begin("A.png");
        Assert.False(versions.IsCurrent("A.png", next));
        versions.Clear();
        var fresh = versions.Begin("A.png");
        versions.End("A.png", current);
        Assert.False(versions.IsCurrent("A.png", current));
        Assert.True(versions.IsCurrent("A.png", fresh));
        versions.End("A.png", fresh);
        Assert.Equal(0, versions.Count);
    }

    [Fact]
    public Task OnlyTheLastFrostedLensRestoresTheOriginalShelfCache() => OnSta(() =>
    {
        var original = new BitmapCache(.5);
        var shelf = new Border { CacheMode = original };
        var other = new Border();
        foreach (var source in new[] { shelf, other })
        {
            source.Measure(new Size(400, 250));
            source.Arrange(new Rect(0, 0, 400, 250));
        }
        var plan = TransportBackdropPlan.Create(new Rect(10, 10, 200, 60), shelf.RenderSize, new Size(200, 60))!.Value;
        var profile = new TransportOpticalProfile(Colors.Black, Colors.White);
        var dock = new GlassBackdrop(frosted: true);
        var popup = new GlassBackdrop(frosted: true);
        dock.Update(shelf, plan, profile, 1);
        popup.Update(shelf, plan, profile, 1);
        popup.Update(shelf, plan, profile, 1.25);
        var shared = Assert.IsType<BitmapCache>(shelf.CacheMode);
        Assert.Equal(1.25, shared.RenderAtScale);
        dock.Update(other, plan, profile, 1);
        Assert.Same(shared, shelf.CacheMode);
        popup.Detach();
        Assert.Same(original, shelf.CacheMode);
        dock.Detach();
        Assert.Null(other.CacheMode);

        dock.Update(other, plan, profile, 1);
        var replacement = new BitmapCache(2);
        other.CacheMode = replacement;
        dock.Detach();
        Assert.Same(replacement, other.CacheMode);
    });

    [Fact]
    public Task OnlyAnAnimatedTransitionKeepsThePreviousFocusCover() => OnSta(() =>
    {
        var cover = new CoverArt();
        var layers = cover.Children.OfType<Grid>().SelectMany(grid => grid.Children.OfType<Rectangle>()).ToArray();
        cover.Show(null, Colors.Brown, blend: false);
        cover.Show(null, Colors.Green, blend: true);
        Assert.Equal(2, layers.Count(layer => layer.Fill is not null));
        cover.Show(null, Colors.Blue, blend: false);
        Assert.Single(layers, layer => layer.Fill is not null);
    });

    private static Task OnSta(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { action(); done.SetResult(); }
            catch (Exception error) { done.SetException(error); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
    }
}
