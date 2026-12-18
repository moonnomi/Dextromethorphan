using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Dextromethorphan.App.UI;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class RailRefractionTests
{
    // Deliberately no cover, diagnostic stripes, simulated text mask, or fake glass image.
    // The only detail on the left is a native WPF label; the only detail at right is the
    // same runout engraving the empty/default library actually draws.
    [Theory]
    [InlineData("Dark", "#719DFC")]
    [InlineData("Light", "#435CB8")]
    public Task CrossingTheGlassBendsRealInkAndEngravingButNotTheRestOfTheRail(string theme, string accent)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { Exercise(theme, accent); done.SetResult(); }
            catch (Exception error) { done.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
    }

    private static void Exercise(string theme, string accent)
    {
        const int w = 155, h = 111;
        var palette = ThemeManager.CreatePalette(theme, accent);
        var profile = GlassMaterials.CreateOpticsProfile(palette, true)!;
        var ink = new SolidColorBrush(palette.Text);
        var tone = new SolidColorBrush(palette.Accent);
        var scene = new Grid();
        scene.Children.Add(new RailInlay
        {
            Surface = new SolidColorBrush(palette.Surface), GrooveInk = ink, AccentInk = tone, OpticalProfile = profile
        });
        var rows = new StackPanel();
        foreach (var label in new[] { "Albums", "Artists", "Genres" })
        {
            rows.Children.Add(new Border
            {
                Height = 37, Padding = new Thickness(14, 0, 0, 0),
                Child = new TextBlock { Text = label, FontSize = 14, FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center, Foreground = ink }
            });
        }
        scene.Children.Add(rows);
        var plate = new TransportOptics
        {
            Profile = profile, NavigationLens = true, BackdropSource = scene, Width = w, Height = 37, CornerRadius = 17,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 18, 0, 0)
        };
        var root = new Grid { Height = h, Width = w };
        root.Resources[GlassMaterials.MaterialAccent] = tone;
        root.Children.Add(scene);
        root.Children.Add(plate);
        using var hwnd = new HwndSource(new HwndSourceParameters("Navigation refraction test")
        {
            Width = w, Height = h, WindowStyle = 0
        });
        hwnd.RootVisual = root;
        root.Measure(new Size(w, h)); root.Arrange(new Rect(0, 0, w, h));
        root.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        plate.SetSoftwareRenderForTesting(true);
        Assert.True(plate.IsActive);

        byte[] Capture()
        {
            root.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var b = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            b.Render(root);
            var p = new byte[w * h * 4];
            b.CopyPixels(p, w * 4, 0);
            return p;
        }
        static int Difference(byte[] a, byte[] b, int i) =>
            Math.Max(Math.Abs(a[i] - b[i]), Math.Max(Math.Abs(a[i + 1] - b[i + 1]), Math.Abs(a[i + 2] - b[i + 2])));
        static int Changed(byte[] a, byte[] b, int x0, int y0, int x1, int y1, int threshold)
        {
            int n = 0;
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                    if (Difference(a, b, (y * w + x) * 4) > threshold) n++;
            return n;
        }

        plate.RefractionStrength = 0;
        var flat = Capture();
        var registrations = plate.RegistrationCount;
        plate.RefractionStrength = 1.5;
        var refracted = Capture();
        Assert.True(Changed(flat, refracted, 14, 18, 90, 55, 18) > 30, "The crossing must bend actual glyph pixels.");
        Assert.True(Changed(flat, refracted, 125, 18, 154, 55, 4) > 15, "A library with no artwork must have detail to refract.");
        Assert.Equal(0, Changed(flat, refracted, 0, 76, w, h, 0));
        plate.RefractionStrength = 0;
        plate.TintDensity = 0;
        var clear = Capture();
        plate.TintDensity = 1;
        var dyed = Capture();
        Assert.True(Difference(clear, dyed, (36 * w + 90) * 4) > 5);
        Assert.Equal(registrations, plate.RegistrationCount); // constants changed, not the retained crop

        // At maximum density even the transported ink remains readable through the face.
        plate.Margin = new Thickness(0);
        var reading = Capture();
        static Color ColorAt(byte[] p, int x, int y)
        {
            int i = 4 * (y * w + x);
            return Color.FromRgb(p[i + 2], p[i + 1], p[i]);
        }
        var backdrop = ColorAt(reading, 91, 18);
        double strongest = 0;
        for (int y = 10; y < 29; y++)
            for (int x = 14; x < 83; x++)
                strongest = Math.Max(strongest, ThemeManager.ContrastRatio(ColorAt(reading, x, y), backdrop));
        Assert.True(strongest >= 4.5, $"Reading-face text contrast on {theme}: {strongest:F2}.");
        hwnd.RootVisual = null;
    }
}
