using System.Diagnostics;
using Dextromethorphan.Core.Models;
using NAudio.Wave;

namespace Dextromethorphan.Infrastructure.Audio;

public sealed record AudioFileProbeResult(bool Succeeded, string Decoder, string Format,
    double DurationSeconds, int HeadBytes, int TailBytes, double ElapsedMilliseconds, string? Error,
    SourcePcmProbe? SourcePcm = null);

public sealed record SourcePcmProbe(long Samples, double Rms, double Peak, long NearFullScale, long NonFiniteSamples);

/// <summary>Short read-only decoder probe. Does not access the active playback decoder.</summary>
public static class AudioFileProbe
{
    private static readonly SemaphoreSlim Worker = new(1, 1);
    public static async Task<AudioFileProbeResult> RunAsync(Track track, CancellationToken cancellationToken = default)
    {
        if (!await Worker.WaitAsync(0, cancellationToken))
            return new(false, "", "", 0, 0, 0, 0, "Another decoder test is still running.");
        try
        {
            return await Task.Run(() =>
            {
                var timer = Stopwatch.StartNew();
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var decoded = AudioDecoderFactory.Open(track);
                    var reader = decoded.Reader;
                    var buffer = new byte[Math.Clamp(reader.WaveFormat.AverageBytesPerSecond, 4096, 1048576)];
                    cancellationToken.ThrowIfCancellationRequested();
                    var head = reader.Read(buffer, 0, buffer.Length);
                    cancellationToken.ThrowIfCancellationRequested();
                    var tail = 0;
                    if (reader.CanSeek && reader.TotalTime.TotalSeconds > 2)
                    {
                        reader.CurrentTime = reader.TotalTime - TimeSpan.FromSeconds(1);
                        cancellationToken.ThrowIfCancellationRequested();
                        tail = reader.Read(buffer, 0, buffer.Length);
                    }
                    SourcePcmProbe? sourcePcm = null;
                    if (head > 0 && reader.CanSeek && reader is not (DsfDopWaveStream or DffDopWaveStream))
                    {
                        try
                        {
                            reader.Position = 0;
                            sourcePcm = MeasurePcm(new PcmWaveToSampleProvider(reader, decoded.WaveSubFormat), cancellationToken);
                        }
                        catch (NotSupportedException) { }
                    }
                    return new AudioFileProbeResult(head > 0, decoded.Decoder, reader.WaveFormat.ToString(),
                        reader.TotalTime.TotalSeconds, head, tail, timer.Elapsed.TotalMilliseconds,
                        head > 0 ? null : "Decoder returned no audio at the start.", sourcePcm);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    return new AudioFileProbeResult(false, "", "", 0, 0, 0, timer.Elapsed.TotalMilliseconds,
                        $"{error.GetType().Name}: {error.Message}");
                }
            }, cancellationToken);
        }
        finally { Worker.Release(); }
    }

    private static SourcePcmProbe MeasurePcm(ISampleProvider source, CancellationToken token)
    {
        var channels = source.WaveFormat.Channels;
        var block = new float[1024 * channels];
        var maximum = (long)source.WaveFormat.SampleRate * channels;
        long count = 0, fullScale = 0, invalid = 0;
        double energy = 0, peak = 0;
        while (count < maximum)
        {
            token.ThrowIfCancellationRequested();
            var read = source.Read(block, 0, (int)Math.Min(maximum - count, block.Length));
            if (read == 0) break;
            for (var i = 0; i < read; i++)
            {
                var sample = (double)block[i];
                if (!double.IsFinite(sample)) { invalid++; continue; }
                var magnitude = Math.Abs(sample);
                if (magnitude >= .9999) fullScale++;
                peak = Math.Max(peak, magnitude);
                energy += sample * sample;
            }
            count += read;
        }
        return new(count, Math.Sqrt(energy / Math.Max(1, count - invalid)), peak, fullScale, invalid);
    }
}
