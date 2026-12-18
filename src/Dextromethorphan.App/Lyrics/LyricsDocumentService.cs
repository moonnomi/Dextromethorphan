using System.Text;
using System.Globalization;
using System.IO;
using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Lyrics;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.Lyrics;

public enum LyricsSourceKind
{
    LocalFile,
    Embedded,
    OnlineCache
}

public sealed record LyricsDocument(
    string Content,
    string DisplayName,
    LyricsSourceKind Kind,
    string? FilePath = null,
    string? Attribution = null,
    long? SourceId = null)
{
    public bool CanEdit => Kind == LyricsSourceKind.LocalFile && LyricsDocumentService.HasSidecarExtension(FilePath);
}

public sealed class LyricsDocumentService(ISettingsService settings)
{
    private static readonly UTF8Encoding SidecarEncoding = new(false);

    public async Task<IReadOnlyList<LyricsDocument>> DiscoverAsync(Track track, CancellationToken cancellationToken = default)
    {
        var documents = new List<LyricsDocument>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (settings.Current.SelectedLyricFiles.TryGetValue(track.Path, out var selected))
            await AddFileAsync(track, selected, documents, seen, cancellationToken);

        var directory = Path.GetDirectoryName(track.EffectiveMediaPath);
        if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
        {
            var stem = Path.GetFileNameWithoutExtension(track.EffectiveMediaPath);
            foreach (var extension in new[] { ".lrc", ".txt" })
                await AddFileAsync(track, Path.Combine(directory, stem + extension), documents, seen, cancellationToken);
            try
            {
                foreach (var path in Directory.EnumerateFiles(directory, stem + ".*.lrc").OrderBy(path => path, StringComparer.OrdinalIgnoreCase).Take(32))
                    await AddFileAsync(track, path, documents, seen, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }

            foreach (var candidateStem in CandidateNames(track))
                foreach (var extension in new[] { ".lrc", ".txt" })
                    await AddFileAsync(track, Path.Combine(directory, candidateStem + extension), documents, seen, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(track.Lyrics))
        {
            if (track.LyricsSource == LyricsOrigin.Embedded)
            {
                documents.Add(new LyricsDocument(track.Lyrics, "Embedded lyrics", LyricsSourceKind.Embedded));
            }
            else if (track.LyricsSource == LyricsOrigin.Legacy
                     && documents.All(document => !document.Content.Equals(track.Lyrics, StringComparison.Ordinal)))
            {
                documents.Add(new LyricsDocument(track.Lyrics, "Stored lyrics (unverified)", LyricsSourceKind.Embedded));
            }
        }
        return documents;
    }

    public async Task<LyricsDocument?> LoadPreferredAsync(Track track, CancellationToken cancellationToken = default) =>
        (await DiscoverAsync(track, cancellationToken)).FirstOrDefault();

    public async Task<LyricsDocument> ChooseAsync(Track track, string path, CancellationToken cancellationToken = default)
    {
        var document = await ReadFileAsync(track, path, cancellationToken);
        await settings.UpdateAsync(value => value.SelectedLyricFiles[track.Path] = document.FilePath!, cancellationToken);
        return document;
    }

    public async Task<LyricsDocument> SaveAsync(Track track, string content, LyricsDocument? current, CancellationToken cancellationToken = default)
    {
        if (content.Length > LrcParser.MaximumContentLength
            || SidecarEncoding.GetByteCount(content) > LrcParser.MaximumContentLength)
            throw new InvalidDataException("Lyrics exceed the 2 MB safety limit.");
        var path = current is { Kind: LyricsSourceKind.LocalFile, FilePath: { } existing }
            ? existing
            : Path.ChangeExtension(track.EffectiveMediaPath, ".lrc");
        var fullPath = CheckedSidecarPath(track, path);
        var temporary = fullPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(temporary, content, SidecarEncoding, cancellationToken);
            File.Move(temporary, fullPath, true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }
        await settings.UpdateAsync(value => value.SelectedLyricFiles[track.Path] = fullPath, cancellationToken);
        return new LyricsDocument(content, Path.GetFileName(fullPath), LyricsSourceKind.LocalFile, fullPath);
    }

    public async Task RemoveAsync(Track track, LyricsDocument document, CancellationToken cancellationToken = default)
    {
        if (document.Kind != LyricsSourceKind.LocalFile || document.FilePath is not { } filePath) return;
        File.Delete(CheckedSidecarPath(track, filePath));
        await settings.UpdateAsync(value => value.SelectedLyricFiles.Remove(track.Path), cancellationToken);
    }

    internal static bool HasSidecarExtension(string? path)
    {
        var extension = Path.GetExtension(path);
        return string.Equals(extension, ".lrc", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".txt", StringComparison.OrdinalIgnoreCase);
    }

    private static string CheckedSidecarPath(Track track, string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!HasSidecarExtension(fullPath)
            || string.Equals(fullPath, Path.GetFullPath(track.EffectiveMediaPath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose a separate .lrc or .txt lyric sidecar, not the audio file.");
        return fullPath;
    }

    private static async Task AddFileAsync(
        Track track, string path,
        ICollection<LyricsDocument> target,
        ISet<string> seen,
        CancellationToken cancellationToken)
    {
        string fullPath;
        try { fullPath = Path.GetFullPath(path); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return; }
        if (!seen.Add(fullPath) || !File.Exists(fullPath)) return;
        try { target.Add(await ReadFileAsync(track, fullPath, cancellationToken)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }

    private static async Task<LyricsDocument> ReadFileAsync(Track track, string path, CancellationToken cancellationToken)
    {
        var fullPath = CheckedSidecarPath(track, path);
        await using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 16_384,
            useAsync: true);
        if (stream.Length > LrcParser.MaximumContentLength)
            throw new InvalidDataException("Lyrics file exceeds the 2 MB safety limit.");

        var maxBytes = LrcParser.MaximumContentLength;
        using var bufferStream = new MemoryStream(Math.Min((int)stream.Length, 65_536));
        var chunk = new byte[16_384];
        while (true)
        {
            var remaining = maxBytes - (int)bufferStream.Length + 1;
            var toRead = Math.Min(chunk.Length, remaining);
            var read = await stream.ReadAsync(chunk.AsMemory(0, toRead), cancellationToken);
            if (read == 0) break;
            bufferStream.Write(chunk, 0, read);
            if (bufferStream.Length > maxBytes)
                throw new InvalidDataException("Lyrics file exceeds the 2 MB safety limit.");
        }

        return new LyricsDocument(
            LyricTextDecoder.Decode(bufferStream.GetBuffer().AsSpan(0, (int)bufferStream.Length)),
            Path.GetFileName(fullPath),
            LyricsSourceKind.LocalFile,
            fullPath);
    }

    private static readonly HashSet<char> InvalidFileNameChars = [.. Path.GetInvalidFileNameChars()];

    private static IEnumerable<string> CandidateNames(Track track)
    {
        static string Clean(string value) =>
            string.Concat(value.Select(character => InvalidFileNameChars.Contains(character) ? '_' : character)).Trim();
        var title = Clean(track.Title);
        if (title.Length > 0) yield return title;
        var artistTitle = Clean(track.DisplayArtist + " - " + track.Title);
        if (artistTitle.Length > 0 && !artistTitle.Equals(title, StringComparison.OrdinalIgnoreCase)) yield return artistTitle;
    }
}

internal static class LyricTextDecoder
{
    public static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (HasPrefix(bytes, 0xEF, 0xBB, 0xBF)) return Encoding.UTF8.GetString(bytes[3..]);
        if (HasPrefix(bytes, 0xFF, 0xFE, 0x00, 0x00)) return Encoding.UTF32.GetString(bytes[4..]);
        if (HasPrefix(bytes, 0x00, 0x00, 0xFE, 0xFF)) return new UTF32Encoding(true, true).GetString(bytes[4..]);
        if (HasPrefix(bytes, 0xFF, 0xFE)) return Encoding.Unicode.GetString(bytes[2..]);
        if (HasPrefix(bytes, 0xFE, 0xFF)) return Encoding.BigEndianUnicode.GetString(bytes[2..]);
        if (LooksLikeUtf16(bytes, oddZeros: true)) return Encoding.Unicode.GetString(bytes);
        if (LooksLikeUtf16(bytes, oddZeros: false)) return Encoding.BigEndianUnicode.GetString(bytes);
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            try { return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage).GetString(bytes); }
            catch { return Encoding.Latin1.GetString(bytes); }
        }
    }

    private static bool HasPrefix(ReadOnlySpan<byte> bytes, params byte[] prefix) =>
        bytes.Length >= prefix.Length && bytes[..prefix.Length].SequenceEqual(prefix);

    private static bool LooksLikeUtf16(ReadOnlySpan<byte> bytes, bool oddZeros)
    {
        if (bytes.Length < 4 || bytes.Length % 2 != 0) return false;
        var zeros = 0;
        var samples = Math.Min(bytes.Length / 2, 256);
        for (var index = 0; index < samples; index++)
            if (bytes[(index * 2) + (oddZeros ? 1 : 0)] == 0) zeros++;
        return zeros >= samples * 3 / 4;
    }
}
