using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Dextromethorphan.App.UI.Focus;

/// <summary>Reuse the picture and its colours while the same album cover stays on screen.</summary>
internal sealed record FocusCover(CoverPalette Palette, BitmapSource? Picture)
{
    private readonly record struct Version(string File, long Length, DateTime Written);
    private Version? Source { get; init; }
    private Color Fallback { get; init; }

    internal static FocusCover Load(string? path, Color fallback, FocusCover? previous)
    {
        var version = Describe(path);
        if (previous is not null && previous.Source == version &&
            (version is not null || (string.IsNullOrWhiteSpace(path) && previous.Picture is null && previous.Fallback == fallback)))
            return previous;

        var palette = CoverPalette.TryRead(path);
        var picture = CoverArt.Read(path);
        // A failed read must be retried, even if the file's metadata did not change.
        return new(palette ?? CoverPalette.FromColor(fallback), picture)
        {
            Source = picture is null || palette is null ? null : version,
            Fallback = fallback
        };
    }

    private static Version? Describe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? new Version(file.FullName, file.Length, file.LastWriteTimeUtc) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>What the full-screen view takes from a cover: a soft wash of the picture itself and three lights.</summary>
internal sealed record CoverPalette(BitmapSource Wash, Color First, Color Second, Color Third)
{
    private const int Side = 64;

    internal static CoverPalette Read(string? path, Color fallback) => TryRead(path) ?? FromColor(fallback);

    internal static CoverPalette? TryRead(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var frame = new BitmapImage();
                frame.BeginInit();
                frame.CacheOption = BitmapCacheOption.OnLoad;
                frame.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                frame.DecodePixelWidth = Side;
                frame.DecodePixelHeight = Side;
                frame.StreamSource = stream;
                frame.EndInit();
                var bgr = new FormatConvertedBitmap(frame, PixelFormats.Bgr32, null, 0);
                var pixels = new byte[Side * Side * 4];
                bgr.CopyPixels(pixels, Side * 4, 0);
                return FromPixels(pixels);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException or OverflowException or InvalidOperationException)
            {
                // An unreadable cover simply lends no colours.
            }
        }
        return null;
    }

    /// <summary>No cover: a wash made from one colour, so the scene is never flat.</summary>
    internal static CoverPalette FromColor(Color color)
    {
        var (h, s, _) = ToHsv(color.R / 255d, color.G / 255d, color.B / 255d);
        var pixels = new byte[Side * Side * 4];
        for (var y = 0; y < Side; y++)
            for (var x = 0; x < Side; x++)
            {
                var c = FromHsv(h + 55d * x / Side - 25, Math.Min(1, s + .1), .25 + .5 * (1 - y / (double)Side));
                (pixels[(y * Side + x) * 4], pixels[(y * Side + x) * 4 + 1], pixels[(y * Side + x) * 4 + 2]) = (c.B, c.G, c.R);
            }
        return FromPixels(pixels);
    }

    internal static CoverPalette FromPixels(byte[] pixels)
    {
        var lights = PickLights(pixels);
        return new CoverPalette(MakeWash(pixels), lights[0], lights[1], lights[2]);
    }

    /// <summary>The three strongest hues that differ, or three greys for a cover that has none.</summary>
    private static Color[] PickLights(byte[] pixels)
    {
        const int hues = 36;
        var weight = new double[hues];
        var sum = new (double S, double V)[hues];
        double vivid = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var (h, s, v) = ToHsv(pixels[i + 2] / 255d, pixels[i + 1] / 255d, pixels[i] / 255d);
            var w = s * s * v; // a small vivid patch says more about a cover than a large dull one
            var hue = (int)(h / 360 * hues) % hues;
            weight[hue] += w;
            sum[hue] = (sum[hue].S + s * w, sum[hue].V + v * w);
            vivid += w;
        }
        if (vivid / (Side * Side) < .0025)
            return [Color.FromRgb(214, 220, 232), Color.FromRgb(150, 160, 182), Color.FromRgb(236, 232, 224)];

        var picks = new List<Color>();
        var total = vivid;
        double firstHue = 0;
        while (picks.Count < 3)
        {
            int best = 0;
            double bestWeight = -1;
            for (var i = 0; i < hues; i++)
            {
                var w = weight[(i + hues - 1) % hues] * .6 + weight[i] + weight[(i + 1) % hues] * .6;
                if (w > bestWeight) (best, bestWeight) = (i, w);
            }
            double hue, saturation;
            if (picks.Count > 0 && bestWeight < total * .035)
            {
                // One-colour cover: stay in its family rather than inventing a stranger.
                hue = firstHue + (picks.Count == 1 ? 26 : -24);
                saturation = .62;
            }
            else
            {
                hue = (best + .5) * 360 / hues;
                saturation = sum[best].S / Math.Max(1e-9, weight[best]);
            }
            if (picks.Count == 0) firstHue = hue;
            picks.Add(FromHsv(hue, Math.Clamp(saturation * 1.12, .42, .90), 1));
            for (var i = -3; i <= 3; i++) weight[(best + i + hues) % hues] = 0;
        }
        return [.. picks];
    }

    private static BitmapSource MakeWash(byte[] pixels)
    {
        var planes = new[] { new double[Side * Side], new double[Side * Side], new double[Side * Side] };
        // Averaging a cover dulls it. Give back what the blur takes, most to the palest covers.
        double mean = 0, chroma = 0;
        for (var i = 0; i < pixels.Length; i += 4)
            chroma += Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2])) - Math.Min(pixels[i], Math.Min(pixels[i + 1], pixels[i + 2]));
        var vivid = Math.Clamp(1.5 + (70 - chroma / (Side * Side)) / 45, 1.5, 2.9);
        for (var i = 0; i < Side * Side; i++)
        {
            double b = pixels[i * 4] / 255d, g = pixels[i * 4 + 1] / 255d, r = pixels[i * 4 + 2] / 255d;
            var grey = .2126 * r + .7152 * g + .0722 * b;
            mean += grey;
            planes[0][i] = grey + (b - grey) * vivid;
            planes[1][i] = grey + (g - grey) * vivid;
            planes[2][i] = grey + (r - grey) * vivid;
        }
        mean /= Side * Side;
        foreach (var plane in planes)
            for (var pass = 0; pass < 3; pass++) Blur(plane, 5);
        // A white sleeve and a black one should both leave room for light and for words.
        var exposure = Math.Clamp(.36 / Math.Max(mean, .02), .45, 2.1);
        var output = new byte[pixels.Length];
        for (var i = 0; i < Side * Side; i++)
        {
            for (var c = 0; c < 3; c++) output[i * 4 + c] = (byte)Math.Clamp(planes[c][i] * exposure * 255 + .5, 0, 255);
            output[i * 4 + 3] = 255;
        }
        var wash = BitmapSource.Create(Side, Side, 96, 96, PixelFormats.Bgr32, null, output, Side * 4);
        wash.Freeze();
        return wash;
    }

    private static void Blur(double[] plane, int radius)
    {
        var line = new double[Side];
        for (var axis = 0; axis < 2; axis++)
            for (var row = 0; row < Side; row++)
            {
                int At(int i) => axis == 0 ? row * Side + i : i * Side + row;
                for (var i = 0; i < Side; i++)
                {
                    double sum = 0;
                    for (var k = -radius; k <= radius; k++)
                    {
                        var j = Math.Abs(i + k);
                        sum += plane[At(j < Side ? j : 2 * Side - 2 - j)];
                    }
                    line[i] = sum / (2 * radius + 1);
                }
                for (var i = 0; i < Side; i++) plane[At(i)] = line[i];
            }
    }

    private static (double H, double S, double V) ToHsv(double r, double g, double b)
    {
        double max = Math.Max(r, Math.Max(g, b)), range = max - Math.Min(r, Math.Min(g, b));
        if (range <= 0) return (0, 0, max);
        var h = max == r ? (g - b) / range : max == g ? 2 + (b - r) / range : 4 + (r - g) / range;
        return ((h * 60 + 360) % 360, range / max, max);
    }

    private static Color FromHsv(double h, double s, double v)
    {
        h = (h % 360 + 360) % 360 / 60;
        byte Channel(double n)
        {
            var k = (n + h) % 6;
            return (byte)Math.Round(255 * (v - v * s * Math.Clamp(Math.Min(k, 4 - k), 0, 1)));
        }
        return Color.FromRgb(Channel(5), Channel(3), Channel(1));
    }
}
