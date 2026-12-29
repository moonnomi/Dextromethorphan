using System.IO;
using System.Windows.Media;
using Dextromethorphan.App.UI.Focus;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Settings;
using Dextromethorphan.Infrastructure.Storage;
using Dextromethorphan.Infrastructure.Audio;
using NAudio.Wave;
using Xunit;

namespace Dextromethorphan.Tests;

public sealed class FocusViewTests
{
    private const int Rate = 44_100;

    private static MusicPulse.SampleSource Tone(double frequency, double amplitude, int rate = Rate) => destination =>
    {
        for (var i = 0; i < destination.Length; i++)
            destination[i] = (float)(amplitude * Math.Sin(2 * Math.PI * frequency * i / rate));
        return rate;
    };

    private static MusicPulse Listen(MusicPulse.SampleSource source, double seconds, int framesPerSecond = 60)
    {
        var pulse = new MusicPulse();
        for (var i = 0; i < seconds * framesPerSecond; i++) pulse.Update(source, 1d / framesPerSecond);
        return pulse;
    }

    private static int Loudest(MusicPulse pulse) => Array.IndexOf(pulse.Bands, pulse.Bands.Max());

    [Fact]
    public void NeighbouringBassNotesLightDifferentBands()
    {
        // The old analyser could not separate these: several of its lowest bands read the same bin.
        int low = Loudest(Listen(Tone(55, .5), 1)), high = Loudest(Listen(Tone(82, .5), 1)), treble = Loudest(Listen(Tone(6000, .5), 1));
        Assert.InRange(low, 1, 8);
        Assert.True(high > low);
        Assert.InRange(treble, 48, 58);
    }

    [Theory]
    [InlineData(Rate)]
    [InlineData(192_000)]
    public void QuietAndHighResolutionMusicStillFillsTheRange(int rate)
    {
        var quiet = Listen(Tone(440, .02, rate), 6);
        // 28 dB softer, yet it moves the ribbons just as far.
        Assert.InRange(quiet.Bands.Max() / Listen(Tone(440, .5, rate), 6).Bands.Max(), .9, 1.1);
        Assert.InRange(Loudest(quiet), 24, 29);
    }

    [Fact]
    public void SilenceSettlesToRestAndIsNeverAmplified()
    {
        var pulse = Listen(Tone(100, .5), 1);
        Assert.True(pulse.Bass > .1);
        for (var i = 0; i < 180; i++) pulse.Update(_ => 0, 1 / 60d);
        Assert.All(pulse.Bands, band => Assert.InRange(band, 0, .001));
        Assert.All(Listen(destination => { destination.Clear(); return Rate; }, 4).Bands, band => Assert.Equal(0, band, 6));
    }

    [Fact]
    public void MovesTheSameAtAnyFrameRate()
    {
        var slow = Listen(Tone(220, .5), .25, 30);
        var fast = Listen(Tone(220, .5), .25, 144);
        Assert.InRange(fast.Bands.Max() / slow.Bands.Max(), .9, 1.1);
        Assert.InRange(fast.Level / slow.Level, .8, 1.25);
    }

    [Fact]
    public void AudibleSamplesTrailTheDeviceBufferInOrder()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1);
        var frames = Rate / 2;
        var bytes = new byte[frames * 4];
        for (var i = 0; i < frames; i++) BitConverter.GetBytes((float)i).CopyTo(bytes, i * 4);
        var tap = new AudioVisualizationTapWaveProvider(new BufferedSource(format, bytes)) { OutputLatency = .1 };
        var heard = new float[512];
        Assert.False(tap.TryCopyAudible(heard)); // switched off costs and returns nothing
        tap.Enabled = true;
        tap.Read(new byte[bytes.Length], 0, bytes.Length);
        Assert.True(tap.TryCopyAudible(heard));
        for (var i = 1; i < heard.Length; i++) Assert.Equal(heard[i - 1] + 1, heard[i]);
        // About 100 ms short of the newest sample; the rest of the time belongs to this test's own pace.
        Assert.InRange(heard[^1], frames - Rate * .1 - 2, frames - 1);
    }

    [Fact]
    public void PaletteKeepsTheCoversOwnColours()
    {
        var pixels = new byte[64 * 64 * 4];
        for (var i = 0; i < 64 * 64; i++)
            (pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2]) = i % 64 < 40 ? ((byte)20, (byte)30, (byte)220) : ((byte)210, (byte)60, (byte)20);
        var palette = CoverPalette.FromPixels(pixels);
        Assert.True(palette.First.R > palette.First.B + 80, palette.First.ToString());
        Assert.True(palette.Second.B > palette.Second.R + 80, palette.Second.ToString());
    }

    [Fact]
    public void ColourlessCoversStayColourlessAndWhiteOnesLeaveRoomForWords()
    {
        var white = Enumerable.Repeat((byte)250, 64 * 64 * 4).ToArray();
        var palette = CoverPalette.FromPixels(white);
        foreach (var light in new[] { palette.First, palette.Second, palette.Third })
            Assert.True(Math.Max(light.R, Math.Max(light.G, light.B)) - Math.Min(light.R, Math.Min(light.G, light.B)) < 40);
        var wash = new byte[64 * 64 * 4];
        palette.Wash.CopyPixels(wash, 64 * 4, 0);
        Assert.InRange(wash[0], 0, 125);
        Assert.Null(Record.Exception(() => CoverPalette.Read(Path.Combine(Path.GetTempPath(), "no-such-cover.jpg"), Colors.Orange)));
    }

    [Theory]
    [InlineData("But my love, all mine", "But |my |love, |all |mine")]
    [InlineData("いつも、ずっと", "い|つ|も、|ずっ|と")]
    [InlineData("「声」 yeah", "「声」 |yeah")]
    [InlineData("שלום עולם", "שלום עולם")]
    [InlineData("♪", "♪")]
    public void WordsSplitWhereALineMayBreak(string text, string expected)
    {
        var pieces = LivingLyrics.SplitWords(text);
        Assert.Equal(expected, string.Join('|', pieces));
        Assert.Equal(text, string.Concat(pieces));
    }

    [Theory]
    [InlineData("[au: instrumental]", true)]
    [InlineData("[Chorus]", false)]
    [InlineData("[Verse 1: Mitski]", false)]
    [InlineData("But my love", false)]
    public void TagsAreNotLyrics(string text, bool label) => Assert.Equal(label, FocusWindow.IsLabel(text));

    [Theory]
    [InlineData(1536, 864)]
    [InlineData(1920, 1080)]
    [InlineData(3840, 2160)]
    [InlineData(1080, 1920)]
    public void BackdropStaysSmallEnoughForDriversToReuse(double width, double height)
    {
        var scale = FocusBackdrop.PictureScale(width, height);
        Assert.InRange(Math.Ceiling(width * scale) * Math.Ceiling(height * scale) * 4, 900_000, 1 << 20);
        Assert.Equal(1, FocusBackdrop.PictureScale(320, 200)); // never enlarged
    }

    [Fact]
    public void EveryStyleHasAShaderAndAButton()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !Directory.Exists(Path.Combine(folder.FullName, "src", "Dextromethorphan.App"))) folder = folder.Parent;
        var focus = Path.Combine(folder!.FullName, "src", "Dextromethorphan.App", "UI", "Focus");
        var markup = File.ReadAllText(Path.Combine(focus, "FocusWindow.xaml"));
        foreach (var style in Enum.GetValues<FocusVisualizer>())
        {
            var shader = File.ReadAllBytes(Path.Combine(focus, $"Focus{style}.ps"));
            Assert.Equal([0x00, 0x03, 0xFF, 0xFF], shader[..4]); // ps_3_0
            Assert.Contains($"{{x:Static models:FocusVisualizer.{style}}}", markup);
        }
    }

    [Fact]
    public async Task ChosenStyleSurvivesARestartAndNonsenseFallsBack()
    {
        var root = Directory.CreateTempSubdirectory("focus-style-");
        try
        {
            var token = TestContext.Current.CancellationToken;
            var service = new JsonSettingsService(new AppPaths(root.FullName));
            await service.InitializeAsync(token);
            Assert.Equal(FocusVisualizer.Ribbons, service.Current.FocusVisualizer);
            await service.UpdateAsync(settings => settings.FocusVisualizer = FocusVisualizer.Particles, token);
            var again = new JsonSettingsService(new AppPaths(root.FullName));
            await again.InitializeAsync(token);
            Assert.Equal(FocusVisualizer.Particles, again.Current.FocusVisualizer);
            await again.ResetAsync(SettingsResetScope.Appearance, token);
            Assert.Equal(FocusVisualizer.Ribbons, again.Current.FocusVisualizer);
            await again.UpdateAsync(settings => settings.FocusVisualizer = (FocusVisualizer)42, token);
            var last = new JsonSettingsService(new AppPaths(root.FullName));
            await last.InitializeAsync(token);
            Assert.Equal(FocusVisualizer.Ribbons, last.Current.FocusVisualizer);
        }
        finally { root.Delete(true); }
    }

    private sealed class BufferedSource(WaveFormat format, byte[] bytes) : IWaveProvider
    {
        private int _position;
        public WaveFormat WaveFormat { get; } = format;
        public int Read(byte[] buffer, int offset, int count)
        {
            count = Math.Min(count, bytes.Length - _position);
            Array.Copy(bytes, _position, buffer, offset, count);
            _position += count;
            return count;
        }
    }
}
