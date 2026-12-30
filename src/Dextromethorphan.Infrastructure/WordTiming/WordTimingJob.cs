using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Audio;
using NAudio.Wave;

namespace Dextromethorphan.Infrastructure.WordTiming;

/// <summary>Times the words of one song, from the audio file to the finished lyrics.</summary>
internal static class WordTimingJob
{
    private static readonly TimeSpan LongestSong = TimeSpan.FromMinutes(15);

    public static async Task<string> RunAsync(string folder, Track track, string lyrics, bool useGraphics, Action<WordTimingProgress> progress, Action<string> warn, CancellationToken cancellationToken)
    {
        progress(new(WordTimingStage.Preparing, 0));
        // Checked by the process that is about to load them.
        await WordTimingFolder.VerifyAsync(folder, cancellationToken).ConfigureAwait(false);
        var pronunciations = Pronunciations.Load(Path.Combine(folder, WordTimingFolder.Dictionary), Path.Combine(folder, WordTimingFolder.LetterToSound));
        // Before the slow part: lyrics it cannot follow should say so at once.
        var text = LyricsToTime.Read(lyrics, pronunciations);
        if (!text.Lines.Any()) throw new WordTimingException("None of these lines could be read. Japanese needs the reader that comes with Windows, which this PC may not have.");

        var vocals = VocalFeatures.HalveRate(Isolate(folder, track, useGraphics, progress, warn, cancellationToken));
        progress(new(WordTimingStage.Matching, .96));
        var mel = VocalFeatures.Mel(vocals, out var frames);
        var heard = HeardVocals.From(WordTimingModels.HearSounds(folder, mel, frames, cancellationToken), vocals);
        var times = text.Lines.Select(line => WordAligner.Align(heard, line)).ToArray();
        if (times.All(line => line is null)) throw new WordTimingException("The words could not be matched to the singing.");
        progress(new(WordTimingStage.Matching, 1));
        return text.Write(times);
    }

    private static float[] Isolate(string folder, Track track, bool useGraphics, Action<WordTimingProgress> progress, Action<string> warn, CancellationToken cancellationToken)
    {
        var (left, right) = Decode(track, cancellationToken);
        void Report(double done) => progress(new(WordTimingStage.Listening, .05 + .9 * done));
        Report(0);
        try { return WordTimingModels.IsolateVocals(folder, left, right, useGraphics, Report, cancellationToken); }
        catch (Exception exception) when (useGraphics && exception is not (OperationCanceledException or WordTimingException))
        {
            warn("The graphics card could not be used: " + exception.Message);
            Report(0);
            return WordTimingModels.IsolateVocals(folder, left, right, false, Report, cancellationToken);
        }
    }

    internal static (float[] Left, float[] Right) Decode(Track track, CancellationToken cancellationToken)
    {
        if (WaveformPeakService.IsDsdTrack(track)) throw new WordTimingException("DSD songs can't be timed.");
        using var decoded = AudioDecoderFactory.Open(track);
        var length = decoded.SourceInfo.Duration;
        if (length > LongestSong) throw new WordTimingException("Songs longer than 15 minutes can't be timed.");
        var format = WaveFormat.CreateIeeeFloatWaveFormat(SeparatorSpectrogram.SampleRate, 2);
        var provider = AudioDecoderFactory.Normalize(decoded, format);
        var most = (int)(LongestSong.TotalSeconds + 5) * format.SampleRate;
        var left = new float[Math.Clamp((int)(length.TotalSeconds * format.SampleRate) + format.SampleRate, format.SampleRate, most)];
        var right = new float[left.Length];
        var buffer = new float[1 << 15];
        var count = 0;
        while (count < most && provider.Read(buffer, 0, buffer.Length) is > 0 and var read)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frames = Math.Min(read / 2, most - count);
            if (count + frames > left.Length)
            {
                var grown = Math.Min(most, Math.Max(count + frames, left.Length * 2));
                Array.Resize(ref left, grown);
                Array.Resize(ref right, grown);
            }
            for (var i = 0; i < frames; i++)
            {
                left[count + i] = float.IsFinite(buffer[i * 2]) ? buffer[i * 2] : 0;
                right[count + i] = float.IsFinite(buffer[i * 2 + 1]) ? buffer[i * 2 + 1] : 0;
            }
            count += frames;
        }
        if (count < format.SampleRate) throw new WordTimingException("The song could not be read.");
        Array.Resize(ref left, count);
        Array.Resize(ref right, count);
        return (left, right);
    }
}
