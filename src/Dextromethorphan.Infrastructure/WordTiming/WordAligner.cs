namespace Dextromethorphan.Infrastructure.WordTiming;

/// <summary>One line to time. A word without sounds takes its time from its neighbours.</summary>
internal sealed record SungLine(double Start, double Next, IReadOnlyList<byte[]> Words);

internal readonly record struct WordTime(double Start, double End, double Confidence);

/// <summary>What the word model heard: a score per sound for every frame, and whether anyone was singing.</summary>
internal sealed class HeardVocals(float[] scores, bool[] voiced)
{
    /// <summary>Seconds per frame.</summary>
    public const double Step = 768d / VocalFeatures.SampleRate;
    public int Frames => voiced.Length;
    public double Duration => Frames * Step;
    public bool IsVoiced(int frame) => voiced[frame];
    public float Score(int frame, int sound) => scores[frame * Pronunciations.Classes + sound];

    public static HeardVocals From(float[] scores, float[] vocals)
    {
        var frames = scores.Length / Pronunciations.Classes;
        var levels = new double[frames];
        for (var i = 0; i < frames; i++)
        {
            var from = Math.Min(i * 768, vocals.Length);
            var window = vocals.AsSpan(from, Math.Min(551, vocals.Length - from));
            double energy = 0;
            foreach (var sample in window) energy += sample * (double)sample;
            levels[i] = 10 * Math.Log10(energy / Math.Max(1, window.Length) + 1e-12);
        }
        var threshold = Percentile(levels, .95) - 28;
        return new HeardVocals(scores, Array.ConvertAll(levels, level => level > threshold));
    }

    private static double Percentile(double[] values, double fraction)
    {
        if (values.Length == 0) return 0;
        var sorted = values.Order().ToArray();
        var at = (sorted.Length - 1) * fraction;
        var low = (int)at;
        return low + 1 < sorted.Length ? sorted[low] + (sorted[low + 1] - sorted[low]) * (at - low) : sorted[low];
    }
}

/// <summary>
/// Finds the most likely moment for every sound of a line, in order. The line's own time says
/// where to look, so a mistake cannot spread to the lines after it.
/// </summary>
internal static class WordAligner
{
    private const double Before = .6, After = .1;
    private const float Floor = -7, GapCost = .2f, SilentSoundCost = 3;
    // A line this long is an instrumental passage with a line in front of it.
    private const double LongestLine = 90;

    public static WordTime[]? Align(HeardVocals heard, SungLine line)
    {
        var sounds = new List<byte>();
        var owners = new List<int>();
        for (var word = 0; word < line.Words.Count; word++)
        {
            if (line.Words[word].Length == 0) continue;
            if (sounds.Count > 0)
            {
                sounds.Add(Pronunciations.Space);
                owners.Add(-1);
            }
            foreach (var sound in line.Words[word])
            {
                sounds.Add(sound);
                owners.Add(word);
            }
        }
        var first = (int)(Math.Max(0, line.Start - Before) / HeardVocals.Step);
        var next = Math.Min(line.Next, line.Start + LongestLine);
        var last = Math.Min(heard.Frames, (int)(Math.Min(heard.Duration, next + After) / HeardVocals.Step));
        if (sounds.Count == 0 || last - first < sounds.Count + 2) return null;

        var path = Trace(heard, first, last - first, sounds, owners);
        var found = new (int First, int Last, double Score, int Count)[line.Words.Count];
        for (var i = 0; i < path.Length; i++)
        {
            var state = path[i];
            if ((state & 1) == 0 || owners[state / 2] is var owner && owner < 0) continue;
            ref var word = ref found[owner];
            if (word.Count == 0) word.First = i;
            word.Last = i;
            word.Score += heard.Score(first + i, sounds[state / 2]);
            word.Count++;
        }
        return Fill(found, first);
    }

    private static WordTime[] Fill((int First, int Last, double Score, int Count)[] found, int origin)
    {
        var words = new WordTime[found.Length];
        var known = Enumerable.Range(0, found.Length).Where(i => found[i].Count > 0).ToArray();
        double StartOf(int i) => (origin + found[i].First) * HeardVocals.Step;
        for (var i = 0; i < words.Length; i++)
        {
            if (found[i].Count > 0)
            {
                words[i] = new WordTime(StartOf(i), (origin + found[i].Last + 1) * HeardVocals.Step, Math.Exp(found[i].Score / found[i].Count));
                continue;
            }
            var before = Array.FindLastIndex(known, k => k < i);
            var after = before + 1;
            var start = before < 0 ? StartOf(known[0])
                : after == known.Length ? StartOf(known[before])
                : StartOf(known[before]) + (StartOf(known[after]) - StartOf(known[before])) * (i - known[before]) / (known[after] - known[before]);
            words[i] = new WordTime(start, start, 0);
        }
        return words;
    }

    // States alternate: nothing, sound, nothing, sound, … nothing.
    private static int[] Trace(HeardVocals heard, int origin, int frames, List<byte> sounds, List<int> owners)
    {
        var states = sounds.Count * 2 + 1;
        var labels = new int[states];
        var between = new bool[states];
        var skippable = new bool[states];
        for (var j = 0; j < states; j++)
        {
            var sound = j / 2;
            if ((j & 1) == 1)
            {
                labels[j] = sounds[sound];
                between[j] = sounds[sound] == Pronunciations.Space;
                // The pause between two different sounds may be left out.
                skippable[j] = j >= 2 && labels[j] != labels[j - 2];
            }
            else
            {
                labels[j] = Pronunciations.Blank;
                between[j] = sound > 0 && sound < sounds.Count && owners[sound - 1] != owners[sound];
            }
        }

        float Cost(int frame, int state)
        {
            var score = Math.Max(heard.Score(origin + frame, labels[state]), Floor);
            var voiced = heard.IsVoiced(origin + frame);
            if (between[state]) return voiced ? score - GapCost : score;
            return !voiced && (state & 1) == 1 ? score - SilentSoundCost : score;
        }

        var steps = new byte[frames * states];
        var best = new double[states];
        var following = new double[states];
        Array.Fill(best, -1e9);
        best[0] = Cost(0, 0);
        best[1] = Cost(0, 1);
        for (var frame = 1; frame < frames; frame++)
        {
            for (var j = 0; j < states; j++)
            {
                var highest = best[j];
                byte step = 0;
                if (j >= 1 && best[j - 1] > highest) (highest, step) = (best[j - 1], 1);
                if (skippable[j] && best[j - 2] > highest) (highest, step) = (best[j - 2], 2);
                following[j] = highest + Cost(frame, j);
                steps[frame * states + j] = step;
            }
            (best, following) = (following, best);
        }
        var path = new int[frames];
        var state = best[^1] >= best[^2] ? states - 1 : states - 2;
        for (var frame = frames - 1; frame >= 0; frame--)
        {
            path[frame] = state;
            state -= steps[frame * states + state];
        }
        return path;
    }
}
