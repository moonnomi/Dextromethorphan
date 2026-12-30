using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.WordTiming;

namespace Dextromethorphan.Tests;

public sealed class WordTimingDownloadTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("word-timing-").FullName;
    private static readonly byte[] Content = [.. Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7 + i / 256))];

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public async Task AFileIsFetchedCheckedAndNotFetchedAgain()
    {
        var server = new Server();
        var seen = new List<WordTimingDownloadProgress>();
        await RunAsync(server, new Progress(seen.Add));
        Assert.Equal(Content, await File.ReadAllBytesAsync(Path.Combine(_folder, "file.bin"), TestContext.Current.CancellationToken));
        Assert.Equal(["file.bin"], Directory.GetFiles(_folder).Select(Path.GetFileName));
        Assert.Equal(seen.Select(value => value.Bytes).Order(), seen.Select(value => value.Bytes));
        Assert.Equal((Content.Length, true), (seen[^1].Bytes, seen[^1].Preparing));
        await RunAsync(server);
        Assert.Equal(1, server.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADownloadThatBreaksOffCarriesOn(bool resumes)
    {
        var server = new Server { Resumes = resumes, BreakAfter = 100_000 };
        await Assert.ThrowsAsync<WordTimingException>(() => RunAsync(server));
        Assert.Equal(100_000, new FileInfo(Path.Combine(_folder, "file.bin.part")).Length);
        server.BreakAfter = null;
        await RunAsync(server);
        Assert.Equal(100_000, server.LastFrom);
        Assert.Equal(Content, await File.ReadAllBytesAsync(Path.Combine(_folder, "file.bin"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StoppingKeepsWhatHasArrived()
    {
        using var stop = new CancellationTokenSource();
        var server = new Server();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(server, new Progress(value => { if (value.Bytes > 60_000) stop.Cancel(); }), stop.Token));
        Assert.InRange(new FileInfo(Path.Combine(_folder, "file.bin.part")).Length, 1, Content.Length - 1);
        Assert.False(File.Exists(Path.Combine(_folder, "file.bin")));
    }

    [Fact]
    public async Task AnythingButTheExpectedFileIsThrownAway()
    {
        var changed = (byte[])Content.Clone();
        changed[1234] ^= 1;
        foreach (var body in new[] { changed, [.. Content, 1], Encoding.UTF8.GetBytes("<html>Sign in</html>") })
        {
            await Assert.ThrowsAsync<WordTimingException>(() => RunAsync(new Server { Body = body }));
            Assert.False(File.Exists(Path.Combine(_folder, "file.bin")));
        }
        // Nothing is left behind that could spoil the next attempt.
        await RunAsync(new Server());
        var missing = await Assert.ThrowsAsync<WordTimingException>(() => RunAsync(new Server { Status = HttpStatusCode.NotFound }, name: "other.bin"));
        Assert.Contains("404", missing.Message);
    }

    [Fact]
    public async Task ARecipeRebuildsAModelFromPlainNumbers()
    {
        // The checkpoint holds a 2 by 3 table of halves. The model wants it turned, then its last row as singles, tenfold.
        byte[] checkpoint = [9, 9, .. new[] { 1f, 2, 3, 4, 5, 6 }.SelectMany(value => BitConverter.GetBytes((Half)value))];
        byte[] expected = [.. "ab"u8, .. new[] { 1f, 4, 2, 5, 3, 6 }.SelectMany(value => BitConverter.GetBytes((Half)value)), .. "c"u8, .. new[] { 40f, 50, 60 }.SelectMany(BitConverter.GetBytes)];
        var ct = TestContext.Current.CancellationToken;
        string from = Path.Combine(_folder, "checkpoint"), to = Path.Combine(_folder, "model");
        await File.WriteAllBytesAsync(from, checkpoint, ct);
        await Recipe(expected).BuildAsync(from, to, ct);
        Assert.Equal(expected, await File.ReadAllBytesAsync(to, ct));

        expected[3]++;
        await Assert.ThrowsAsync<InvalidDataException>(() => Recipe(expected).BuildAsync(from, to, ct));
        await File.WriteAllBytesAsync(from, checkpoint.AsMemory(0, 8), ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => Recipe(expected).BuildAsync(from, to, ct));

        static ModelRecipe Recipe(byte[] model)
        {
            var bytes = new MemoryStream();
            using (var zip = new GZipStream(bytes, CompressionLevel.Fastest, true))
            using (var writer = new BinaryWriter(zip))
            {
                writer.Write("WTR1"u8);
                writer.Write((long)model.Length);
                writer.Write(SHA256.HashData(model));
                writer.Write(4);
                Literal(2);
                Copy(toSingle: 0, factor: 1, offset: 2, count: 3, width: 2, next: 2, stride: 3);
                Literal(1);
                Copy(toSingle: 1, factor: 10, offset: 8, count: 1, width: 3, next: 0, stride: 1);
                writer.Write("abc"u8);
                void Literal(int count) { writer.Write((byte)0); writer.Write(count); }
                void Copy(byte toSingle, byte factor, long offset, int count, int width, long next, int stride)
                {
                    writer.Write([1, 0, toSingle, factor]);
                    writer.Write(offset);
                    writer.Write(count);
                    writer.Write(width);
                    writer.Write(next);
                    writer.Write(stride);
                }
            }
            bytes.Position = 0;
            return ModelRecipe.Read(bytes);
        }
    }

    [Fact]
    public void EveryFileHasASourceThatCannotChange()
    {
        Assert.Equal(WordTimingFolder.Items.Select(item => item.Name).Order(), WordTimingDownloads.All.Select(source => source.Makes).Order());
        Assert.All(WordTimingDownloads.All, source =>
        {
            Assert.StartsWith("https://", source.Url);
            Assert.StartsWith("https://", source.Shown.Page);
            Assert.DoesNotContain("/main/", source.Url);
            Assert.DoesNotContain("/master/", source.Url);
            Assert.Equal(64, source.Sha256.Length);
        });
        ModelRecipe.Load("separator");
        ModelRecipe.Load("aligner");
    }

    [Fact]
    public void RemovingLeavesOtherFilesAlone()
    {
        foreach (var name in new[] { WordTimingFolder.Runtime, WordTimingFolder.Separator + ".part", "notes.txt" }) File.WriteAllText(Path.Combine(_folder, name), "x");
        WordTimingFolder.Remove(_folder);
        Assert.Equal(["notes.txt"], Directory.GetFiles(_folder).Select(Path.GetFileName));
    }

    private Task RunAsync(Server server, IProgress<WordTimingDownloadProgress>? progress = null, CancellationToken? token = null, string name = "file.bin")
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Content));
        return WordTimingDownloads.RunAsync(new HttpClient(server), _folder,
            [new(name, new("File", "", "", "", Content.Length, "https://example.test"), "https://example.test/file", hash, (from, to, _) => { File.Copy(from, to); return Task.CompletedTask; })],
            [new(name, Content.Length, hash)], progress, token ?? TestContext.Current.CancellationToken);
    }

    private sealed class Progress(Action<WordTimingDownloadProgress> report) : IProgress<WordTimingDownloadProgress> { public void Report(WordTimingDownloadProgress value) => report(value); }

    private sealed class Server : HttpMessageHandler
    {
        public byte[] Body { get; init; } = Content;
        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;
        public bool Resumes { get; init; } = true;
        public int? BreakAfter { get; set; }
        public int Requests { get; private set; }
        public long? LastFrom { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            LastFrom = request.Headers.Range?.Ranges.Single().From;
            var from = Resumes && LastFrom < Body.Length ? (int)LastFrom! : 0;
            var end = Math.Min(Body.Length, BreakAfter ?? int.MaxValue);
            var response = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : Status) { Content = new StreamContent(new MemoryStream(Body, from, end - from)) };
            response.Content.Headers.ContentLength = Body.Length - from;
            if (from > 0) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, Body.Length - 1, Body.Length);
            return Task.FromResult(response);
        }
    }
}
