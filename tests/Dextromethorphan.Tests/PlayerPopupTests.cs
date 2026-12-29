using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using Dextromethorphan.App.UI;
using Dextromethorphan.App.UI.Views;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class PlayerPopupTests
{
    private static readonly Rect Button = new(600, 500, 32, 32), Above = new(420, 140, 392, 340), Next = new(560, 290, 312, 190);

    [Fact]
    public Task TheGlassPoursOutOfItsButtonAndFlowsToTheNextPage() => OnWindow(host =>
    {
        var (popup, first, second) = Popup(host);
        popup.Show(first, Button, Above, .5, animate: true);
        Assert.Equal(new Rect(598, 498, 36, 36), popup.Shape);
        Assert.False(popup.IsHitTestVisible); // the button beneath keeps the pointer
        Settle(popup, Above);
        Assert.True(popup.IsHitTestVisible);

        popup.Show(second, Button, Next, .5, animate: true);
        Assert.InRange((popup.Shape.TopLeft - Above.TopLeft).Length, 0, .2); // nothing jumps
        for (var i = 0; i < 4; i++) popup.Step(1 / 120d);
        var turned = popup.Shape;
        popup.Show(first, Button, Above, .5, animate: true); // changing one's mind halfway
        Assert.Equal(turned, popup.Shape);
        Settle(popup, Above);
        Assert.Same(first, popup.Page);
    });

    [Fact]
    public Task WithoutMotionItIsSimplyThereOrGone() => OnWindow(host =>
    {
        var (popup, first, second) = Popup(host);
        popup.Show(first, Button, Above, .5, animate: false);
        Assert.Equal((Above, 1d, false), (popup.Shape, popup.Opacity, popup.IsMoving));
        popup.Show(second, Button, Next, .5, animate: false);
        Assert.Equal((Next, Visibility.Collapsed, Visibility.Visible), (popup.Shape, first.Visibility, second.Visibility));
        popup.Close(Button, animate: false);
        Assert.Equal((Visibility.Collapsed, Visibility.Collapsed, false), (popup.Visibility, second.Visibility, popup.IsMoving));
        Assert.Null(popup.Page);
    });

    [Fact]
    public Task APageKeepsItsSizeWhileTheGlassStretchesAndSaysWhenItGrows() => OnWindow(host =>
    {
        var (popup, first, _) = Popup(host);
        var asked = 0;
        popup.PageResized += (_, _) => asked++;
        popup.Show(first, Button, Above, .5, animate: false);
        host.UpdateLayout();
        popup.Aim(Next, animate: false);
        host.UpdateLayout();
        Assert.Equal((new Size(392, 340), 0), (first.RenderSize, asked));
        first.Height = 380;
        host.UpdateLayout();
        Assert.Equal(1, asked);
    });

    [Fact]
    public Task TheThreeDotsTakeInWhateverThePlayerCannotShow() => OnWindow(host =>
    {
        var panel = new MorePanel { DataContext = new Song() };
        host.Children.Add(panel);
        string[] Shown()
        {
            host.UpdateLayout();
            var tiles = (UniformGrid)panel.FindName("Tiles");
            return tiles.Children.OfType<ButtonBase>().Where(x => x.Visibility == Visibility.Visible).Select(x => (string)x.Tag).ToArray();
        }
        string[] always = ["Add bookmark", "Stop after song", "Stop after queue", "Full screen"], modes = ["Speed and pitch", "Shuffle", "Repeat"];
        panel.Prepare(square: false, noModes: false, fullScreen: false);
        Assert.Equal(always, Shown());
        panel.Prepare(square: false, noModes: true, fullScreen: false);
        Assert.Equal([.. modes, .. always], Shown());
        panel.Prepare(square: true, noModes: true, fullScreen: true);
        Assert.Equal(["Queue", "Focus view", .. modes, .. always], Shown());
        Assert.Equal(Visibility.Visible, ((FrameworkElement)panel.FindName("VolumeRow")).Visibility);
        Assert.True(((ToggleButton)panel.FindName("FullScreenTile")).IsChecked);
        Assert.Equal("Full screen", AutomationProperties.GetName((DependencyObject)panel.FindName("FullScreenTile")));
    });

    [Fact]
    public Task ChaptersAndBookmarksAppearOnlyWhenThereAreAnyAndTheirListLeavesWithTheLast() => OnWindow(host =>
    {
        var song = new Song();
        var panel = new MorePanel { DataContext = song };
        host.Children.Add(panel);
        panel.Prepare(false, false, false);
        host.UpdateLayout();
        var (chapters, bookmarks) = ((Button)panel.FindName("ChaptersRow"), (Button)panel.FindName("BookmarksRow"));
        Assert.Equal((Visibility.Collapsed, Visibility.Collapsed), (chapters.Visibility, bookmarks.Visibility));
        var plain = panel.DesiredSize.Height;

        song.Bookmarks.Add(new PlaybackBookmark(1, 1, "Drop", TimeSpan.FromSeconds(43), default, default));
        host.UpdateLayout();
        Assert.Equal((Visibility.Collapsed, Visibility.Visible), (chapters.Visibility, bookmarks.Visibility));
        Assert.True(panel.DesiredSize.Height > plain);

        bookmarks.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        host.UpdateLayout();
        Assert.True(panel.IsListOpen);
        song.Bookmarks.Clear();
        host.UpdateLayout();
        Assert.False(panel.IsListOpen);
        Assert.Equal(plain, panel.DesiredSize.Height, 1);
    });

    private static (GlassPopup, Border, Border) Popup(Grid host)
    {
        Border first = new() { Width = 392, Height = 340 }, second = new() { Width = 312, Height = 190 };
        var popup = new GlassPopup { Pages = { first, second } };
        host.Children.Add(new Canvas { Children = { popup } });
        return (popup, first, second);
    }

    private static void Settle(GlassPopup popup, Rect target)
    {
        var steps = 0;
        while (popup.Step(1 / 120d))
        {
            Assert.InRange(++steps, 1, 84); // seven tenths of a second at the very most
            Assert.True(popup.Shape is { Width: >= 36, Height: >= 36 });
            if (steps < 40) continue; // by now only the last quiver may be left
            Assert.InRange(popup.Shape.Left, target.Left - 6, target.Left + 6);
            Assert.InRange(popup.Shape.Top, target.Top - 6, target.Top + 6);
        }
        Assert.InRange(popup.Shape.Right, target.Right - .2, target.Right + .2);
    }

    private sealed class Song
    {
        public object CurrentTrack { get; } = new { Chapters = Array.Empty<AudioChapter>(), IsLoved = false };
        public ObservableCollection<PlaybackBookmark> Bookmarks { get; } = [];
    }

    private static async Task OnWindow(Action<Grid> check)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var root = new Grid();
                using var host = new HwndSource(new HwndSourceParameters("popup", 900, 700) { WindowStyle = unchecked((int)0x90000000), PositionX = -4000,
                    ExtendedWindowStyle = 0x08000000 /* never takes focus from tests that need it */ }) { RootVisual = root };
                check(root);
                done.SetResult();
            }
            catch (Exception error) { done.SetException(error); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
