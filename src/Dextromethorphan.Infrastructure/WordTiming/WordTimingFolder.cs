using System.Security.Cryptography;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Infrastructure.WordTiming;

/// <summary>The files word timing needs. Nothing is loaded, least of all the runtime's code, unless it is exactly the file expected.</summary>
internal static class WordTimingFolder
{
    internal sealed record Item(string Name, long Length, string Sha256);

    public const string Runtime = "onnxruntime.dll", Separator = "separator.onnx", Aligner = "aligner.onnx",
        Dictionary = "cmudict.dict", LetterToSound = "letter-to-sound.npz";

    internal static readonly IReadOnlyList<Item> Items =
    [
        new(Runtime, 17328152, "e7eedec6a6f26dc39dc948276a75ef6d2bee3fff944d874ceed0bbd3b97bff40"),
        new(Separator, 87_734_660, "98c31e90ceab42480ecb3f739321585baaf762e3508c66cce6570d0266cb5e51"),
        new(Aligner, 9_562_571, "b3302b2b8f76a3d87943789e9f80df67478a9a5a7dae6741900b3268506cd342"),
        new(Dictionary, 3_618_488, "81917843c7f44ce2b094ac63873c2c7a4cf802040792c455ba3ca406891c3d22"),
        new(LetterToSound, 3_342_298, "b8af35e4596d8dd5836dfd3fe9b2ba4f97b9c311efe8879544cbcfcbd566d8c6")
    ];

    public static WordTimingFiles Inspect(string folder)
    {
        long bytes = 0;
        List<string> missing = [], damaged = [];
        foreach (var item in Items)
        {
            long? length = null;
            try
            {
                var file = new FileInfo(Path.Combine(folder, item.Name));
                if (file.Exists) length = file.Length;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
            if (length is null) missing.Add(item.Name);
            else if (length != item.Length) damaged.Add(item.Name);
            bytes += length ?? 0;
        }
        var state = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64 ? WordTimingFilesState.Unsupported
            : damaged.Count > 0 ? WordTimingFilesState.Damaged
            : missing.Count > 0 ? WordTimingFilesState.Missing
            : WordTimingFilesState.Ready;
        return new WordTimingFiles(folder, state, [.. damaged, .. missing], bytes);
    }

    /// <summary>Reads every file through and compares it with the one expected.</summary>
    public static async Task VerifyAsync(string folder, CancellationToken cancellationToken)
    {
        var found = Inspect(folder);
        if (found.State == WordTimingFilesState.Unsupported) throw new WordTimingException("Word timing needs a 64-bit Intel or AMD computer.");
        if (found.State != WordTimingFilesState.Ready) throw new WordTimingException("Word timing files are missing or incomplete: " + string.Join(", ", found.Problems) + ".");
        await Parallel.ForEachAsync(Items, cancellationToken, async (item, token) =>
        {
            if (!await IsExpectedAsync(folder, item, token).ConfigureAwait(false)) throw new WordTimingException($"{item.Name} is not the expected file, so it was not used.");
        }).ConfigureAwait(false);
    }

    internal static async Task<bool> IsExpectedAsync(string folder, Item item, CancellationToken cancellationToken)
    {
        var file = new FileInfo(Path.Combine(folder, item.Name));
        if (!file.Exists || file.Length != item.Length) return false;
        await using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 17, FileOptions.SequentialScan | FileOptions.Asynchronous);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)) == item.Sha256;
    }

    /// <summary>Deletes the files this app put there, and nothing else.</summary>
    internal static void Remove(string folder)
    {
        if (!Directory.Exists(folder)) return;
        foreach (var item in Items)
            foreach (var ending in new[] { "", ".part", ".new" }) File.Delete(Path.Combine(folder, item.Name + ending));
        if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }
}
