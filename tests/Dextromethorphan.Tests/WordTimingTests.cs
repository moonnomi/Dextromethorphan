using Dextromethorphan.Core.Lyrics;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.WordTiming;

namespace Dextromethorphan.Tests;

public sealed class WordTimingTests
{
    private const string Dictionary = """
        ;;; a comment
        HELLO  HH AH0 L OW1
        hello(2) HH EH0 L OW1
        world W ER1 L D # place
        DON'T 1 D OW1 N T
        you Y UW1
        """;

    private static Pronunciations Sounds => new(Pronunciations.ReadDictionary(new StringReader(Dictionary)));
    private static string Spell(byte[] sounds) => string.Join(' ', sounds.Select(sound => Pronunciations.Sounds[sound]));

    [Fact]
    public void ATimeAfterTheLastWordEndsItInsteadOfAddingAnEmptyWord()
    {
        var lyrics = LrcParser.Parse("[offset:500]\n[00:10.00] <00:10.20>one <00:10.80>two <00:11.50>\n[00:20.00] <00:20.10>three");
        var words = lyrics.Lines[0].Words;
        Assert.Equal(["one ", "two "], words.Select(word => word.Text));
        Assert.Equal(TimeSpan.FromSeconds(11.3), words[0].End);
        Assert.Equal(TimeSpan.FromSeconds(12), words[1].End);
        Assert.Null(Assert.Single(lyrics.Lines[1].Words).End);
        // A line that holds only one time is still a word, not an end.
        Assert.Single(LrcParser.Parse("[00:01.00]<00:01.00>").Lines[0].Words);
    }

    [Fact]
    public void TheDictionaryIsReadInEveryPublishedLayout()
    {
        Assert.Equal("HH AH L OW", Spell(Sounds.Of("Hello,")));
        Assert.Equal("W ER L D", Spell(Sounds.Of("wörld!")));
        Assert.Equal("D OW N T", Spell(Sounds.Of("“Don’t”")));
        Assert.Empty(Sounds.Of("1999"));
        Assert.Empty(Sounds.Of("—"));
        Assert.False(Sounds.Knows("—"));
    }

    [Fact]
    public void TheSeparatorsSpectrogramCanBeTurnedBackIntoTheSameSound()
    {
        const int length = SeparatorSpectrogram.PieceLength;
        var random = new Random(3);
        float[] left = new float[length], right = new float[length], back = new float[length];
        for (var i = 0; i < length; i++)
        {
            left[i] = MathF.Sin(i * .031f) * .4f + (random.NextSingle() - .5f) * .1f;
            right[i] = MathF.Sin(i * .007f) * .3f;
        }
        var spectrogram = new SeparatorSpectrogram();
        var spectrum = new float[4 * SeparatorSpectrogram.Bins * SeparatorSpectrogram.Frames];
        spectrogram.Forward(left, right, spectrum);
        spectrogram.AddInverse(spectrum, back);
        // The model keeps neither the topmost frequency nor what lies past the ends.
        for (var i = 4096; i < length - 4096; i += 7) Assert.InRange(back[i] - (left[i] + right[i]) / 2, -2e-3f, 2e-3f);
    }

    [Theory]
    [InlineData(SeparatorSpectrogram.PieceLength)]
    [InlineData(SeparatorSpectrogram.PieceLength + 1)]
    [InlineData(10_000_000)]
    public void PiecesCoverTheWholeSong(int length)
    {
        var starts = WordTimingModels.Starts(length);
        Assert.Equal(0, starts[0]);
        Assert.Equal(length, starts[^1] + SeparatorSpectrogram.PieceLength);
        Assert.All(starts.Zip(starts.Skip(1)), pair => Assert.InRange(pair.Second - pair.First, 1, SeparatorSpectrogram.PieceLength - 1));
    }

    [Fact]
    public void NoiseFromABrokenGraphicsDriverIsNotBelieved()
    {
        var song = Enumerable.Range(0, 1000).Select(i => MathF.Sin(i)).ToArray();
        WordTimingModels.CheckBelievable(song, song);
        Assert.Throws<InvalidDataException>(() => WordTimingModels.CheckBelievable(song, song.Select(sample => sample * 3e4f).ToArray()));
        Assert.Throws<InvalidDataException>(() => WordTimingModels.CheckBelievable(song, song.Select(_ => float.NaN).ToArray()));
    }

    [Fact]
    public void WordsAreFoundWhereTheirSoundsAre()
    {
        // "hello 1999 world": sung from frame 40, a rest, then again from frame 90.
        const int frames = 200;
        var scores = new float[frames * Pronunciations.Classes];
        Array.Fill(scores, -9);
        var sung = Enumerable.Repeat(Pronunciations.Blank, frames).ToArray();
        void Sing(string word, int from) { foreach (var sound in Sounds.Of(word)) { sung[from] = sung[from + 1] = sound; from += 4; } }
        Sing("hello", 40);
        Sing("world", 90);
        for (var i = 0; i < frames; i++) scores[i * Pronunciations.Classes + sung[i]] = -.01f;
        var heard = new HeardVocals(scores, [.. Enumerable.Range(0, frames).Select(i => i is >= 40 and < 56 or >= 90 and < 106)]);

        var words = WordAligner.Align(heard, new SungLine(1, 6, [Sounds.Of("hello"), Sounds.Of("1999"), Sounds.Of("world")]));
        Assert.NotNull(words);
        Assert.InRange(words[0].Start / HeardVocals.Step, 39.5, 40.5);
        Assert.InRange(words[2].Start / HeardVocals.Step, 89.5, 90.5);
        Assert.InRange(words[1].Start, words[0].Start + .1, words[2].Start - .1);
        Assert.Equal(0, words[1].Confidence);

        Assert.Null(WordAligner.Align(heard, new SungLine(1, 1.05, [.. Enumerable.Repeat(Sounds.Of("hello"), 6)])));
        Assert.Null(WordAligner.Align(heard, new SungLine(500, 510, [Sounds.Of("hello")])));
        Assert.Null(WordAligner.Align(heard, new SungLine(1, 6, [Sounds.Of("1999")])));
    }

    [Theory]
    [InlineData("陰にそっと隠れようがいいんじゃない？", "kage ni sotto kakureyou ga ii n ja nai?", "陰|に|そっと|隠れよう|が|いい|ん|じゃ|ない？")]
    [InlineData("何かを指針にして、動き始める歯車", "nanika o shishin ni shite, ugokihajimeru haguruma", "何か|を|指針|に|して、|動き始める|歯車")]
    [InlineData("「私は」東京ラーメン", "watashi wa toukyou raamen", "「私|は」|東京|ラーメン")]
    [InlineData("いっそ、行っておくれよ", "isso, itte o kure yo", "いっそ、|行って|お|くれ|よ")]
    [InlineData("Baby 大好き", "baby daisuki", "Baby |大好き")]
    public void RomajiFindsItsPlaceInTheJapanese(string original, string romaji, string expected)
    {
        var places = Romaji.Locate(original, romaji.Split(' '));
        var cuts = places.OfType<int>().Where(place => place > 0).Distinct().Order().Append(original.Length);
        var from = 0;
        var pieces = new List<string>();
        foreach (var cut in cuts) { pieces.Add(original[from..cut]); from = cut; }
        Assert.Equal(expected, string.Join('|', pieces));
    }

    [Theory]
    [InlineData("声がする / koe ga suru", "声がする", "koe ga suru")]
    [InlineData("上昇 | Joushou", "上昇", "Joushou")]
    [InlineData("koe／声", "声", "koe")]
    [InlineData("either / or", null, null)]
    [InlineData("朝/夜", null, null)]
    public void JapaneseWithRomajiIsSplit(string text, string? original, string? reading)
    {
        var halves = LyricsToTime.Split(text);
        Assert.Equal(original, halves?.Original);
        Assert.Equal(reading, halves?.Reading);
    }

    [Fact]
    public void TimedLyricsReadBackWithTheSameWords()
    {
        const string source = "[ti:Song]\n[offset:1000]\n[00:01.00]Hello world\n[00:01.00][tr]Halo dunia\n[00:05.00]\n[00:06.00]you   you";
        var text = LyricsToTime.Read(source, Sounds);
        var lines = text.Lines.ToArray();
        Assert.Equal([2, 7], lines.Select(line => line.Start));
        Assert.Equal(6, lines[0].Next);

        var timed = LrcParser.Parse(text.Write([[new(2.1, 2.5, 1), new(2.6, 3.25, 1)], null]));
        Assert.Equal("Song", timed.Metadata["ti"]);
        Assert.Equal(["Hello world", "Halo dunia", "♪", "you   you"], timed.Lines.Select(line => line.Text));
        Assert.Equal([LyricLineRole.Primary, LyricLineRole.Translation, LyricLineRole.Instrumental, LyricLineRole.Primary], timed.Lines.Select(line => line.Role));
        Assert.Equal([2.1, 2.6], timed.Lines[0].Words.Select(word => word.Start.TotalSeconds));
        Assert.Equal(3.25, timed.Lines[0].Words[1].End!.Value.TotalSeconds);
        Assert.Empty(timed.Lines[3].Words);
        Assert.False(LyricsToTime.CanTime(timed));
        Assert.True(LyricsToTime.CanTime(LrcParser.Parse(source)));
        Assert.False(LyricsToTime.CanTime(LrcParser.Parse("Hello world\nyou")));
        Assert.Null(LyricsToTime.Problem(LrcParser.Parse(source)));
        Assert.Contains("another language", LyricsToTime.Problem(LrcParser.Parse("[00:01.00]Привет\n[00:02.00]мир")));
    }

    [Fact]
    public void JapaneseAndItsRomajiAreTimedTogether()
    {
        var text = LyricsToTime.Read("[00:01.00]声がする / koe ga suru\n[00:04.00]", Sounds);
        var line = Assert.Single(text.Lines);
        Assert.Equal("K OW EH", Spell(line.Words[0]));
        var timed = LrcParser.Parse(text.Write([[new(1, 1.5, 1), new(1.5, 2, 1), new(2, 3, 1)]])).Lines;
        Assert.Equal(["声がする", "koe ga suru", "♪"], timed.Select(l => l.Text));
        Assert.Equal(LyricLineRole.Romanization, timed[1].Role);
        Assert.Equal(["声", "が", "する"], timed[0].Words.Select(word => word.Text));
        Assert.Equal(timed[1].Words.Select(word => word.Start), timed[0].Words.Select(word => word.Start));
    }

    [Fact]
    public void LanguagesItCannotFollowAreRefusedAtOnce()
    {
        Assert.Throws<WordTimingException>(() => LyricsToTime.Read("[00:01.00]Aku cinta kau dan dia\n[00:04.00]selamanya untukmu kasih", Sounds));
        // Chinese has the kanji but no kana.
        const string chinese = "[00:01.00]月亮代表我的心\n[00:04.00]你問我愛你有多深";
        Assert.NotNull(LyricsToTime.Problem(LrcParser.Parse(chinese)));
        Assert.Empty(LyricsToTime.Read(chinese, Sounds).Lines);
        Assert.Null(LyricsToTime.Problem(LrcParser.Parse("[00:01.00]声がする\n[00:04.00]夜明け")));
    }

    [Theory]
    [InlineData("とうきょう", "toukyou")]
    [InlineData("いって", "itte")]
    [InlineData("まっちゃ", "matcha")]
    [InlineData("ラーメン", "raamen")]
    [InlineData("しゃしん", "shashin")]
    [InlineData("ファイティング", "faitingu")]
    [InlineData("チェリー", "cherii")]
    [InlineData("なぁ", "naa")]
    public void KanaIsSpelledAsRomaji(string kana, string expected)
    {
        Assert.Equal(expected, JapaneseReader.Spell(kana));
        Assert.True(Romaji.Fits(expected));
    }

    [Fact]
    public void WordsAreJoinedAndParticlesStandAlone()
    {
        // As Windows cuts 私は東京へ行ってBaby: endings come apart, and Latin letters are pieces of their own.
        const string line = "私は東京へ行ってBaby's 夢";
        var words = JapaneseReader.Join(line,
        [
            (0, 1, "わたし", true), (1, 1, "は", false), (2, 2, "とうきょう", true), (4, 1, "へ", false), (5, 1, "い", true), (6, 2, "って", false),
            (8, 4, "Ｂａｂｙ", true), (12, 1, "’", true), (13, 1, "ｓ", true), (14, 1, "　", true), (15, 1, "ゆめ", true)
        ]);
        Assert.Equal(["watashi", "wa", "toukyou", "e", "itte", "Baby's", "yume"], words.Select(word => word.Text));
        Assert.Equal([0, 1, 2, 4, 5, 8, 15], words.Select(word => word.Start));
        Assert.False(words[5].IsJapanese);
    }

    [Fact]
    public void JapaneseWithoutRomajiGetsItAndKeepsItsTranslation()
    {
        Assert.SkipWhen(JapaneseReader.Read(["声"])[0] is null, "This PC has no Japanese reader.");
        var text = LyricsToTime.Read("[00:01.00]声がする / I can hear your voice\n[00:04.00]夜明け / Daybreak comes", Sounds);
        Assert.Equal(2, text.Lines.Count());
        var timed = LrcParser.Parse(text.Write([.. text.Lines.Select(line => Enumerable.Range(0, line.Words.Count).Select(i => new WordTime(line.Start + i * .5, line.Start + i * .5 + .4, 1)).ToArray())])).Lines;
        Assert.Equal(["声がする", "koe ga suru", "I can hear your voice", "夜明け", "yoake", "Daybreak comes"], timed.Select(line => line.Text));
        Assert.Equal([LyricLineRole.Primary, LyricLineRole.Romanization, LyricLineRole.Translation], timed.Take(3).Select(line => line.Role));
        Assert.Equal(["声", "が", "する"], timed[0].Words.Select(word => word.Text));
        Assert.Equal(timed[1].Words.Select(word => word.Start), timed[0].Words.Select(word => word.Start));
    }

    [Fact]
    public async Task TheHelperProcessStartsAndReportsBack()
    {
        var folder = Directory.CreateTempSubdirectory("word-timing-").FullName;
        try
        {
            var track = new Track { Path = Path.Combine(folder, "曲.flac"), Title = "Song" };
            var stages = new List<WordTimingProgress>();
            // It gets as far as looking for the files, which are not there.
            var refused = await Assert.ThrowsAsync<WordTimingException>(() => WordTimingHelper.TimeAsync(folder, track, "[00:01.00]声\n[00:02.00]Hello", true,
                new Reports(stages.Add), _ => { }, TestContext.Current.CancellationToken));
            Assert.Contains(WordTimingFolder.Runtime, refused.Message);
            Assert.Equal(WordTimingStage.Preparing, Assert.Single(stages).Stage);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WordTimingHelper.TimeAsync(folder, track, "", true, null, _ => { }, new CancellationToken(true)));
        }
        finally { Directory.Delete(folder, true); }
    }

    private sealed class Reports(Action<WordTimingProgress> report) : IProgress<WordTimingProgress> { public void Report(WordTimingProgress value) => report(value); }

    [Fact]
    public async Task OnlyTheExpectedFilesAreAccepted()
    {
        var folder = Directory.CreateTempSubdirectory("word-timing-").FullName;
        try
        {
            Assert.Equal(WordTimingFilesState.Missing, WordTimingFolder.Inspect(Path.Combine(folder, "nowhere")).State);
            foreach (var item in WordTimingFolder.Items)
            {
                await using var file = File.Create(Path.Combine(folder, item.Name));
                file.SetLength(item.Length);
            }
            Assert.Equal(WordTimingFilesState.Ready, WordTimingFolder.Inspect(folder).State);
            // The right size is not enough to be run.
            await Assert.ThrowsAsync<WordTimingException>(() => WordTimingFolder.VerifyAsync(folder, TestContext.Current.CancellationToken));
            await File.WriteAllTextAsync(Path.Combine(folder, WordTimingFolder.Runtime), "x", TestContext.Current.CancellationToken);
            var damaged = WordTimingFolder.Inspect(folder);
            Assert.Equal(WordTimingFilesState.Damaged, damaged.State);
            Assert.Equal([WordTimingFolder.Runtime], damaged.Problems);
        }
        finally { Directory.Delete(folder, true); }
    }
}
