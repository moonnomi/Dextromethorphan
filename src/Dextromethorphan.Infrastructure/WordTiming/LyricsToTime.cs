using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Dextromethorphan.Core.Lyrics;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Infrastructure.WordTiming;

/// <summary>Line-timed lyrics, ready to be matched to a singer, and written back out with a time on every word.</summary>
internal sealed partial class LyricsToTime
{
    // Places says where each word begins in the original, when that is known. Translation follows on a line of its own.
    private sealed record Entry(LyricLine Line, string[]? Words, SungLine? Sung, string? Original, int[]? Places = null, string? Translation = null);

    [GeneratedRegex(@"\s*[/／|｜]\s*")]
    private static partial Regex Separator();

    private readonly List<Entry> _entries = [];
    private readonly IReadOnlyDictionary<string, string> _metadata;

    private LyricsToTime(IReadOnlyDictionary<string, string> metadata) => _metadata = metadata;

    public IEnumerable<SungLine> Lines => _entries.Where(entry => entry.Sung is not null).Select(entry => entry.Sung!);

    /// <summary>Whether the text has line times, no word times, and a script the model can follow.</summary>
    public static bool CanTime(SyncedLyrics lyrics) =>
        lyrics.Lines.Count > 0
        && lyrics.Lines.All(line => line.Words.Count == 0)
        && lyrics.Lines.Any(line => line.Role != LyricLineRole.Instrumental && line.Text.Any(char.IsLetter))
        && lyrics.Lines[^1].Start > lyrics.Lines[0].Start;

    /// <summary>What stops these lyrics from being timed, as far as can be told without the models.</summary>
    public static string? Problem(SyncedLyrics lyrics) =>
        lyrics.Lines.Any(line => line.Role != LyricLineRole.Instrumental && line.Text.Any(char.IsAsciiLetter)) || HasKana(lyrics) ? null
        : "Word timing follows English and Japanese. These lyrics are in another language.";

    // Chinese shares the kanji but has no kana.
    private static bool HasKana(SyncedLyrics lyrics) =>
        lyrics.Lines.Sum(line => line.Text.Count(Romaji.IsKana)) * 10 > lyrics.Lines.Sum(line => line.Text.Count(Romaji.IsJapanese));

    public static LyricsToTime Read(string content, Pronunciations pronunciations)
    {
        var lyrics = LrcParser.Parse(content);
        var result = new LyricsToTime(lyrics.Metadata);
        var japanese = lyrics.Lines.Any(line => Romaji.HasJapanese(line.Text));
        var readings = !japanese ? [] : lyrics.Lines
            .Select(line => Split(line.Text)?.Reading ?? (Romaji.HasJapanese(line.Text) || line.Role == LyricLineRole.Translation ? null : line.Text))
            .OfType<string>().SelectMany(Words).Where(word => Pronunciations.Clean(word).Length > 0).ToArray();
        // An English translation beside Japanese also splits in two, but does not read as syllables.
        var romaji = readings.Length > 0 && readings.Count(Romaji.Fits) >= readings.Length * .7;

        var lines = lyrics.Lines;
        if (!japanese)
        {
            var words = lines.Where(line => line.Role == LyricLineRole.Primary).SelectMany(line => Words(line.Text))
                .Where(word => Pronunciations.Clean(word).Length > 0).ToArray();
            if (words.Length > 0 && words.Count(pronunciations.Knows) < words.Length * .5)
            {
                if (words.Count(Romaji.Fits) < words.Length * .8)
                    throw new WordTimingException("These lyrics don't look like English. Word timing follows English and Japanese.");
                romaji = true;
            }
        }

        // Japanese without romaji is read here.
        var read = new Dictionary<string, IReadOnlyList<JapaneseReader.Word>>();
        if (japanese && HasKana(lyrics))
        {
            var texts = lines.Where(line => line.Role == LyricLineRole.Primary && Romaji.HasJapanese(line.Text))
                .Select(line => Split(line.Text) is { } halves ? romaji ? null : halves.Original : line.Text).OfType<string>().Distinct().ToArray();
            foreach (var (text, words) in texts.Zip(JapaneseReader.Read(texts)))
                if (words is { Count: > 0 }) read[text] = words;
        }

        for (var first = 0; first < lines.Count;)
        {
            var end = first + 1;
            while (end < lines.Count && lines[end].Start == lines[first].Start) end++;
            var next = end < lines.Count ? lines[end].Start.TotalSeconds : lines[first].Start.TotalSeconds + 10;
            result.Add([.. lines.Skip(first).Take(end - first)], next, japanese, romaji, read, pronunciations);
            first = end;
        }
        return result;
    }

    private void Add(LyricLine[] group, double next, bool japanese, bool romaji, Dictionary<string, IReadOnlyList<JapaneseReader.Word>> read, Pronunciations pronunciations)
    {
        var sung = false;
        for (var i = 0; i < group.Length; i++)
        {
            var line = group[i];
            if (sung || line.Role != LyricLineRole.Primary)
            {
                _entries.Add(new Entry(line, null, null, null));
                continue;
            }
            string? reading = null, original = null;
            if (Split(line.Text) is { } halves) (original, reading) = halves;
            else if (romaji && Romaji.HasJapanese(line.Text))
            {
                // The romaji may be a line of its own at the same moment.
                var twin = Array.FindIndex(group, i + 1, other => other.Role is LyricLineRole.Primary or LyricLineRole.Romanization && !Romaji.HasJapanese(other.Text));
                if (twin > 0)
                {
                    (original, reading) = (line.Text, group[twin].Text);
                    group = [.. group[..twin], .. group[(twin + 1)..]];
                }
            }
            // Romaji that came with the lyrics is kept; a translation beside the Japanese is not sung.
            if ((reading is null || !romaji) && read.TryGetValue(original ?? line.Text, out var spelled))
            {
                var sounds = spelled.Select(word => word.IsJapanese ? Romaji.SoundsOf(word.Text) : pronunciations.Of(word.Text));
                _entries.Add(new Entry(line, [.. spelled.Select(word => word.Text)], new SungLine(line.Start.TotalSeconds, next, [.. sounds]),
                    original ?? line.Text, [.. spelled.Select(word => word.Start)], reading));
                sung = true;
                continue;
            }
            var isReading = reading is not null;
            var words = Words(reading ?? line.Text);
            if (isReading ? !romaji : Romaji.HasJapanese(line.Text) || words.Length == 0)
            {
                _entries.Add(new Entry(line, null, null, null));
                continue;
            }
            var latin = original is null ? [] : Words(original).Select(Pronunciations.Clean).ToHashSet();
            byte[] SoundsOf(string word) =>
                (isReading || romaji && !japanese) && Romaji.Fits(word) && !latin.Contains(Pronunciations.Clean(word))
                    ? Romaji.SoundsOf(word)
                    : pronunciations.Of(word);
            _entries.Add(new Entry(line, words, new SungLine(line.Start.TotalSeconds, next, [.. words.Select(SoundsOf)]), original));
            sung = true;
        }
    }

    /// <summary>Splits "日本語 / nihongo". Null when the line is not written that way.</summary>
    internal static (string Original, string Reading)? Split(string text)
    {
        if (!Romaji.HasJapanese(text)) return null;
        foreach (Match match in Separator().Matches(text))
        {
            string left = text[..match.Index], right = text[(match.Index + match.Length)..];
            if (Romaji.HasJapanese(left) && IsReading(right)) return (left, right);
            if (Romaji.HasJapanese(right) && IsReading(left)) return (right, left);
        }
        return null;
    }

    // Now and then a stray kanji survives in the romaji.
    private static bool IsReading(string text) => text.Count(char.IsAsciiLetter) is > 0 and var letters && text.Count(Romaji.IsJapanese) * 3 < letters;

    private static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Writes the lyrics as an enhanced LRC. A line without times keeps only its line time.</summary>
    public string Write(IReadOnlyList<WordTime[]?> times)
    {
        var text = new StringBuilder();
        foreach (var (key, value) in _metadata)
            if (!key.Equals("offset", StringComparison.OrdinalIgnoreCase)) text.Append('[').Append(key).Append(':').Append(value).Append("]\n");
        var at = 0;
        foreach (var entry in _entries)
        {
            var words = entry.Sung is null ? null : times[at++];
            var stamp = $"[{Stamp(entry.Line.Start.TotalSeconds)}]";
            if (words is null)
            {
                text.Append(stamp).Append(entry.Line.Role switch
                {
                    LyricLineRole.Translation => "[tr] ",
                    LyricLineRole.Romanization => "[rom] ",
                    LyricLineRole.Instrumental when entry.Line.Text != "♪" => "[inst] ",
                    _ => ""
                }).Append(entry.Line.Text == "♪" ? "" : entry.Line.Text).Append('\n');
                continue;
            }
            var starts = new double[words.Length];
            for (var i = 0; i < words.Length; i++) starts[i] = Math.Max(words[i].Start, i > 0 ? starts[i - 1] : 0);
            var close = $"<{Stamp(Math.Max(words.Max(word => word.End), starts[^1] + .1))}>\n";
            if (entry.Original is { } original)
            {
                text.Append(stamp);
                var from = 0;
                int?[] places = entry.Places is { } known ? [.. known] : Romaji.Locate(original, entry.Words!);
                text.Append('<').Append(Stamp(starts[0])).Append('>');
                for (var i = 1; i < places.Length; i++)
                {
                    if (places[i] is not { } place || place <= from) continue;
                    text.Append(original, from, place - from).Append('<').Append(Stamp(starts[i])).Append('>');
                    from = place;
                }
                text.Append(original, from, original.Length - from).Append(close).Append(stamp).Append("[rom] ");
            }
            else text.Append(stamp);
            for (var i = 0; i < words.Length; i++) text.Append('<').Append(Stamp(starts[i])).Append('>').Append(entry.Words![i]).Append(' ');
            text.Append(close);
            if (entry.Translation is { } translation) text.Append(stamp).Append("[tr] ").Append(translation).Append('\n');
        }
        return text.ToString();
    }

    private static string Stamp(double seconds)
    {
        var hundredths = (long)Math.Round(Math.Max(0, seconds) * 100);
        return string.Create(CultureInfo.InvariantCulture, $"{hundredths / 6000:00}:{hundredths / 100 % 60:00}.{hundredths % 100:00}");
    }
}
