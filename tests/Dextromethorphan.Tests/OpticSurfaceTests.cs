using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Dextromethorphan.App.UI;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class OpticSurfaceTests
{
    [Fact]
    public Task SleeveClipsDecodedArtAndReusesOneFrozenGeometryPerSize() => OnSta(() =>
    {
        static RoundedSleeve Sleeve(double width)
        {
            var sleeve = new RoundedSleeve { CornerRadius = new CornerRadius(7), Child = new Border() };
            var size = new Size(width, 120);
            sleeve.Measure(size);
            sleeve.Arrange(new Rect(size));
            return sleeve;
        }

        var sleeve = Sleeve(160);
        var clip = Assert.IsType<RectangleGeometry>(sleeve.Clip);
        Assert.True(clip.IsFrozen);
        Assert.False(clip.FillContains(new Point(0.25, 0.25)));
        Assert.True(clip.FillContains(new Point(8, 1)));
        Assert.Same(clip, Sleeve(160).Clip);
        Assert.NotSame(clip, Sleeve(100).Clip);
        sleeve.CornerRadius = new CornerRadius(0);
        Assert.Null(sleeve.Clip);
    });

    [Fact]
    public Task CheckablePopupDrawsItsCheckWithoutChangingRowGeometry() => OnSta(() =>
    {
        var theme = LoadTheme();
        var item = new MenuItem { Header = "_Repeat", IsCheckable = true };
        item.Resources.MergedDictionaries.Add(theme);
        item.Style = (Style)theme["ThemedMenuItemStyle"];
        Layout(item);
        var glyph = Assert.IsType<System.Windows.Shapes.Path>(item.Template.FindName("CheckGlyph", item));
        var before = item.DesiredSize;
        Assert.NotEqual(Visibility.Visible, glyph.Visibility);
        item.IsChecked = true;
        Layout(item);
        Assert.Equal(Visibility.Visible, glyph.Visibility);
        Assert.Equal(before, item.DesiredSize);
        item.IsChecked = false;
        Assert.NotEqual(Visibility.Visible, glyph.Visibility);
    });

    [Fact]
    public Task SlidersTintOnlyWhenTheirForegroundOptsInAndSearchHasNativeTextHost() => OnSta(() =>
    {
        var theme = LoadTheme();
        var root = new StackPanel();
        root.Resources.MergedDictionaries.Add(theme);
        var generic = new Slider { Style = (Style)theme["ThemedSliderStyle"] };
        var seek = new Slider { Style = (Style)theme["ThemedSliderStyle"], Foreground = Brushes.MediumPurple };
        var search = new TextBox { Style = (Style)theme["SearchFieldStyle"], Text = "Kandinsky" };
        root.Children.Add(generic);
        root.Children.Add(seek);
        root.Children.Add(search);
        Layout(root);
        Track TrackOf(Slider s) => Assert.IsType<Track>(s.Template.FindName("PART_Track", s));
        var normalTrack = TrackOf(generic);
        var seekTrack = TrackOf(seek);
        Assert.Same(generic.Foreground, normalTrack.Thumb.Background);
        Assert.NotSame(seek.Foreground, normalTrack.Thumb.Background);
        Assert.Same(seek.Foreground, seekTrack.DecreaseRepeatButton.Background);
        Assert.Same(seek.Foreground, seekTrack.Thumb.Background);
        Assert.IsType<ScrollViewer>(search.Template.FindName("PART_ContentHost", search));
        search.SelectAll();
        Assert.Equal("Kandinsky", search.SelectedText);
    });

    private static ResourceDictionary LoadTheme() =>
        (ResourceDictionary)Application.LoadComponent(
            new Uri("/Dextromethorphan;component/UI/Styles/Theme.xaml", UriKind.Relative));

    private static void Layout(FrameworkElement element)
    {
        element.Measure(new Size(360, 200));
        element.Arrange(new Rect(new Point(), element.DesiredSize));
        element.UpdateLayout();
    }

    private static Task OnSta(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { action(); done.SetResult(); }
            catch (Exception error) { done.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
    }
}
