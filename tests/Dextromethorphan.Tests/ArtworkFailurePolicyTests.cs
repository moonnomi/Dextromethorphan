using System.IO;
using Dextromethorphan.App.Diagnostics;
using Dextromethorphan.App.UI;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Infrastructure.Storage;

namespace Dextromethorphan.Tests;

public sealed class ArtworkFailurePolicyTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "Dextromethorphan.Tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void ResolutionStateDoesNotStoreNullAndEvictsMissingFiles()
    {
        Directory.CreateDirectory(_root);
        var artwork = Path.Combine(_root, "cover.jpg");
        File.WriteAllBytes(artwork, [1, 2, 3]);
        var state = new ArtworkResolutionState();

        state.Remember("missing-art.flac", null);

        Assert.Equal(0, state.Count);
        Assert.False(state.TryGet("missing-art.flac", out _));

        state.Remember("covered.flac", artwork);

        Assert.True(state.TryGet("covered.flac", out var cached));
        Assert.Equal(artwork, cached);

        File.Delete(artwork);

        Assert.False(state.TryGet("covered.flac", out _));
        Assert.Equal(0, state.Count);
    }

    [Fact]
    public void ClassifiesIoFailuresForRetryAndContentFailuresAsPermanent()
    {
        Assert.Equal(
            ArtworkFailureKind.Transient,
            ArtworkFailurePolicy.Classify(new IOException("offline")));
        Assert.Equal(
            ArtworkFailureKind.Transient,
            ArtworkFailurePolicy.Classify(new UnauthorizedAccessException("busy")));
        Assert.Equal(
            ArtworkFailureKind.Permanent,
            ArtworkFailurePolicy.Classify(new FileFormatException("corrupt")));
        Assert.Equal(
            ArtworkFailureKind.Permanent,
            ArtworkFailurePolicy.Classify(new NotSupportedException("codec")));
    }

    [Fact]
    public void RetryBackoffIsBoundedAndIncreasing()
    {
        var first = ArtworkFailurePolicy.RetryDelay(1);
        var second = ArtworkFailurePolicy.RetryDelay(2);
        var final = ArtworkFailurePolicy.RetryDelay(3);

        Assert.True(first < second);
        Assert.True(second < final);
        Assert.Equal(final, ArtworkFailurePolicy.RetryDelay(100));
        Assert.Equal(3, ArtworkFailurePolicy.MaximumAutomaticAttempts);
    }

    [Fact]
    public async Task PermanentFailureIsSuppressedWithoutAnotherDecode()
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "corrupt.png");
        await File.WriteAllBytesAsync(
            source,
            "not an image"u8.ToArray(),
            TestContext.Current.CancellationToken);
        using var service = CreateService();

        Assert.Null(await service.GetAsync(
            source,
            256,
            ArtworkRequestPriority.Visible,
            TestContext.Current.CancellationToken));
        var afterFirst = service.GetRuntimeMetrics();
        Assert.Equal(ArtworkFailureKind.Permanent, service.GetFailure(source, 256).Kind);

        Assert.Null(await service.GetAsync(
            source,
            256,
            ArtworkRequestPriority.Visible,
            TestContext.Current.CancellationToken));
        Assert.Equal(afterFirst.Decodes, service.GetRuntimeMetrics().Decodes);
    }

    [Fact]
    public async Task TransientMissingFileRecoversAfterRetryDelay()
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "arrives-later.png");
        using var service = CreateService();

        Assert.Null(await service.GetAsync(
            source,
            256,
            ArtworkRequestPriority.Visible,
            TestContext.Current.CancellationToken));
        var failure = service.GetFailure(source, 256);
        Assert.Equal(ArtworkFailureKind.Transient, failure.Kind);
        Assert.True(failure.RetryAfter > TimeSpan.Zero);

        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        await File.WriteAllBytesAsync(source, png, TestContext.Current.CancellationToken);
        await Task.Delay(
            failure.RetryAfter + TimeSpan.FromMilliseconds(75),
            TestContext.Current.CancellationToken);

        var recovered = await service.GetAsync(
            source,
            256,
            ArtworkRequestPriority.Visible,
            TestContext.Current.CancellationToken);
        Assert.NotNull(recovered);
        Assert.Equal(ArtworkFailureKind.None, service.GetFailure(source, 256).Kind);
    }

    [Fact]
    public async Task ExternalSourceVersionChangeBypassesStaleRamAndDiskVariants()
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "external-cover.png");
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        await File.WriteAllBytesAsync(source, png, TestContext.Current.CancellationToken);
        using var service = CreateService();

        var first = await service.GetAsync(
            source,
            256,
            ArtworkRequestPriority.Visible,
            TestContext.Current.CancellationToken);
        var firstDecodes = service.GetRuntimeMetrics().Decodes;
        File.SetLastWriteTimeUtc(source, File.GetLastWriteTimeUtc(source).AddSeconds(2));

        var changed = await service.GetAsync(
            source,
            256,
            ArtworkRequestPriority.Visible,
            TestContext.Current.CancellationToken);

        Assert.NotNull(first);
        Assert.NotNull(changed);
        Assert.NotSame(first, changed);
        Assert.True(service.GetRuntimeMetrics().Decodes > firstDecodes);
    }

    [Fact]
    public async Task FailureHistoryEvictsLeastRecentlyUsedAndPreservesRecentBackoff()
    {
        Directory.CreateDirectory(_root);
        using var service = CreateService();
        var token = TestContext.Current.CancellationToken;
        var retained = Path.Combine(_root, "recent-corrupt.png");
        await File.WriteAllTextAsync(retained, "not an image", token);
        Assert.Null(await service.GetAsync(retained, 256, ArtworkRequestPriority.Visible, token));

        string Missing(int index) => Path.Combine(_root, $"missing-{index}.png");
        for (var i = 0; i < ArtworkImageService.FailureHistoryLimit - 1; i++)
            Assert.Null(await service.GetAsync(Missing(i), 256, ArtworkRequestPriority.Visible, token));

        var decodes = service.GetRuntimeMetrics().Decodes;
        Assert.Null(await service.GetAsync(retained, 256, ArtworkRequestPriority.Visible, token));
        Assert.Equal(decodes, service.GetRuntimeMetrics().Decodes);
        var newest = Missing(ArtworkImageService.FailureHistoryLimit);
        Assert.Null(await service.GetAsync(newest, 256, ArtworkRequestPriority.Visible, token));

        Assert.Equal(ArtworkFailureKind.None, service.GetFailure(Missing(0), 256).Kind);
        Assert.Equal(ArtworkFailureKind.Transient, service.GetFailure(newest, 256).Kind);
        Assert.Equal(ArtworkFailureKind.Permanent, service.GetFailure(retained, 256).Kind);
        service.InvalidatePath(retained);
        Assert.Equal(ArtworkFailureKind.None, service.GetFailure(retained, 256).Kind);
    }

    [Fact]
    public async Task ACoverInMemoryIsAvailableAtOnceUntilItIsInvalidatedOrCleared()
    {
        var token = TestContext.Current.CancellationToken;
        using var service = CreateService();
        Directory.CreateDirectory(_root);
        var cover = Path.Combine(_root, "peek.png");
        await File.WriteAllBytesAsync(cover, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="), token);
        Assert.Null(service.PeekMemory(cover, 192));
        var loaded = await service.GetAsync(cover, 192, ArtworkRequestPriority.Visible, token);
        Assert.NotNull(loaded);
        Assert.Same(loaded, service.PeekMemory(cover, 192));
        Assert.Null(service.PeekMemory(cover, 640)); // another size is another bitmap
        service.InvalidatePath(cover);
        Assert.Null(service.PeekMemory(cover, 192));
        Assert.NotNull(await service.GetAsync(cover, 192, ArtworkRequestPriority.Visible, token));
        Assert.NotNull(service.PeekMemory(cover, 192));
        service.TrimMemoryCache(0);
        Assert.Null(service.PeekMemory(cover, 192));
        Assert.Null(service.PeekMemory("\0", 192));
    }

    private ArtworkImageService CreateService()
    {
        var diagnostics = new DeveloperDiagnostics();
        var updates = new ArtworkPropertyUpdateBatcher(update => update());
        var thumbnails = new PersistentArtworkThumbnailStore(new AppPaths(_root), diagnostics);
        return new ArtworkImageService(diagnostics, updates, thumbnails);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
