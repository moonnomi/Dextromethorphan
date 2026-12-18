using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Dextromethorphan.App.UI;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class TransportTintTests
{
    [Fact]
    public async Task ShippedShaderHasOneDyeDensityFromBevelToFaceAndKeepsNativeInkLegible()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ExercisePalette("Dark", "#719DFC");
                ExercisePalette("Light", "#435CB8");
                completed.SetResult();
            }
            catch (Exception error) { completed.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
    }

    private static void ExercisePalette(string theme, string accent)
    {
        const int w = 320, h = 94;
        var palette = ThemeManager.CreatePalette(theme, accent);
        var profile = GlassMaterials.CreateOpticsProfile(palette, effects: true)!;
        var scene = new Border { Background = Brushes.Black };
        var plate = new TransportOptics { BackdropSource = scene, Profile = profile, CornerRadius = 19 };
        var root = new Grid { Width = w, Height = h };
        root.Resources["TextBrush"] = new SolidColorBrush(palette.Text);
        root.Resources["TextMutedBrush"] = new SolidColorBrush(palette.TextMuted);
        root.Resources["AccentBrush"] = new SolidColorBrush(palette.Accent);
        var seek = GlassMaterials.MaterialAccentColor(palette);
        root.Resources["MaterialAccentBrush"] = new SolidColorBrush(seek);
        root.Children.Add(scene);
        root.Children.Add(plate);

        // A never-shown HWND lets WPF register a real sibling. Only our procedural
        // solid border is rendered, with the checked-in shader's software test seam.
        using var surface = new HwndSource(new HwndSourceParameters("Transport test")
            { Width = w, Height = h, WindowStyle = 0 });
        surface.RootVisual = root;
        root.Measure(new Size(w, h));
        root.Arrange(new Rect(0, 0, w, h));
        root.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        plate.SetSoftwareRenderForTesting(true);
        Assert.True(plate.IsActive);

        var count = plate.RegistrationCount;
        Color[] samples = [Colors.Black, Color.FromRgb(64, 64, 64), Color.FromRgb(128, 128, 128),
            Colors.White, Colors.Red, Colors.Lime, Colors.Blue, Colors.Cyan, Colors.Magenta, Colors.Yellow];
        var centers = new List<Color>();
        foreach (var sample in samples)
        {
            scene.Background = new SolidColorBrush(sample);
            // Let WPF publish the sibling redraw before sampling the retained brush.
            root.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var image = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            image.Render(root);
            var pixels = new byte[w * h * 4];
            image.CopyPixels(pixels, w * 4, 0);
            Color At(int x, int y)
            {
                int i = (y * w + x) * 4;
                return Color.FromRgb(pixels[i + 2], pixels[i + 1], pixels[i]);
            }
            var center = At(w / 2, h / 2);
            centers.Add(center);
            // Away from the subpixel contour highlight, even the steep ray field
            // may not open a clear lip around a differently dyed text bed.
            foreach (var edge in new[] { At(w / 2, 4), At(w / 2, h - 5), At(4, h / 2), At(w - 5, h / 2) })
            {
                Assert.InRange(Math.Abs(edge.R - center.R), 0, 1);
                Assert.InRange(Math.Abs(edge.G - center.G), 0, 1);
                Assert.InRange(Math.Abs(edge.B - center.B), 0, 1);
            }
            Assert.True(ThemeManager.ContrastRatio(center, palette.Text) >= 4.5, $"{theme} title on {sample}");
            Assert.True(ThemeManager.ContrastRatio(center, palette.TextMuted) >= 4.5, $"{theme} small text on {sample}");
            Assert.True(ThemeManager.ContrastRatio(center, seek) >= 3, $"{theme} seek on {sample}");
        }
        Assert.NotEqual(centers[0], centers[3]); // A perfectly uniform but opaque plate is not glass.
        if (theme == "Dark")
            Assert.True(centers[1].G - centers[0].G >= 18); // Greater than the former 25% transmission.
        Assert.Equal(count, plate.RegistrationCount);
        surface.RootVisual = null;
    }
}
