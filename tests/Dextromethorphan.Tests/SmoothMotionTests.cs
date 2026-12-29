using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using Dextromethorphan.App.UI;
using Dextromethorphan.App.UI.Tuning;

namespace Dextromethorphan.Tests;

/// <summary>What keeps scrolling and large transitions at the display's own pace.</summary>
[Collection(WpfTestCollection.Name)]
public sealed class SmoothMotionTests
{
    [Fact]
    public Task DialRedrawsMatchFreshFacesAfterValueAndPaletteChanges() => OnSta(() =>
    {
        var face = new DialFace();
        var initial = Render(face, 1, Brushes.White, Brushes.Black);
        Assert.Equal(initial, Render(face, 1, Brushes.White, Brushes.Black));
        var changed = Render(face, 2, Brushes.White, Brushes.Black);
        Assert.NotEqual(initial, changed); // only the digits changed
        var light = Render(face, 2, Brushes.Black, Brushes.White);
        Assert.NotEqual(changed, light);
        Assert.Equal(Render(new DialFace(), 2, Brushes.Black, Brushes.White), light);
        Assert.Equal(initial, Render(face, 1, Brushes.White, Brushes.Black));

        static byte[] Render(DialFace dial, double value, Brush text, Brush surface)
        {
            const int size = (int)DialFace.DesignSize;
            dial.Resources["TextBrush"] = text;
            dial.Resources["SurfaceRaisedBrush"] = surface;
            dial.Show(DialKind.Speed, value, 0, animated: false);
            dial.Measure(new Size(size, size));
            dial.Arrange(new Rect(0, 0, size, size));
            var target = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            target.Render(dial);
            var pixels = new byte[size * size * 4];
            target.CopyPixels(pixels, size * 4, 0);
            return pixels;
        }
    });

    [Theory]
    [InlineData(217, 93, 1.25)]
    [InlineData(236, 94, 1)]
    [InlineData(203, 71, 1.5)]
    public Task BlurredShelfStaysExactlyBeneathTheSharpOne(double width, double height, double pixelsPerDip) => OnSta(() =>
    {
        // Red beyond one column and green below one row, with contents reaching far past the shelf's
        // edge. Moving both by less than a texel of the blur must move its picture just as far. The
        // software renderer used here strays by up to a texel (8 pixels) of the smallest picture; the GPU does not.
        for (var step = 0; step < 6; step++)
        {
            double column = 148 + step * 2, row = 131 + step * 2;
            var scene = new Canvas { Width = 320, Height = 220, Background = Brushes.Black, ClipToBounds = true };
            void Add(double x, double y, Color color)
            {
                var part = new Border { Width = 900, Height = 900, Background = new SolidColorBrush(color) };
                Canvas.SetLeft(part, x);
                Canvas.SetTop(part, y);
                scene.Children.Add(part);
            }
            Add(column, -900 + 122, Colors.Red);
            Add(-900 + 132, row, Color.FromArgb(255, 0, 255, 0));
            var shelf = new Border { Child = scene };
            shelf.Measure(new Size(320, 220));
            shelf.Arrange(new Rect(0, 0, 320, 220));

            var glass = new GlassBackdrop(frosted: true);
            var plan = TransportBackdropPlan.Create(new Rect(40, 90, width, height), shelf.RenderSize, new Size(width, height))!.Value;
            glass.Update(shelf, plan, new TransportOpticalProfile(Colors.Black, Colors.Black), pixelsPerDip);

            var soft = new DrawingVisual();
            using (var dc = soft.RenderOpen()) dc.DrawRectangle(glass.Soft, null, new Rect(0, 0, width, height));
            foreach (var picture in new Visual[] { glass.Sharp, soft })
            {
                var pixels = Render(picture, (int)width, (int)height);
                var across = Edge(x => pixels[5 * (int)width + x].R, (int)width) - (column - 40);
                var down = Edge(y => pixels[y * (int)width + 30].G, (int)height) - (row - 90);
                Assert.True(Math.Max(Math.Abs(across), Math.Abs(down)) <= (ReferenceEquals(picture, soft) ? 6 : 1),
                    $"{(ReferenceEquals(picture, soft) ? "Blurred" : "Sharp")} picture is {across}, {down} away at step {step}.");
            }
        }

        // Where the picture passes half of its own brightest value.
        static double Edge(Func<int, byte> value, int count)
        {
            var half = Enumerable.Range(0, count).Max(i => (int)value(i)) / 2;
            return Enumerable.Range(0, count).First(i => value(i) > half);
        }
        static Color[] Render(Visual visual, int width, int height)
        {
            var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            target.Render(visual);
            var bytes = new byte[width * height * 4];
            target.CopyPixels(bytes, width * 4, 0);
            return [.. Enumerable.Range(0, width * height).Select(i => Color.FromRgb(bytes[i * 4 + 2], bytes[i * 4 + 1], bytes[i * 4]))];
        }
    });

    [Fact]
    public void ListsBuildNoRowsBeyondTheirEdge()
    {
        // A cache there costs a second complete layout pass after every scrolled frame.
        var lengths = Load("UI", "Styles", "Theme.xaml").Descendants().Where(e => e.Name.LocalName == "Setter"
            && (string?)e.Attribute("Property") == "VirtualizingPanel.CacheLength").Select(e => (string?)e.Attribute("Value")).ToArray();
        Assert.Equal(["0", "0", "0"], lengths);
    }

    [Fact]
    public void CoverPlaceholderIsNotDrawnBeneathACover()
    {
        var trigger = Load("MainWindow.xaml").Descendants().Single(e => e.Name.LocalName == "DataTrigger"
            && (string?)e.Attribute("Binding") == "{Binding Source, ElementName=Cover}");
        Assert.Equal("{x:Null}", (string?)trigger.Attribute("Value"));
        Assert.Contains(trigger.Ancestors().First(e => e.Name.LocalName == "Style").Elements(), e =>
            (string?)e.Attribute("Property") == "Visibility" && (string?)e.Attribute("Value") == "Hidden");
    }

    private static XDocument Load(params string[] path)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !Directory.Exists(Path.Combine(folder.FullName, "src", "Dextromethorphan.App"))) folder = folder.Parent;
        return XDocument.Load(Path.Combine([folder!.FullName, "src", "Dextromethorphan.App", .. path]));
    }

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
