using System.Globalization;
using System.Text.RegularExpressions;

namespace Dextromethorphan.Infrastructure.WordTiming;

/// <summary>Japanese written in Latin letters: how it sounds, and which characters of the original it belongs to.</summary>
internal static partial class Romaji
{
    // The English model has never heard Japanese; these are its nearest sounds. Longest spelling first.
    private static readonly (string Letters, byte[] Sounds)[] Spellings =
    [
        .. new (string, string)[]
        {
            ("ssh", "SH"), ("sh", "SH"), ("tch", "CH"), ("cch", "CH"), ("ch", "CH"), ("tts", "T S"), ("ts", "T S"), ("j", "JH"),
            ("kk", "K"), ("k", "K"), ("ss", "S"), ("s", "S"), ("tt", "T"), ("t", "T"), ("pp", "P"), ("p", "P"), ("g", "G"), ("z", "Z"),
            ("d", "D"), ("b", "B"), ("f", "F"), ("h", "HH"), ("r", "R"), ("m", "M"), ("n", "N"), ("y", "Y"), ("w", "W"), ("v", "V"),
            ("aa", "AA"), ("ii", "IY"), ("uu", "UW"), ("ee", "EY"), ("ei", "EY"), ("oo", "OW"), ("ou", "OW"),
            ("a", "AA"), ("i", "IY"), ("u", "UW"), ("e", "EH"), ("o", "OW")
        }.Select(pair => (pair.Item1, pair.Item2.Split(' ').Select(Pronunciations.Index).ToArray()))
    ];

    [GeneratedRegex("^(?:(?:ssh|sh|cch|tch|ch|tts|ts|th|dh|([kgsztdnhbpmrjfv])\\1?y?|y|w)?[aiueo]+|n|m(?=[bpm]))+$")]
    private static partial Regex Syllables();

    public static bool IsJapanese(char c) =>
        c is >= '\u3041' and <= '\u3096' or >= '\u30A1' and <= '\u30FA' or >= '\u3400' and <= '\u4DBF' or >= '\u4E00' and <= '\u9FFF' or '々' or 'ー';

    public static bool IsKana(char c) => c is >= '\u3041' and <= '\u3096' or >= '\u30A1' and <= '\u30FA';

    public static bool HasJapanese(string text) => text.Any(IsJapanese);

    public static bool Fits(string word) => Letters(word) is { Length: > 0 } letters && Syllables().IsMatch(letters);

    private static string Letters(string word) => Pronunciations.Clean(word).Replace("'", "");

    public static byte[] SoundsOf(string word)
    {
        var letters = Letters(word);
        var sounds = new List<byte>(letters.Length);
        for (var at = 0; at < letters.Length;)
        {
            var match = Array.Find(Spellings, spelling => string.CompareOrdinal(letters, at, spelling.Letters, 0, spelling.Letters.Length) == 0);
            if (match.Letters is null) { at++; continue; }
            sounds.AddRange(match.Sounds);
            at += match.Letters.Length;
        }
        return [.. sounds];
    }

    /// <summary>
    /// For each romaji word, the index in <paramref name="original"/> where it begins, or null when
    /// it begins inside a character. Kana can only be read a few ways, so they hold the two texts
    /// together and whatever is left between them belongs to the kanji.
    /// </summary>
    public static int?[] Locate(string original, IReadOnlyList<string> words)
    {
        var starts = new int[words.Count];
        var reading = "";
        for (var i = 0; i < words.Count; i++)
        {
            starts[i] = reading.Length;
            reading += Letters(words[i]);
        }
        var found = new int?[words.Count];
        if (reading.Length is 0 or > 1000 || original.Length > 500) return found;
        var wordStart = new bool[reading.Length + 1];
        foreach (var start in starts) wordStart[start] = true;
        var units = Units(original);

        var width = reading.Length + 1;
        var cost = new float[(units.Count + 1) * width];
        var taken = new sbyte[cost.Length];
        Array.Fill(cost, float.PositiveInfinity);
        cost[0] = 0;
        for (var u = 0; u <= units.Count; u++)
        {
            for (var p = 0; p < width; p++)
            {
                var here = cost[u * width + p];
                if (float.IsPositiveInfinity(here)) continue;
                // A letter nothing accounts for.
                if (p + 1 < width && here + 1.5f < cost[u * width + p + 1])
                    (cost[u * width + p + 1], taken[u * width + p + 1]) = (here + 1.5f, -1);
                if (u == units.Count) continue;
                var begins = u > 0 && units[u].StartsWord && !wordStart[p] ? .4f : 0;
                foreach (var (length, extra) in units[u].Readings(reading, p))
                {
                    var next = (u + 1) * width + p + length;
                    if (here + extra + begins < cost[next]) (cost[next], taken[next]) = (here + extra + begins, (sbyte)length);
                }
            }
        }

        var unitAt = new int[width];
        Array.Fill(unitAt, -1);
        for (int u = units.Count, p = reading.Length; u > 0 || p > 0;)
        {
            var step = taken[u * width + p];
            if (step < 0) { p--; continue; }
            u--;
            p -= step;
            if (step > 0) unitAt[p] = u;
        }
        for (var i = 0; i < words.Count; i++)
        {
            if (starts[i] >= reading.Length || i > 0 && starts[i] == starts[i - 1] || unitAt[starts[i]] < 0) continue;
            var at = units[unitAt[starts[i]]].Start;
            while (at > 0 && char.GetUnicodeCategory(original[at - 1]) is UnicodeCategory.OpenPunctuation or UnicodeCategory.InitialQuotePunctuation) at--;
            found[i] = at;
        }
        return found;
    }

    private enum Kind { Kana, Double, Long, Kanji, Latin, Mark }

    private sealed record Unit(int Start, Kind Kind, bool StartsWord, string Text, IReadOnlyList<string> Spelled)
    {
        private static readonly float[] KanjiCost = [1.5f, .3f, .05f, 0, .1f, .3f, .6f, .9f, 1.2f];

        public IEnumerable<(int Length, float Cost)> Readings(string reading, int at)
        {
            var left = reading.Length - at;
            switch (Kind)
            {
                case Kind.Mark:
                    yield return (0, 0);
                    break;
                case Kind.Latin:
                    yield return (0, 1);
                    if (left > 0 && reading[at] == char.ToLowerInvariant(Text[0])) yield return (1, 0);
                    break;
                case Kind.Kanji:
                    for (var length = 0; length < KanjiCost.Length && length <= left; length++) yield return (length, KanjiCost[length]);
                    break;
                case Kind.Double:
                    yield return (0, .5f);
                    if (left > 1 && (reading[at] == reading[at + 1] || reading[at] == 't' && reading[at + 1] == 'c')) yield return (1, 0);
                    if (string.CompareOrdinal(reading, at, "tsu", 0, 3) == 0) yield return (3, .3f);
                    break;
                case Kind.Long:
                    yield return (0, .1f);
                    if (at > 0 && left > 0 && (reading[at] == reading[at - 1] || reading[at - 1] == 'o' && reading[at] == 'u' || reading[at - 1] == 'e' && reading[at] == 'i'))
                        yield return (1, 0);
                    break;
                default:
                    yield return (0, Text is "う" or "お" or "い" ? .4f : 2);
                    foreach (var spelled in Spelled)
                        if (string.CompareOrdinal(reading, at, spelled, 0, spelled.Length) == 0) yield return (spelled.Length, 0);
                    break;
            }
        }
    }

    private static List<Unit> Units(string text)
    {
        var units = new List<Unit>(text.Length);
        var afterKanji = false;
        var afterMark = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var kana = c is >= '\u30A1' and <= '\u30F6' ? (char)(c - 0x60) : c;
            var start = i;
            Kind kind;
            IReadOnlyList<string> spelled = [];
            if (c == 'ー') kind = Kind.Long;
            else if (kana == 'っ') kind = Kind.Double;
            else if (Kana.TryGetValue(kana, out var single))
            {
                kind = Kind.Kana;
                spelled = single;
                if (i + 1 < text.Length && Small.TryGetValue(text[i + 1] is >= '\u30A1' and <= '\u30F6' ? (char)(text[i + 1] - 0x60) : text[i + 1], out var vowel)
                    && single[0].Length > 1)
                {
                    spelled = [.. single.SelectMany(s => new[] { s[..^1] + vowel, s[..^1] + "y" + vowel, s[..^1] + vowel.TrimStart('y') }).Distinct()];
                    i++;
                }
            }
            else if (IsJapanese(c) || char.IsDigit(c)) kind = Kind.Kanji;
            else if (char.IsAsciiLetter(c)) kind = Kind.Latin;
            else kind = Kind.Mark;
            units.Add(new Unit(start, kind, afterMark && kind != Kind.Mark || kind == Kind.Kanji && !afterKanji, kana.ToString(), spelled));
            afterKanji = kind == Kind.Kanji;
            afterMark = kind == Kind.Mark;
        }
        return units;
    }

    private static readonly Dictionary<char, string> Small = new()
    {
        ['ゃ'] = "ya", ['ゅ'] = "yu", ['ょ'] = "yo", ['ぁ'] = "a", ['ぃ'] = "i", ['ぅ'] = "u", ['ぇ'] = "e", ['ぉ'] = "o"
    };

    private static readonly Dictionary<char, string[]> Kana = BuildKana();

    private static Dictionary<char, string[]> BuildKana()
    {
        var kana = new Dictionary<char, string[]>();
        void Row(string characters, string spellings)
        {
            var spelled = spellings.Split(' ');
            for (var i = 0; i < characters.Length; i++) kana[characters[i]] = spelled[i].Split(',');
        }
        Row("あいうえお", "a i u e o");
        Row("かきくけこ", "ka ki ku ke ko");
        Row("がぎぐげご", "ga gi gu ge go");
        Row("さしすせそ", "sa shi,si su se so");
        Row("ざじずぜぞ", "za ji,zi zu ze zo");
        Row("たちつてと", "ta chi,ti tsu,tu te to");
        Row("だぢづでど", "da ji,di,zi zu,du,dzu de do");
        Row("なにぬねの", "na ni nu ne no");
        Row("はひふへほ", "ha,wa hi,i fu,hu,u he,e ho,o");
        Row("ばびぶべぼ", "ba bi bu be bo");
        Row("ぱぴぷぺぽ", "pa pi pu pe po");
        Row("まみむめも", "ma mi mu me mo");
        Row("やゆよ", "ya yu yo");
        Row("らりるれろ", "ra ri ru re ro");
        Row("わゐゑをん", "wa i,wi e,we o,wo n,m,nn");
        Row("ゔゕゖ", "vu,bu ka,ga ga,ka,ke");
        Row("ぁぃぅぇぉ", "a i u e o");
        Row("ゃゅょゎ", "ya yu yo wa");
        return kana;
    }
}
