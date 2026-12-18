using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Dextromethorphan.App.Diagnostics;
using Dextromethorphan.App.UI;
using Dextromethorphan.App.UI.Views;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Core.Playback;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class UiPolishAndLayoutTests
{
    [Fact]
    public void QueueSummaryFormatterHandlesEmptyLinearShuffleUnknownRepeatAndStopModes()
    {
        Assert.Equal(
            "Empty",
            QueuePresentationController.FormatQueueSummary(0, 0, TimeSpan.Zero, 0, RepeatMode.Off, false, false, false));

        Assert.Equal(
            "1 track",
            QueuePresentationController.FormatQueueSummary(1, 0, TimeSpan.Zero, 0, RepeatMode.Off, false, false, false));

        Assert.Equal(
            "End of queue",
            QueuePresentationController.FormatQueueSummary(5, 0, TimeSpan.Zero, 0, RepeatMode.Off, false, false, false));

        Assert.Equal(
            "0 upcoming · stopping",
            QueuePresentationController.FormatQueueSummary(5, 0, TimeSpan.Zero, 0, RepeatMode.All, false, true, false));

        Assert.Equal(
            "Repeating current",
            QueuePresentationController.FormatQueueSummary(5, 0, TimeSpan.Zero, 0, RepeatMode.One, false, false, false));

        Assert.Equal(
            "Last in pass · loops",
            QueuePresentationController.FormatQueueSummary(5, 0, TimeSpan.Zero, 0, RepeatMode.All, false, false, false));

        Assert.Equal(
            "3 upcoming · 9:00",
            QueuePresentationController.FormatQueueSummary(4, 3, TimeSpan.FromMinutes(9), 0, RepeatMode.Off, false, false, false));

        Assert.Equal(
            "4 upcoming · 9:00+",
            QueuePresentationController.FormatQueueSummary(5, 4, TimeSpan.FromMinutes(9), 1, RepeatMode.Off, false, false, false));

        Assert.Equal(
            "4 upcoming · 1:05:30 · shuffled",
            QueuePresentationController.FormatQueueSummary(6, 4, new TimeSpan(1, 5, 30), 0, RepeatMode.Off, true, false, false));

        Assert.Equal(
            "2 upcoming · 6:00 · stops after",
            QueuePresentationController.FormatQueueSummary(3, 2, TimeSpan.FromMinutes(6), 0, RepeatMode.Off, false, false, true));
    }

    [Fact]
    public void QueueControllerTracksIncrementalDurationAndOffscreenStateAccurately()
    {
        var queue = new PlaybackQueue();
        using var cts = new CancellationTokenSource();
        using var artworkUpdates = new ArtworkPropertyUpdateBatcher(action => action());
        using var controller = new QueuePresentationController(
            queue,
            new ArtworkResolutionState(),
            _ => null,
            (_, _) => Task.FromResult<string?>(null),
            artworkUpdates,
            new NullLog(),
            cts.Token);

        queue.QueueChanged += (_, args) => controller.Reconcile(args);

        var tracks = Enumerable.Range(1, 10)
            .Select(i => MakeTrack(
                i,
                $"C:\\music\\t{i:D2}.flac",
                i == 5 ? TimeSpan.Zero : TimeSpan.FromSeconds(60 + i * 10)))
            .ToArray();

        queue.Replace(tracks, 0);
        AssertMetricsMatchGroundTruth(queue, controller);

        // Sequential +1 advances stay O(1) and exact.
        for (var step = 0; step < 6; step++)
        {
            queue.Advance();
            AssertMetricsMatchGroundTruth(queue, controller);
        }

        // Step back -1 stays exact.
        queue.Previous();
        AssertMetricsMatchGroundTruth(queue, controller);

        // Shuffle mode forward advances and append stay exact.
        queue.Shuffle = true;
        AssertMetricsMatchGroundTruth(queue, controller);
        queue.Advance();
        AssertMetricsMatchGroundTruth(queue, controller);

        queue.Shuffle = false;
        AssertMetricsMatchGroundTruth(queue, controller);
        queue.Add([MakeTrack(99, "C:\\music\\t99.flac", TimeSpan.FromMinutes(2))]);
        AssertMetricsMatchGroundTruth(queue, controller);

        // Viewport tracking drives IsCurrentEntryOffscreen cleanly without touching scroll position.
        queue.Select(queue.Items[0].Id);
        controller.SetPanelExpanded(true);
        controller.SetVisibleRange(0, 4);
        Assert.False(controller.IsCurrentEntryOffscreen);

        controller.SetVisibleRange(3, 8);
        Assert.True(controller.IsCurrentEntryOffscreen);

        controller.SetPanelExpanded(false);
        Assert.False(controller.IsCurrentEntryOffscreen);
    }

    [Fact]
    public void SemanticQueueScrimAndLyricBrushesMaterializeAcrossAllThemesAndHighContrast()
    {
        var resources = new ResourceDictionary();
        var theme = new ResourceDictionary
        {
            ["NowPlayingScrimBrush"] = new LinearGradientBrush(),
            ["PlayerGradient"] = new LinearGradientBrush(),
            ["AccentGradient"] = new LinearGradientBrush()
        };
        resources.MergedDictionaries.Add(theme);

        string[] expectedBrushes =
        [
            "QueueHoverBrush",
            "QueueSelectionBrush",
            "QueueSelectionBorderBrush",
            "QueueSelectionForegroundBrush",
            "QueuePlayingBackgroundBrush",
            "QueueNextBackgroundBrush",
            "QueueNextBorderBrush",
            "QueueErrorBorderBrush",
            "QueueErrorTextBrush",
            "ArtworkPlaceholderBrush",
            "LyricsInactiveBrush"
        ];

        foreach (var themeName in new[] { "Dark", "Light", "Amoled" })
        {
            var palette = ThemeManager.Apply(resources, new ThemeConfiguration(themeName, "#8290FF", "Segoe UI", 14));
            foreach (var key in expectedBrushes)
                Assert.IsType<SolidColorBrush>(resources[key]);

            var errorColor = Assert.IsType<SolidColorBrush>(resources["QueueErrorTextBrush"]).Color;
            Assert.True(
                ThemeManager.ContrastRatio(errorColor, palette.Surface) >= 4.5,
                $"Error text contrast too low for {themeName}");
            Assert.IsType<LinearGradientBrush>(theme["NowPlayingScrimBrush"]);
        }

        var hc = new HighContrastThemePalette(
            Window: Colors.Black,
            WindowText: Colors.White,
            Highlight: Color.FromRgb(0, 235, 255),
            HighlightText: Colors.Black,
            GrayText: Color.FromRgb(180, 180, 180));
        ThemeManager.ApplyHighContrast(resources, hc, "Segoe UI", 16);

        Assert.Equal(hc.Highlight, Assert.IsType<SolidColorBrush>(resources["QueueSelectionBrush"]).Color);
        Assert.Equal(hc.HighlightText, Assert.IsType<SolidColorBrush>(resources["QueueSelectionForegroundBrush"]).Color);
        Assert.Equal(hc.Window, Assert.IsType<SolidColorBrush>(resources["QueuePlayingBackgroundBrush"]).Color);
        Assert.Equal(hc.WindowText, Assert.IsType<SolidColorBrush>(resources["QueueErrorTextBrush"]).Color);
        Assert.Equal(hc.Window, Assert.IsType<SolidColorBrush>(theme["NowPlayingScrimBrush"]).Color);
    }

    [Fact]
    public void NowPlayingLayoutMetricsScaleArtworkProportionallyAndSwitchToCompactStrip()
    {
        var desktop = NowPlayingLayoutMetrics.Compute(1280, 820, showArtwork: true, showInspector: true);
        Assert.True(desktop.ShowHeroArtwork);
        Assert.False(desktop.IsCompactStripActive);
        Assert.True(desktop.ShowInspector);
        Assert.InRange(desktop.ArtworkSize, 320, 470);

        var laptop = NowPlayingLayoutMetrics.Compute(880, 620, showArtwork: true, showInspector: true);
        Assert.True(laptop.ShowHeroArtwork);
        Assert.InRange(laptop.ArtworkSize, 200, desktop.ArtworkSize);

        var compactNarrow = NowPlayingLayoutMetrics.Compute(740, 620, showArtwork: true, showInspector: true);
        Assert.False(compactNarrow.ShowHeroArtwork);
        Assert.True(compactNarrow.ShowCompactStrip);
        Assert.True(compactNarrow.IsCompactStripActive);
        Assert.True(compactNarrow.ShowInspector);

        var compactShort = NowPlayingLayoutMetrics.Compute(1000, 340, showArtwork: true, showInspector: true);
        Assert.True(compactShort.IsCompactStripActive);

        var soloArt = NowPlayingLayoutMetrics.Compute(640, 620, showArtwork: true, showInspector: false);
        Assert.True(soloArt.ShowHeroArtwork);
        Assert.False(soloArt.ShowInspector);
        Assert.InRange(soloArt.ArtworkSize, 300, 520);
    }

    [Fact]
    public async Task LyricsFrostKeepsArtworkRevealUnderItsTintAndRespectsOpaquePolicy()
    {
        var error = await RunOnStaAsync(() =>
        {
            var view = new NowPlayingView();
            view.Resources[GlassMaterials.OpticsProfile] = new TransportOpticalProfile(Colors.Black, Colors.Black);
            void Bind(bool enabled, bool safe)
            {
                view.DataContext = new { IsSafeMode = safe, SettingsWorkspace = new { GlassEnabled = enabled }, LyricsBlurStrength = 8d };
                view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.DataBind);
            }
            Bind(true, false);
            var atmosphere = Assert.IsType<Viewbox>(view.FindName("LyricsAtmosphere"));
            var cover = Assert.IsType<Image>(view.FindName("LyricsFrostSource"));
            var field = Assert.IsType<Grid>(atmosphere.Child);
            Assert.Equal(Visibility.Visible, atmosphere.Visibility);
            Assert.InRange(AsyncArtwork.GetDecodePixelWidth(cover), 32, 96);
            Assert.IsType<BitmapCache>(field.CacheMode);
            Assert.InRange(field.Width, 32, 96);
            Assert.Equal(field.Width, field.Height);
            Assert.Equal(8, Assert.IsType<System.Windows.Media.Effects.BlurEffect>(cover.Effect).Radius);
            // AsyncArtwork owns Image.Opacity. Its completed reveal must not bypass the wash.
            cover.SetCurrentValue(UIElement.OpacityProperty, 1d);
            Assert.InRange(atmosphere.Opacity, .1, .5);
            Assert.False(atmosphere.IsAncestorOf(view.LyricsListControl));
            Assert.Equal(0, ScrollTail.GetInset(view.LyricsListControl));

            Bind(false, false);
            Assert.Equal(Visibility.Collapsed, atmosphere.Visibility);
            Bind(true, true);
            Assert.Equal(Visibility.Collapsed, atmosphere.Visibility);
            Bind(true, false);
            view.Resources[GlassMaterials.OpticsProfile] = null;
            Assert.Equal(Visibility.Collapsed, atmosphere.Visibility);
        });
        Assert.Null(error);
    }

    [Fact]
    public async Task NowPlayingViewTransitionPreservesMountedLyricsListAndScrollViewer()
    {
        var error = await RunOnStaAsync(() =>
        {
            EnsureAppResourcesForControlInstantiation();

            var view = new NowPlayingView
            {
                Width = 1120,
                Height = 720
            };

            var host = new Border
            {
                Width = 1120,
                Height = 720,
                Child = view
            };
            host.Measure(new Size(1120, 720));
            host.Arrange(new Rect(0, 0, 1120, 720));
            view.ApplySizeForLayoutTest(1120, 720);

            Assert.False(view.IsCompactStripActive);
            Assert.True(view.CurrentArtworkSize >= 260);
            var mountedLyrics = view.LyricsListControl;

            view.ApplySizeForLayoutTest(640, 580);
            host.Measure(new Size(640, 580));
            host.Arrange(new Rect(0, 0, 640, 580));

            Assert.True(view.IsCompactStripActive);
            Assert.Same(mountedLyrics, view.LyricsListControl);

            view.ApplySizeForLayoutTest(1120, 720);
            Assert.False(view.IsCompactStripActive);
            Assert.Same(mountedLyrics, view.LyricsListControl);
        });

        Assert.Null(error);
    }

    [Fact]
    public async Task PlaybackStateGlyphAndConvertersDistinguishPlayingPausedInactiveAndReducedMotion()
    {
        var converter = new PlaybackGlyphStateConverter();
        var visibilityConverter = new InactiveGlyphToVisibilityConverter();

        Assert.Equal(
            PlaybackGlyphState.Playing,
            converter.Convert([true, true, false], typeof(PlaybackGlyphState), null!, CultureInfo.InvariantCulture));
        Assert.Equal(
            PlaybackGlyphState.Paused,
            converter.Convert([true, false, true], typeof(PlaybackGlyphState), null!, CultureInfo.InvariantCulture));
        Assert.Equal(
            PlaybackGlyphState.Inactive,
            converter.Convert([false, true, false], typeof(PlaybackGlyphState), null!, CultureInfo.InvariantCulture));
        Assert.Equal(
            PlaybackGlyphState.Paused,
            converter.Convert(["C:\\m\\a.flac", "c:\\m\\A.flac", false, true], typeof(PlaybackGlyphState), null!, CultureInfo.InvariantCulture));
        Assert.Equal(
            PlaybackGlyphState.Inactive,
            converter.Convert(["C:\\m\\a.flac", DependencyProperty.UnsetValue, true, false], typeof(PlaybackGlyphState), null!, CultureInfo.InvariantCulture));

        Assert.Equal(Visibility.Visible, visibilityConverter.Convert(PlaybackGlyphState.Inactive, typeof(Visibility), null, CultureInfo.InvariantCulture));
        Assert.Equal(Visibility.Collapsed, visibilityConverter.Convert(PlaybackGlyphState.Playing, typeof(Visibility), null, CultureInfo.InvariantCulture));

        var error = await RunOnStaAsync(() =>
        {
            var glyph = new PlaybackStateGlyph
            {
                AnimationsEnabled = false,
                State = PlaybackGlyphState.Playing
            };
            Assert.Equal(PlaybackGlyphState.Playing, glyph.State);
            glyph.Measure(new Size(14, 14));
            glyph.Arrange(new Rect(0, 0, 14, 14));
            glyph.State = PlaybackGlyphState.Paused;
            Assert.Equal(PlaybackGlyphState.Paused, glyph.State);
            glyph.State = PlaybackGlyphState.Inactive;
            Assert.Equal(PlaybackGlyphState.Inactive, glyph.State);
        });
        Assert.Null(error);
    }

    [Fact]
    public void SeekFeedbackFormatterIncludesActiveChapterAndNearbyNamedBookmarkCue()
    {
        var duration = TimeSpan.FromMinutes(10);
        AudioChapter[] chapters =
        [
            new AudioChapter("Opening Overture", TimeSpan.Zero, TimeSpan.FromMinutes(3)),
            new AudioChapter("Movement II", TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(7)),
            new AudioChapter("Finale", TimeSpan.FromMinutes(7), duration)
        ];
        PlaybackBookmark[] bookmarks =
        [
            new PlaybackBookmark(1, 1, "Guitar Solo", TimeSpan.FromSeconds(210), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
        ];

        // Plain track without chapters or bookmarks returns plain timestamp.
        Assert.Equal(
            "1:23 · right-click for bookmarks and playback options",
            SeekFeedbackFormatter.FormatHoverTooltip(TimeSpan.FromSeconds(83), duration, null, null));

        // Chapter only.
        Assert.Equal(
            "4:05 · Movement II · right-click for bookmarks and playback options",
            SeekFeedbackFormatter.FormatHoverTooltip(TimeSpan.FromSeconds(245), duration, chapters, bookmarks));

        // Nearby bookmark + active chapter.
        Assert.Equal(
            "3:31 · Movement II · Bookmark: Guitar Solo",
            SeekFeedbackFormatter.FormatAutomationStatus(TimeSpan.FromSeconds(211), duration, chapters, bookmarks));
    }

    private static void AssertMetricsMatchGroundTruth(
        PlaybackQueue queue,
        QueuePresentationController controller)
    {
        Assert.Equal(queue.UpcomingCount, controller.RemainingUpcomingCount);

        var expectedDuration = TimeSpan.Zero;
        var expectedUnknown = 0;
        var upcomingEntries = queue.Shuffle
            ? queue.PlaybackOrder.Where(entry => entry.Id != queue.CurrentEntryId)
            : queue.Items.Skip(queue.CurrentIndex < 0 ? 0 : queue.CurrentIndex + 1);

        foreach (var entry in upcomingEntries)
        {
            if (entry.Track.Duration > TimeSpan.Zero)
                expectedDuration += entry.Track.Duration;
            else
                expectedUnknown++;
        }

        Assert.Equal(expectedDuration, controller.RemainingKnownDuration);
        Assert.Equal(expectedUnknown, controller.UnknownUpcomingDurationCount);
    }

    private static Track MakeTrack(int id, string path, TimeSpan duration) => new()
    {
        Id = id,
        Path = path,
        Title = $"Track {id}",
        Artist = "Artist",
        Album = "Album",
        Genre = "Genre",
        Year = 2026,
        DiscNumber = 1,
        TrackNumber = id,
        Duration = duration,
        SampleRate = 44100,
        BitsPerSample = 16,
        Channels = 2,
        Bitrate = 1000,
        Codec = "FLAC",
        FileSize = 1024,
        AddedAt = DateTimeOffset.UtcNow
    };

    private static void EnsureAppResourcesForControlInstantiation()
    {
        // NowPlayingView merges Theme.xaml + converters directly into its local Resources
        // when Application.Current is null, avoiding creating a conflicting WPF Application
        // instance across tests in the same AppDomain.
    }

    private static async Task<Exception?> RunOnStaAsync(Action action)
    {
        var completion = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                completion.SetResult(null);
            }
            catch (Exception exception)
            {
                completion.SetResult(exception);
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return await completion.Task.WaitAsync(
            TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken);
    }

    private sealed class NullLog : IApplicationLog
    {
        public void Write(
            ApplicationLogLevel level,
            string category,
            string message,
            IReadOnlyDictionary<string, object?>? properties = null,
            Exception? exception = null)
        {
        }

        public Task CompleteAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
