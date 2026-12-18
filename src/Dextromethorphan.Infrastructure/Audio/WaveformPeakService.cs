using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Models;
using NAudio.Wave;

namespace Dextromethorphan.Infrastructure.Audio;

/// <summary>
/// Offline PCM peak generator for optional seek-bar waveform overlays. Uses a
/// separate bounded decoder so active audio playback is never disturbed, honors
/// CUE segment boundaries, and excludes native/DoP DSD tracks.
/// </summary>
public sealed class WaveformPeakService : IWaveformService
{
    public const int DefaultBarCount = 160;
    private const int ChunkFrames = 4096;

    private readonly WaveformCacheStore _cache;
    private readonly IApplicationLog? _log;
    private readonly SemaphoreSlim _decodeGate = new(1, 1);
    private volatile bool _disposed;

    public WaveformPeakService(
        WaveformCacheStore cache,
        IApplicationLog? applicationLog = null)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _log = applicationLog;
    }

    public int DecodeCountForDiagnostics { get; private set; }

    public async Task<WaveformPeaks?> GetWaveformAsync(
        Track track,
        int barCount = DefaultBarCount,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(track);
        if (_disposed || barCount < 1) return null;
        cancellationToken.ThrowIfCancellationRequested();

        if (IsDsdTrack(track))
            return null;

        var mediaPath = track.EffectiveMediaPath;
        if (string.IsNullOrWhiteSpace(mediaPath))
            return null;

        FileInfo fileInfo;
        try
        {
            fileInfo = new FileInfo(mediaPath);
            if (!fileInfo.Exists) return null;
        }
        catch
        {
            return null;
        }

        var normalizedBars = Math.Clamp(barCount, 16, 1024);
        var cacheKey = WaveformCacheStore.ComputeCacheKey(
            track,
            fileInfo.Length,
            fileInfo.LastWriteTimeUtc.Ticks,
            normalizedBars);

        if (_cache.TryGet(cacheKey, normalizedBars, out var cached))
            return new WaveformPeaks(cached, normalizedBars, cacheKey);

        await _decodeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed) return null;

            if (_cache.TryGet(cacheKey, normalizedBars, out cached))
                return new WaveformPeaks(cached, normalizedBars, cacheKey);

            var peaks = await Task.Run(
                    () => DecodeTrackPeaks(track, normalizedBars, cancellationToken),
                    cancellationToken)
                .ConfigureAwait(false);
            if (peaks is null) return null;

            cancellationToken.ThrowIfCancellationRequested();
            _cache.Save(cacheKey, peaks);
            DecodeCountForDiagnostics++;
            return new WaveformPeaks(peaks, normalizedBars, cacheKey);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            _log?.Write(
                ApplicationLogLevel.Warning,
                "waveform",
                "waveform-decode-failed",
                new Dictionary<string, object?> { ["track"] = mediaPath },
                exception);
            return null;
        }
        finally
        {
            _decodeGate.Release();
        }
    }

    public void InvalidateCache() => _cache.Clear();

    public static bool IsDsdTrack(Track track)
    {
        if (AudioDecoderFactory.IsDsdPath(track.EffectiveMediaPath))
            return true;

        var codec = track.Codec;
        return !string.IsNullOrWhiteSpace(codec)
               && (codec.Contains("DSD", StringComparison.OrdinalIgnoreCase)
                   || codec.Contains("DoP", StringComparison.OrdinalIgnoreCase));
    }

    public static float[] ComputePeaksFromSamples(
        ReadOnlySpan<float> interleavedSamples,
        int channels,
        int barCount)
    {
        if (channels < 1 || barCount < 1 || interleavedSamples.IsEmpty)
            return barCount > 0 ? new float[barCount] : [];

        var totalFrames = interleavedSamples.Length / channels;
        if (totalFrames <= 0)
            return new float[barCount];

        var peaks = new float[barCount];
        for (var frame = 0; frame < totalFrames; frame++)
        {
            var bucket = (int)Math.Min(barCount - 1, ((long)frame * barCount) / totalFrames);
            var baseOffset = frame * channels;
            var framePeak = 0f;
            for (var ch = 0; ch < channels; ch++)
            {
                var sample = MathF.Abs(interleavedSamples[baseOffset + ch]);
                if (float.IsFinite(sample) && sample > framePeak)
                    framePeak = Math.Clamp(sample, 0f, 1f);
            }

            if (framePeak > peaks[bucket])
                peaks[bucket] = framePeak;
        }

        return peaks;
    }

    private static float[]? DecodeTrackPeaks(
        Track track,
        int barCount,
        CancellationToken cancellationToken)
    {
        using var decoded = AudioDecoderFactory.Open(track);
        if (decoded.IsDsd || AudioDecoderFactory.IsDsdReader(decoded.Reader))
            return null;

        ISampleProvider provider = new PcmWaveToSampleProvider(
            decoded.Reader,
            decoded.WaveSubFormat);
        var channels = Math.Max(1, provider.WaveFormat.Channels);
        var sampleRate = Math.Max(1, provider.WaveFormat.SampleRate);
        var totalSeconds = decoded.Reader.TotalTime.TotalSeconds;
        var expectedFrames = totalSeconds > 0
            ? Math.Max(1L, (long)Math.Round(totalSeconds * sampleRate))
            : 0L;

        var buffer = new float[ChunkFrames * channels];

        if (expectedFrames > 0)
        {
            var peaks = new float[barCount];
            long frameIndex = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var readSamples = provider.Read(buffer, 0, buffer.Length);
                if (readSamples <= 0) break;

                var readFrames = readSamples / channels;
                for (var f = 0; f < readFrames; f++)
                {
                    var bucket = (int)Math.Min(barCount - 1, (frameIndex * barCount) / expectedFrames);
                    var frameOffset = f * channels;
                    var framePeak = 0f;
                    for (var ch = 0; ch < channels; ch++)
                    {
                        var sample = MathF.Abs(buffer[frameOffset + ch]);
                        if (float.IsFinite(sample) && sample > framePeak)
                            framePeak = Math.Clamp(sample, 0f, 1f);
                    }

                    if (framePeak > peaks[bucket])
                        peaks[bucket] = framePeak;

                    frameIndex++;
                }
            }

            return frameIndex > 0 ? peaks : new float[barCount];
        }

        // Unknown-duration fallback: summarize each 4096-frame chunk and fold into barCount.
        var chunkPeaks = new List<float>(256);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var readSamples = provider.Read(buffer, 0, buffer.Length);
            if (readSamples <= 0) break;

            var chunkMax = 0f;
            for (var i = 0; i < readSamples; i++)
            {
                var sample = MathF.Abs(buffer[i]);
                if (float.IsFinite(sample) && sample > chunkMax)
                    chunkMax = Math.Clamp(sample, 0f, 1f);
            }
            chunkPeaks.Add(chunkMax);
        }

        if (chunkPeaks.Count == 0)
            return new float[barCount];

        var folded = new float[barCount];
        for (var i = 0; i < chunkPeaks.Count; i++)
        {
            var bucket = (int)Math.Min(barCount - 1, ((long)i * barCount) / chunkPeaks.Count);
            if (chunkPeaks[i] > folded[bucket])
                folded[bucket] = chunkPeaks[i];
        }
        return folded;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _decodeGate.Dispose();
    }
}
