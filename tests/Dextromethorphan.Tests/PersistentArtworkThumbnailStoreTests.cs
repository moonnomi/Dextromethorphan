using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Dextromethorphan.App.Diagnostics;
using Dextromethorphan.App.UI;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Infrastructure.Storage;

namespace Dextromethorphan.Tests;

public sealed class PersistentArtworkThumbnailStoreTests
{
    [Theory]
    [InlineData(32, 64)]
    [InlineData(64, 64)]
    [InlineData(65, 192)]
    [InlineData(96, 192)]
    [InlineData(192, 192)]
    [InlineData(193, 256)]
    [InlineData(256, 256)]
    [InlineData(257, 640)]
    [InlineData(640, 640)]
    [InlineData(641, 1024)]
    [InlineData(900, 1024)]
    [InlineData(1200, 1024)]
    public void RequestedWidthsMapToStableVariants(int requestedWidth, int expectedWidth)
    {
        Assert.Equal(expectedWidth, ArtworkThumbnailVariant.ForRequestedWidth(requestedWidth).PixelWidth);
    }

    [Fact]
    public void EachVariantIsGeneratedOnceAndNextProcessUsesPersistentFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "Dextromethorphan.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var source = Path.Combine(root, "source.png");
            Directory.CreateDirectory(root);
            WriteSourceArtwork(source);
            var paths = new AppPaths(root);

            var firstProcess = new PersistentArtworkThumbnailStore(paths, new DeveloperDiagnostics());
            var first = firstProcess.GetOrCreate(source, 64, TestContext.Current.CancellationToken);

            Assert.NotNull(first);
            Assert.False(first.Value.PersistentCacheHit);
            Assert.Equal(64, first.Value.Variant.PixelWidth);
            Assert.NotNull(firstProcess.GetOrCreate(source, 96, TestContext.Current.CancellationToken));
            Assert.NotNull(firstProcess.GetOrCreate(source, 256, TestContext.Current.CancellationToken));
            Assert.NotNull(firstProcess.GetOrCreate(source, 640, TestContext.Current.CancellationToken));
            Assert.NotNull(firstProcess.GetOrCreate(source, 900, TestContext.Current.CancellationToken));

            var thumbnails = Directory.EnumerateFiles(
                Path.Combine(paths.ArtworkCache, "thumbnails"),
                "*.png",
                SearchOption.TopDirectoryOnly).ToArray();
            Assert.Equal(5, thumbnails.Length);
            Assert.Equal([64, 192, 256, 640, 1024], thumbnails.Select(ReadPixelWidth).Order().ToArray());

            var generated = firstProcess.GetMetrics();
            Assert.Equal(5, generated.SourceDecodes);
            Assert.Equal(5, generated.VariantsGenerated);
            Assert.Equal(0, generated.Failures);

            var nextProcess = new PersistentArtworkThumbnailStore(paths, new DeveloperDiagnostics());
            var reused = nextProcess.GetOrCreate(source, 900, TestContext.Current.CancellationToken);

            Assert.NotNull(reused);
            Assert.True(reused.Value.PersistentCacheHit);
            Assert.Equal(1024, reused.Value.Variant.PixelWidth);
            var warm = nextProcess.GetMetrics();
            Assert.Equal(1, warm.Hits);
            Assert.Equal(0, warm.SourceDecodes);
            Assert.Equal(0, warm.VariantsGenerated);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task WorkerUsesCurrentSourceAfterInvalidationAndKeepsWarmDecode()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "Dextromethorphan.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "source.png");
            WriteSourceArtwork(source);
            var diagnostics = new DeveloperDiagnostics();
            using var updates = new ArtworkPropertyUpdateBatcher(static action => action());
            using var images = new ArtworkImageService(diagnostics, updates,
                new PersistentArtworkThumbnailStore(new AppPaths(root), diagnostics));

            var first = await images.GetAsync(source, 64, ArtworkRequestPriority.Visible, token);
            Assert.NotNull(first);
            Assert.True(first.IsFrozen);
            Assert.Same(first, await images.GetAsync(source, 64, ArtworkRequestPriority.Immediate, token));
            var warm = images.GetRuntimeMetrics();
            Assert.Equal(2, warm.SourceProbes);
            Assert.Equal(1, warm.Decodes);

            WriteSourceArtwork(source, blue: 0x12);
            File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddSeconds(5));
            images.InvalidatePath(source);
            var replacement = await images.GetAsync(source, 64, ArtworkRequestPriority.Visible, token);
            Assert.NotNull(replacement);
            Assert.NotSame(first, replacement);
            Assert.Equal(2, images.GetRuntimeMetrics().Decodes);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void CacheHitWithinThrottleWindowDoesNotRewriteTimestamp()
    {
        var root = Path.Combine(Path.GetTempPath(), "Dextromethorphan.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var source = Path.Combine(root, "source.png");
            WriteSourceArtwork(source);
            var paths = new AppPaths(root);
            var store = new PersistentArtworkThumbnailStore(paths, new DeveloperDiagnostics());

            var created = store.GetOrCreate(source, 64, TestContext.Current.CancellationToken);
            Assert.NotNull(created);
            var thumbPath = created.Value.Path;
            var recentStamp = DateTime.UtcNow.AddMinutes(-2);
            File.SetLastWriteTimeUtc(thumbPath, recentStamp);
            var recordedRecent = File.GetLastWriteTimeUtc(thumbPath);

            var recentHit = store.GetOrCreate(source, 64, TestContext.Current.CancellationToken);
            Assert.NotNull(recentHit);
            Assert.True(recentHit.Value.PersistentCacheHit);
            Assert.Equal(recordedRecent, File.GetLastWriteTimeUtc(thumbPath));

            var staleStamp = DateTime.UtcNow.AddMinutes(-30);
            File.SetLastWriteTimeUtc(thumbPath, staleStamp);
            var staleHit = store.GetOrCreate(source, 64, TestContext.Current.CancellationToken);
            Assert.NotNull(staleHit);
            Assert.True(staleHit.Value.PersistentCacheHit);
            Assert.True(File.GetLastWriteTimeUtc(thumbPath) > staleStamp.AddMinutes(10));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void WriteSourceArtwork(string path, byte blue = 0xCA)
    {
        const int width = 1200;
        const int height = 800;
        const int bytesPerPixel = 4;
        var pixels = new byte[width * height * bytesPerPixel];
        for (var index = 0; index < pixels.Length; index += bytesPerPixel)
        {
            pixels[index] = blue;
            pixels[index + 1] = 0x57;
            pixels[index + 2] = 0x2A;
            pixels[index + 3] = 0xFF;
        }

        var bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        bitmap.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * bytesPerPixel, 0);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static int ReadPixelWidth(string path)
    {
        using var stream = File.OpenRead(path);
        return BitmapFrame.Create(
            stream,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad).PixelWidth;
    }
}
