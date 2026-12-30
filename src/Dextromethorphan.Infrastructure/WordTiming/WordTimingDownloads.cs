using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Infrastructure.WordTiming;

/// <summary>Fetches the word timing files from the people who make them, and sets them up.</summary>
internal static class WordTimingDownloads
{
    internal sealed record Source(string Makes, WordTimingDownload Shown, string Url, string Sha256, Func<string, string, CancellationToken, Task> Prepare);

    // Every address names one exact version, and every file has to match its fingerprint.
    internal static readonly IReadOnlyList<Source> All =
    [
        new(WordTimingFolder.Separator, new("Demucs", "Picks the voice out of the music", "Meta", "MIT", 84_141_911, "https://github.com/facebookresearch/demucs"),
            "https://dl.fbaipublicfiles.com/demucs/hybrid_transformer/955717e8-8726e21a.th",
            "8726e21a993978c7ba086d3872e7608d7d5bfca646ca4aca459ffda844faa8b4",
            (from, to, token) => ModelRecipe.Load("separator").BuildAsync(from, to, token)),
        new(WordTimingFolder.Aligner, new("LyricsAlignment-MTL", "Hears which sounds are sung", "Jiawen Huang", "MIT", 57_289_716, "https://github.com/jhuang448/LyricsAlignment-MTL"),
            "https://raw.githubusercontent.com/jhuang448/LyricsAlignment-MTL/94a35091c7f0ead2f09d6ab8cff802fe4aca500f/checkpoints/checkpoint_Baseline",
            "b420ea97032691b3f51e271c0b688a85e168d7b7ee89baf6725f601ccd07bb45",
            (from, to, token) => ModelRecipe.Load("aligner").BuildAsync(from, to, token)),
        new(WordTimingFolder.Runtime, new("ONNX Runtime", "Runs the two models", "Microsoft", "MIT", 12_458_649, "https://www.nuget.org/packages/Microsoft.ML.OnnxRuntime.DirectML/1.24.4"),
            "https://api.nuget.org/v3-flatcontainer/microsoft.ml.onnxruntime.directml/1.24.4/microsoft.ml.onnxruntime.directml.1.24.4.nupkg",
            "57e9f11b73437bef7a309496135d4c1f96b1a8e9ddba60013fa27bfc1d788681",
            ExtractRuntimeAsync),
        new(WordTimingFolder.Dictionary, new("CMU Pronouncing Dictionary", "Says how English words sound", "Carnegie Mellon University", "BSD", 3_618_488, "https://github.com/cmusphinx/cmudict"),
            "https://raw.githubusercontent.com/cmusphinx/cmudict/0f8072f814306c5ee4fbf992ed853601b12c01f9/cmudict.dict",
            "81917843c7f44ce2b094ac63873c2c7a4cf802040792c455ba3ca406891c3d22",
            MoveAsync),
        new(WordTimingFolder.LetterToSound, new("g2p", "Guesses words the dictionary lacks", "Kyubyong Park", "Apache 2.0", 3_342_298, "https://github.com/Kyubyong/g2p"),
            "https://raw.githubusercontent.com/Kyubyong/g2p/69d9d6e755d704e9c5741364ebe01703000638a1/g2p_en/checkpoint20.npz",
            "b8af35e4596d8dd5836dfd3fe9b2ba4f97b9c311efe8879544cbcfcbd566d8c6",
            MoveAsync)
    ];

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static Task MoveAsync(string from, string to, CancellationToken token)
    {
        File.Move(from, to, true);
        return Task.CompletedTask;
    }

    private static async Task ExtractRuntimeAsync(string from, string to, CancellationToken token)
    {
        await using var package = File.OpenRead(from);
        using var archive = new ZipArchive(package, ZipArchiveMode.Read);
        var entry = archive.GetEntry("runtimes/win-x64/native/onnxruntime.dll") ?? throw new InvalidDataException("The package has no runtime for this PC.");
        await using var input = entry.Open();
        await using var output = File.Create(to);
        await input.CopyToAsync(output, token).ConfigureAwait(false);
    }

    /// <summary>Gets what is missing. Parts of a download that was stopped are kept, and carried on from.</summary>
    public static async Task RunAsync(HttpClient http, string folder, IReadOnlyList<Source> sources, IReadOnlyList<WordTimingFolder.Item> items, IProgress<WordTimingDownloadProgress>? progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        var needed = new List<Source>();
        foreach (var source in sources)
            if (!await WordTimingFolder.IsExpectedAsync(folder, items.Single(item => item.Name == source.Makes), cancellationToken).ConfigureAwait(false)) needed.Add(source);
        var total = needed.Sum(source => source.Shown.Bytes);
        // The finished file is made while its download is still there.
        var room = needed.Sum(source => Math.Max(source.Shown.Bytes, items.Single(item => item.Name == source.Makes).Length)) + needed.Select(source => source.Shown.Bytes).DefaultIfEmpty().Max();
        if (Path.GetPathRoot(Path.GetFullPath(folder)) is { Length: > 0 } root && !root.StartsWith(@"\\", StringComparison.Ordinal) && new DriveInfo(root).AvailableFreeSpace < room)
            throw new WordTimingException($"There is not enough space on {root.TrimEnd('\\')} Word timing needs about {room / 1e6:0} MB free while it is set up.");

        long before = 0;
        foreach (var source in needed)
        {
            var part = Path.Combine(folder, source.Makes + ".part");
            var made = Path.Combine(folder, source.Makes + ".new");
            var done = before;
            void Report(long bytes, bool preparing) => progress?.Report(new(source.Shown.Name, done + bytes, total, preparing));
            await FetchAsync(http, source, part, bytes => Report(bytes, false), cancellationToken).ConfigureAwait(false);
            Report(source.Shown.Bytes, true);
            try
            {
                await source.Prepare(part, made, cancellationToken).ConfigureAwait(false);
                File.Move(made, Path.Combine(folder, source.Makes), true);
            }
            finally { File.Delete(made); }
            if (!await WordTimingFolder.IsExpectedAsync(folder, items.Single(item => item.Name == source.Makes), cancellationToken).ConfigureAwait(false))
                throw new WordTimingException($"{source.Shown.Name} could not be set up: the finished file is not the expected one.");
            File.Delete(part);
            before += source.Shown.Bytes;
        }
    }

    private static async Task FetchAsync(HttpClient http, Source source, string part, Action<long> report, CancellationToken cancellationToken)
    {
        var length = source.Shown.Bytes;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var file = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.Asynchronous))
        {
            var buffer = new byte[1 << 16];
            if (file.Length > length) file.SetLength(0);
            long have = 0;
            while (await file.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) is > 0 and var old)
            {
                hash.AppendData(buffer, 0, old);
                have += old;
            }
            report(have);
            if (have < length)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, source.Url);
                if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
                using var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                try
                {
                    quiet.CancelAfter(Patience);
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, quiet.Token).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != have)
                    {
                        // The whole file again.
                        file.SetLength(0);
                        have = 0;
                        hash.GetHashAndReset();
                    }
                    // A sign-in page of some hotel's network, say.
                    if (response.Content.Headers.ContentLength is { } announced && have + announced != length) throw Unexpected();
                    await using var body = await response.Content.ReadAsStreamAsync(quiet.Token).ConfigureAwait(false);
                    while (true)
                    {
                        quiet.CancelAfter(Patience);
                        var read = await body.ReadAsync(buffer, quiet.Token).ConfigureAwait(false);
                        if (read == 0) break;
                        // Never fill the disk with something that is not the file.
                        if (have + read > length) { file.SetLength(0); throw Unexpected(); }
                        await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        hash.AppendData(buffer, 0, read);
                        have += read;
                        report(have);
                    }
                }
                catch (HttpRequestException exception) { throw Unreachable(exception); }
                catch (HttpIOException exception) { throw Unreachable(exception); }
                catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested) { throw Unreachable(exception); }
                if (have < length) throw Unreachable(null);
            }
            if (Convert.ToHexStringLower(hash.GetHashAndReset()) == source.Sha256) return;
            file.SetLength(0);
        }
        throw Unexpected();

        WordTimingException Unexpected() => new($"{source.Shown.Name} is not the file that was expected, so it was not used.");
        WordTimingException Unreachable(Exception? exception) => new(exception is HttpRequestException { StatusCode: { } status }
            ? $"{new Uri(source.Url).Host} did not send {source.Shown.Name} ({(int)status}). Try again later."
            : $"The download of {source.Shown.Name} stopped. Check the connection and press the button again; it carries on where it was.", exception);
    }
}
