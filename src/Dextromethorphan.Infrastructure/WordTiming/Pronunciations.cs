using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Dextromethorphan.Infrastructure.WordTiming;

/// <summary>
/// Turns English words into the sounds the word model listens for: from the CMU dictionary,
/// or from a small letter-to-sound network for words it does not hold.
/// </summary>
internal sealed partial class Pronunciations
{
    /// <summary>The model's sounds in order. A space between words is 39 and "nothing yet" is 40.</summary>
    internal static readonly string[] Sounds =
    [
        "AA", "AE", "AH", "AO", "AW", "AY", "B", "CH", "D", "DH", "EH", "ER", "EY", "F", "G", "HH", "IH", "IY", "JH", "K",
        "L", "M", "N", "NG", "OW", "OY", "P", "R", "S", "SH", "T", "TH", "UH", "UW", "V", "W", "Y", "Z", "ZH"
    ];
    public const int Space = 39, Blank = 40, Classes = 41;
    private static readonly Dictionary<string, byte> SoundIndex =
        Sounds.Select((sound, index) => (sound, index)).ToDictionary(pair => pair.sound, pair => (byte)pair.index);

    private readonly Dictionary<string, byte[]> _words;
    private readonly LetterToSound? _guess;

    [GeneratedRegex("[^a-z']")]
    private static partial Regex OtherThanLetters();

    internal Pronunciations(Dictionary<string, byte[]> words, LetterToSound? guess = null) => (_words, _guess) = (words, guess);

    public static Pronunciations Load(string dictionaryPath, string letterToSoundPath)
    {
        using var reader = new StreamReader(dictionaryPath, Encoding.Latin1);
        return new Pronunciations(ReadDictionary(reader), LetterToSound.Load(letterToSoundPath));
    }

    /// <summary>Reads every published layout of the CMU dictionary. The first pronunciation of a word wins.</summary>
    internal static Dictionary<string, byte[]> ReadDictionary(TextReader reader)
    {
        var words = new Dictionary<string, byte[]>(140_000, StringComparer.Ordinal);
        var sounds = new List<byte>(24);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line.StartsWith(";;;", StringComparison.Ordinal)) continue;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var word = parts[0].ToLowerInvariant();
            var variant = word.IndexOf('(');
            if (variant > 0) word = word[..variant];
            if (words.ContainsKey(word)) continue;
            sounds.Clear();
            foreach (var part in parts.AsSpan(1))
            {
                if (part[0] == '#') break;
                if (SoundIndex.TryGetValue(part.TrimEnd('0', '1', '2'), out var sound)) sounds.Add(sound);
            }
            if (sounds.Count > 0) words[word] = [.. sounds];
        }
        return words;
    }

    internal static string Clean(string word)
    {
        var plain = new StringBuilder(word.Length);
        foreach (var c in word.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                plain.Append(c is '’' or '‘' ? '\'' : char.ToLowerInvariant(c));
        return OtherThanLetters().Replace(plain.ToString(), "").Trim('\'');
    }

    public bool Knows(string word) => Find(Clean(word)) is not null;

    /// <summary>Empty when the word holds nothing that can be sung, such as a number or a dash.</summary>
    public byte[] Of(string word)
    {
        var clean = Clean(word);
        return clean.Length == 0 ? [] : Find(clean) ?? Guess(clean);
    }

    private byte[]? Find(string clean) =>
        clean.Length == 0 ? null
        : _words.TryGetValue(clean, out var sounds) || _words.TryGetValue(clean.Replace("'", ""), out sounds) ? sounds
        : null;

    private byte[] Guess(string clean) => _guess is null || clean.Length > 40 ? []
        : [.. _guess.Read(clean).Select(sound => sound.TrimEnd('0', '1', '2')).Where(SoundIndex.ContainsKey).Select(sound => SoundIndex[sound])];

    internal static byte Index(string sound) => SoundIndex[sound];
}

/// <summary>The recurrent network of g2p_en, small enough to run directly.</summary>
internal sealed class LetterToSound
{
    private const int Hidden = 256, Embedding = 256;
    private static readonly string[] Output =
    [
        "<pad>", "<unk>", "<s>", "</s>", "AA0", "AA1", "AA2", "AE0", "AE1", "AE2", "AH0", "AH1", "AH2", "AO0", "AO1", "AO2", "AW0", "AW1", "AW2",
        "AY0", "AY1", "AY2", "B", "CH", "D", "DH", "EH0", "EH1", "EH2", "ER0", "ER1", "ER2", "EY0", "EY1", "EY2", "F", "G", "HH",
        "IH0", "IH1", "IH2", "IY0", "IY1", "IY2", "JH", "K", "L", "M", "N", "NG", "OW0", "OW1", "OW2", "OY0", "OY1", "OY2", "P", "R", "S", "SH",
        "T", "TH", "UH0", "UH1", "UH2", "UW", "UW0", "UW1", "UW2", "V", "W", "Y", "Z", "ZH"
    ];

    private readonly float[] _letters, _sounds, _outputWeights, _outputBias;
    private readonly Cell _encoder, _decoder;

    private LetterToSound(Func<string, int, float[]> read)
    {
        _letters = read("enc_emb", 29 * Embedding);
        _sounds = read("dec_emb", Output.Length * Embedding);
        _outputWeights = read("fc_w", Output.Length * Hidden);
        _outputBias = read("fc_b", Output.Length);
        _encoder = new Cell("enc", read);
        _decoder = new Cell("dec", read);
    }

    public static LetterToSound Load(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        return new LetterToSound((name, length) => ReadArray(archive, name, length));
    }

    private static float[] ReadArray(ZipArchive archive, string name, int length)
    {
        var entry = archive.GetEntry(name + ".npy") ?? throw new InvalidDataException($"{name} is missing.");
        if (entry.Length > 16 * 1024 * 1024) throw new InvalidDataException($"{name} is too large.");
        using var stream = entry.Open();
        using var copy = new MemoryStream((int)entry.Length);
        stream.CopyTo(copy);
        var bytes = copy.GetBuffer().AsSpan(0, (int)copy.Length);
        if (bytes.Length < 10 || bytes[0] != 0x93 || bytes[6] != 1) throw new InvalidDataException($"{name} is not a version 1 array.");
        var header = 10 + BitConverter.ToUInt16(bytes[8..]);
        var description = Encoding.ASCII.GetString(bytes[10..header]);
        if (!description.Contains("'<f4'") || !description.Contains("'fortran_order': False") || bytes.Length - header != length * 4)
            throw new InvalidDataException($"{name} has an unexpected layout.");
        return System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes[header..]).ToArray();
    }

    public List<string> Read(string word)
    {
        var state = new float[Hidden];
        foreach (var c in word)
            _encoder.Step(_letters.AsSpan((c is >= 'a' and <= 'z' ? c - 'a' + 3 : 1) * Embedding, Embedding), state);
        _encoder.Step(_letters.AsSpan(2 * Embedding, Embedding), state);
        var sounds = new List<string>();
        var previous = 2;
        for (var i = 0; i < 20; i++)
        {
            _decoder.Step(_sounds.AsSpan(previous * Embedding, Embedding), state);
            var best = 0;
            var highest = float.NegativeInfinity;
            for (var j = 0; j < Output.Length; j++)
            {
                var score = _outputBias[j] + System.Numerics.Tensors.TensorPrimitives.Dot(_outputWeights.AsSpan(j * Hidden, Hidden), state);
                if (score > highest) (highest, best) = (score, j);
            }
            if (best == 3) break;
            sounds.Add(Output[best]);
            previous = best;
        }
        return sounds;
    }

    private sealed class Cell(string name, Func<string, int, float[]> read)
    {
        private readonly float[] _input = read(name + "_w_ih", 3 * Hidden * Embedding), _state = read(name + "_w_hh", 3 * Hidden * Hidden);
        private readonly float[] _inputBias = read(name + "_b_ih", 3 * Hidden), _stateBias = read(name + "_b_hh", 3 * Hidden);

        public void Step(ReadOnlySpan<float> input, float[] state)
        {
            Span<float> next = stackalloc float[Hidden];
            for (var i = 0; i < Hidden; i++)
            {
                var reset = Sigmoid(FromInput(i, input) + FromState(i, state));
                var update = Sigmoid(FromInput(Hidden + i, input) + FromState(Hidden + i, state));
                var candidate = MathF.Tanh(FromInput(2 * Hidden + i, input) + reset * FromState(2 * Hidden + i, state));
                next[i] = (1 - update) * candidate + update * state[i];
            }
            next.CopyTo(state);
        }

        private float FromInput(int row, ReadOnlySpan<float> input) =>
            _inputBias[row] + System.Numerics.Tensors.TensorPrimitives.Dot(_input.AsSpan(row * Embedding, Embedding), input);
        private float FromState(int row, float[] state) =>
            _stateBias[row] + System.Numerics.Tensors.TensorPrimitives.Dot(_state.AsSpan(row * Hidden, Hidden), state);
        private static float Sigmoid(float x) => 1 / (1 + MathF.Exp(-x));
    }
}
