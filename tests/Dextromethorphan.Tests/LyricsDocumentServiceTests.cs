using System.Text;
using Dextromethorphan.App.Lyrics;
using Dextromethorphan.Core.Lyrics;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Settings;
using Dextromethorphan.Infrastructure.Storage;

namespace Dextromethorphan.Tests;

public sealed class LyricsDocumentServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Dextromethorphan.Lyrics", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ExactSidecarWinsBeforeVariantsAndEmbeddedLyrics()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var media = Path.Combine(_root, "song.flac");
        await File.WriteAllBytesAsync(media, [], cancellationToken);
        await File.WriteAllTextAsync(Path.ChangeExtension(media, ".lrc"), "[00:01]exact", cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(_root, "song.ja.lrc"), "[00:01]variant", cancellationToken);
        var service = await CreateServiceAsync(cancellationToken);

        var documents = await service.DiscoverAsync(TrackAt(media) with { Lyrics = "embedded" }, cancellationToken);

        Assert.Equal("[00:01]exact", documents[0].Content);
        Assert.Contains(documents, document => document.Content == "[00:01]variant");
        Assert.Contains(documents, document => document.Kind == LyricsSourceKind.Embedded);
    }

    [Fact]
    public async Task SelectedAlternatePersistsAndMovesToFirstPriority()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var media = Path.Combine(_root, "song.flac");
        await File.WriteAllBytesAsync(media, [], cancellationToken);
        var alternate = Path.Combine(_root, "alternate.lrc");
        await File.WriteAllTextAsync(alternate, "alternate", cancellationToken);
        var service = await CreateServiceAsync(cancellationToken);
        await service.ChooseAsync(TrackAt(media), alternate, cancellationToken);

        var documents = await service.DiscoverAsync(TrackAt(media), cancellationToken);

        Assert.Equal(Path.GetFullPath(alternate), documents[0].FilePath);
    }

    [Fact]
    public async Task SaveAndRemoveOnlyOperateOnSidecar()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var media = Path.Combine(_root, "song.flac");
        await File.WriteAllBytesAsync(media, [1, 2, 3], cancellationToken);
        var service = await CreateServiceAsync(cancellationToken);
        var track = TrackAt(media);

        var document = await service.SaveAsync(track, "[00:01]hello", null, cancellationToken);
        Assert.True(File.Exists(document.FilePath));
        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(media, cancellationToken));

        await service.RemoveAsync(track, document, cancellationToken);
        Assert.False(File.Exists(document.FilePath));
        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(media, cancellationToken));
    }

    [Fact]
    public async Task Utf8SidecarAtLimitRoundTripsAndOversizedEditLeavesItUntouched()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var media = Path.Combine(_root, "song.flac");
        var track = TrackAt(media);
        var service = await CreateServiceAsync(ct);
        var limit = LrcParser.MaximumContentLength;
        var atLimit = new string('\u65E5', limit / 3) + new string('x', limit % 3);
        var saved = await service.SaveAsync(track, atLimit, null, ct);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.SaveAsync(track, atLimit + "x", saved, ct));

        var selected = await service.LoadPreferredAsync(track, ct);
        Assert.NotNull(selected);
        Assert.Equal(saved.FilePath, selected.FilePath);
        Assert.Equal(atLimit, selected.Content);
        Assert.Equal(limit, new FileInfo(saved.FilePath!).Length);
    }

    [Theory]
    [InlineData(".wav")]
    [InlineData(".flac")]
    [InlineData(".txt")] // Even a media file with a text suffix is not its own lyric sidecar.
    public async Task ChoosingImportingOrEditingAMediaPathCannotOverwriteTheMedia(string suffix)
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var media = Path.Combine(_root, "song" + suffix);
        byte[] sentinel = [82, 73, 70, 70, 0, 255, 17];
        await File.WriteAllBytesAsync(media, sentinel, ct);
        var settings = new JsonSettingsService(new AppPaths(Path.Combine(_root, "state")));
        await settings.InitializeAsync(ct);
        var service = new LyricsDocumentService(settings);
        var track = TrackAt(media);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ChooseAsync(track, media, ct));
        Assert.False(settings.Current.SelectedLyricFiles.ContainsKey(track.Path));
        await settings.UpdateAsync(s => s.SelectedLyricFiles[track.Path] = media, ct);
        Assert.DoesNotContain(await service.DiscoverAsync(track, ct), doc => doc.FilePath == media);

        var stale = new LyricsDocument("synthetic", "selected file", LyricsSourceKind.LocalFile, media);
        if (suffix != ".txt") Assert.False(stale.CanEdit);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.SaveAsync(track, "replacement", stale, ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.RemoveAsync(track, stale, ct));
        Assert.Equal(sentinel, await File.ReadAllBytesAsync(media, ct));
    }

    [Theory]
    [InlineData(".TxT")]
    [InlineData(".LrC")]
    public async Task GenuineMixedCaseSidecarsRemainEditable(string suffix)
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var media = Path.Combine(_root, "song.flac");
        byte[] sentinel = [11, 22, 33];
        await File.WriteAllBytesAsync(media, sentinel, ct);
        var sidecar = Path.Combine(_root, "alternate" + suffix);
        await File.WriteAllTextAsync(sidecar, "before", ct);
        var track = TrackAt(media);
        var service = await CreateServiceAsync(ct);
        var doc = await service.ChooseAsync(track, sidecar, ct);
        Assert.True(doc.CanEdit);
        await service.SaveAsync(track, "after", doc, ct);
        Assert.Equal("after", await File.ReadAllTextAsync(sidecar, ct));
        await service.RemoveAsync(track, doc, ct);
        Assert.False(File.Exists(sidecar));
        Assert.Equal(sentinel, await File.ReadAllBytesAsync(media, ct));
    }

    [Fact]
    public void DecoderHandlesUtf8AndUtf16Bom()
    {
        const string latin = "h\u00E9llo";
        const string cjk = "\u4E16\u754C";
        Assert.Equal(latin, LyricTextDecoder.Decode(new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(latin)).ToArray()));
        Assert.Equal(cjk, LyricTextDecoder.Decode(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(cjk)).ToArray()));
    }

    private async Task<LyricsDocumentService> CreateServiceAsync(CancellationToken cancellationToken)
    {
        var settings = new JsonSettingsService(new AppPaths(Path.Combine(_root, "state")));
        await settings.InitializeAsync(cancellationToken);
        return new LyricsDocumentService(settings);
    }

    private static Track TrackAt(string path) => new()
    {
        Path = path,
        Title = "song",
        Artist = "artist",
        Album = "album"
    };

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
