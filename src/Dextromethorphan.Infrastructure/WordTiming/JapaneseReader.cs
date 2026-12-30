using System.Text;
using Windows.Globalization;

namespace Dextromethorphan.Infrastructure.WordTiming;

/// <summary>Writes Japanese in Latin letters, with the reader that comes with Windows.</summary>
internal static class JapaneseReader
{
    /// <param name="Text">The word in Latin letters.</param>
    /// <param name="Start">Where it begins in the original line.</param>
    /// <param name="IsJapanese">False for words that were in Latin letters already.</param>
    public readonly record struct Word(string Text, int Start, bool IsJapanese);

    // Windows reads at most this many characters at once.
    private const int Longest = 100;

    // Pieces that are words of their own after another word, rather than the tail of a verb.
    private static readonly HashSet<string> Particles =
    [
        "は", "が", "を", "に", "へ", "と", "も", "の", "で", "や", "か", "ね", "よ", "な", "ぞ", "ぜ", "わ", "だ", "さ",
        "から", "まで", "より", "だけ", "ほど", "など", "なら", "でも", "には", "では", "とは", "のに", "ので", "のは", "へは", "しか", "ばかり", "じゃ", "です", "でした", "でしょう", "だろう", "だった", "まま", "とか", "すら", "さえ", "くらい", "ぐらい", "こそ", "だって", "かな", "よね", "のも", "にも", "とも"
    ];

    /// <summary>
    /// One list per line, or null for a line Windows could not read. Its reader only works on a
    /// single-threaded apartment, so it gets a thread of its own.
    /// </summary>
    public static IReadOnlyList<Word>?[] Read(IReadOnlyList<string> lines)
    {
        var result = new IReadOnlyList<Word>?[lines.Count];
        if (lines.Count == 0) return result;
        var thread = new Thread(() =>
        {
            for (var i = 0; i < lines.Count; i++)
            {
                try { result[i] = ReadLine(lines[i]); }
                // Without the Japanese part of Windows there is no reader. The line stays without romaji.
                catch (Exception) { return; }
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static List<Word>? ReadLine(string line)
    {
        var pieces = new List<(int Start, int Length, string Yomi, bool Begins)>();
        for (var from = 0; from < line.Length;)
        {
            var length = Math.Min(Longest, line.Length - from);
            if (from + length < line.Length && line.AsSpan(from, length).LastIndexOfAny([' ', '　', '、', '。']) is > 0 and var pause) length = pause + 1;
            var at = from;
            foreach (var word in JapanesePhoneticAnalyzer.GetWords(line.Substring(from, length)))
            {
                pieces.Add((at, word.DisplayText.Length, word.YomiText, word.IsPhraseStart));
                at += word.DisplayText.Length;
            }
            // Its pieces come back in full-width letters, but must cover the same characters.
            if (at != from + length) return null;
            from += length;
        }
        return Join(line, pieces);
    }

    internal static List<Word> Join(string line, IReadOnlyList<(int Start, int Length, string Yomi, bool Begins)> pieces)
    {
        var words = new List<Word>();
        var kana = new StringBuilder();
        var begun = 0;
        var foreign = -1;
        void EndJapanese()
        {
            if (kana.Length > 0 && Spell(kana.ToString()) is { Length: > 0 } text) words.Add(new Word(text, begun, true));
            kana.Clear();
        }
        void EndForeign(int end)
        {
            if (foreign >= 0) words.Add(new Word(line[foreign..end], foreign, false));
            foreign = -1;
        }
        foreach (var (start, length, yomi, begins) in pieces)
        {
            var text = line.Substring(start, length);
            if (!Romaji.HasJapanese(yomi))
            {
                // Latin words, numbers and marks: kept as they are, cut only at spaces.
                EndJapanese();
                for (var i = start; i < start + length; i++)
                {
                    if (char.IsWhiteSpace(line[i])) EndForeign(i);
                    else if (foreign < 0 && char.IsLetterOrDigit(line[i])) foreign = i;
                }
                continue;
            }
            EndForeign(start);
            var particle = !begins && words.Count + kana.Length > 0 && Particles.Contains(text);
            if (begins || particle) EndJapanese();
            if (kana.Length == 0) begun = start;
            kana.Append(!particle ? yomi : text switch { "は" => "わ", "へ" => "え", "には" => "にわ", "では" => "でわ", "とは" => "とわ", "のは" => "のわ", "へは" => "えわ", _ => yomi });
            if (particle) EndJapanese();
        }
        EndJapanese();
        EndForeign(line.Length);
        return words;
    }

    /// <summary>Hepburn, with long vowels written out: とうきょう is toukyou.</summary>
    internal static string Spell(string kana)
    {
        var text = new StringBuilder(kana.Length * 2);
        var doubled = false;
        for (var i = 0; i < kana.Length; i++)
        {
            var c = Hiragana(kana[i]);
            if (c == 'っ') { doubled = true; continue; }
            if (c == 'ー')
            {
                if (text.Length > 0 && "aiueo".Contains(text[^1])) text.Append(text[^1]);
                continue;
            }
            if (!Letters.TryGetValue(c, out var letters))
            {
                if (char.IsAsciiLetterOrDigit(c)) text.Append(c);
                continue;
            }
            if (i + 1 < kana.Length && Small.TryGetValue(Hiragana(kana[i + 1]), out var small))
            {
                i++;
                letters = small[0] == 'y'
                    ? letters switch { "shi" => "sh" + small[1], "chi" => "ch" + small[1], "ji" => "j" + small[1], _ => letters[..^1] + small }
                    : letters switch
                    {
                        "u" => "w" + small, "i" => "y" + small, "fu" => "f" + small, "vu" => "v" + small, "tsu" => "ts" + small,
                        // The same vowel again only stretches it: なぁ.
                        _ => letters[^1] == small[0] ? letters + small : letters is "shi" or "chi" or "ji" or "te" or "de" or "to" or "do" ? letters[..^1] + small : letters + small
                    };
            }
            if (doubled && !"aiueon".Contains(letters[0])) text.Append(letters.StartsWith("ch", StringComparison.Ordinal) ? 't' : letters[0]);
            doubled = false;
            text.Append(letters);
        }
        return text.ToString();
    }

    private static char Hiragana(char c) => c is >= '\u30A1' and <= '\u30F6' ? (char)(c - 0x60) : c;

    private static readonly Dictionary<char, string> Small = new()
    {
        ['ゃ'] = "ya", ['ゅ'] = "yu", ['ょ'] = "yo", ['ぁ'] = "a", ['ぃ'] = "i", ['ぅ'] = "u", ['ぇ'] = "e", ['ぉ'] = "o"
    };

    private static readonly Dictionary<char, string> Letters = Pair(
        ("あいうえお", "a i u e o"), ("かきくけこ", "ka ki ku ke ko"), ("がぎぐげご", "ga gi gu ge go"),
        ("さしすせそ", "sa shi su se so"), ("ざじずぜぞ", "za ji zu ze zo"), ("たちつてと", "ta chi tsu te to"),
        ("だぢづでど", "da ji zu de do"), ("なにぬねの", "na ni nu ne no"), ("はひふへほ", "ha hi fu he ho"),
        ("ばびぶべぼ", "ba bi bu be bo"), ("ぱぴぷぺぽ", "pa pi pu pe po"), ("まみむめも", "ma mi mu me mo"),
        ("やゆよ", "ya yu yo"), ("らりるれろ", "ra ri ru re ro"), ("わゐゑをん", "wa i e o n"), ("ゔゕゖゎ", "vu ka ke wa"),
        ("ぁぃぅぇぉ", "a i u e o"), ("ゃゅょ", "ya yu yo"));

    private static Dictionary<char, string> Pair(params (string Kana, string Spelled)[] rows) =>
        rows.SelectMany(row => row.Kana.Zip(row.Spelled.Split(' '))).ToDictionary(pair => pair.First, pair => pair.Second);
}
