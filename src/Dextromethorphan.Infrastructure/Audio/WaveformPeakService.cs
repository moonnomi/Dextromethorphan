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

    internal static long BucketEnd(int bucket, long frames, int bars) =>
        bucket >= bars - 1 ? long.MaxValue : (long)(((Int128)(bucket + 1) * frames + bars - 1) / bars);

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

        var accumulator = new PeakAccumulator(barCount, totalFrames);
        accumulator.Add(interleavedSamples, channels);
        return accumulator.Peaks;
    }

    private struct PeakAccumulator(int barCount, long expectedFrames)
    {
        public float[] Peaks { get; } = new float[barCount];
        private long _frameIndex;
        private int _bucket;
        private long _nextFrame = BucketEnd(0, expectedFrames, barCount);

        public void Add(ReadOnlySpan<float> buffer, int channels)
        {
            // First frame of the next bar is ceil((bucket+1) * frames / bars).
            // Allow empty bars on short clips and place extra frames in the last one.
            var readFrames = buffer.Length / channels;
            for (var f = 0; f < readFrames;)
            {
                while (_frameIndex >= _nextFrame)
                    _nextFrame = BucketEnd(++_bucket, expectedFrames, Peaks.Length);
                var frames = (int)Math.Min(readFrames - f, _nextFrame - _frameIndex);
                var peak = Peaks[_bucket];
                var end = (f + frames) * channels;
                for (var sample = f * channels; sample < end; sample++)
                {
                    var value = MathF.Abs(buffer[sample]);
                    if (float.IsFinite(value) && value > peak) peak = value;
                }
                Peaks[_bucket] = Math.Min(peak, 1f);
                _frameIndex += frames;
                f += frames;
            }
        }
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
            var accumulator = new PeakAccumulator(barCount, expectedFrames);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var readSamples = provider.Read(buffer, 0, buffer.Length);
                if (readSamples <= 0) break;
                accumulator.Add(buffer.AsSpan(0, readSamples), channels);
            }
            return accumulator.Peaks;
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
