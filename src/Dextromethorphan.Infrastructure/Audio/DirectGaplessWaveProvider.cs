using Dextromethorphan.Core.Models;
using NAudio.Wave;

namespace Dextromethorphan.Infrastructure.Audio;

/// <summary>Byte-exact concatenation for adjacent tracks with identical decoded PCM or DoP formats.</summary>
internal sealed class DirectGaplessWaveProvider : IWaveProvider, IDisposable
{
    private readonly object _sync = new();
    private readonly bool _isDsd;
    private Source _current;
    private Source? _next;
    private bool _completedRaised;
    private bool _disposed;
    private TimeSpan _lastPosition;
    private TimeSpan _lastDuration;

    public DirectGaplessWaveProvider(
        WaveStream initial,
        IDisposable owner,
        Track? track = null,
        bool? isDsd = null)
    {
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(owner);
        _isDsd = isDsd ?? AudioDecoderFactory.IsDsdReader(initial);
        _current = new Source(initial, owner, track);
        WaveFormat = initial.WaveFormat;
        _lastDuration = initial.TotalTime;
    }

    public WaveFormat WaveFormat { get; }
    public bool IsDsd => _isDsd;
    public Track? CurrentTrack { get { lock (_sync) return _current.Track; } }
    public Track? NextTrack { get { lock (_sync) return _next?.Track; } }
    public TimeSpan Position
    {
        get
        {
            lock (_sync)
            {
                if (_disposed) return _lastPosition;
                _lastPosition = _current.Stream.CurrentTime;
                return _lastPosition;
            }
        }
    }
    public TimeSpan Duration
    {
        get
        {
            lock (_sync)
            {
                if (_disposed) return _lastDuration;
                _lastDuration = _current.Stream.TotalTime;
                return _lastDuration;
            }
        }
    }
    public event EventHandler? SourceChanged;
    public event EventHandler? Completed;

    public bool CanQueue(WaveFormat format, bool isDsd = false) =>
        isDsd == _isDsd && SameFormat(WaveFormat, format);

    public void QueueNext(
        WaveStream? stream,
        IDisposable? owner = null,
        Track? track = null,
        bool? isDsd = null)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (stream is not null)
            {
                var nextIsDsd = isDsd ?? AudioDecoderFactory.IsDsdReader(stream);
                if (!CanQueue(stream.WaveFormat, nextIsDsd))
                    throw new ArgumentException("Direct gapless playback requires identical PCM or DoP formats.", nameof(stream));
                Retire(_next?.Owner);
                _next = new Source(stream, owner ?? stream, track);
            }
            else
            {
                Retire(_next?.Owner);
                _next = null;
            }
            _completedRaised = false;
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        lock (_sync)
        {
            if (_disposed) return 0;
            var written = 0;
            while (written < count)
            {
                var read = _current.Stream.Read(buffer, offset + written, count - written);
                written += read;
                if (read > 0) continue;
                if (_next is null) { RaiseCompleted(); break; }
                var previous = _current;
                var next = _next;
                _current = next;
                _next = null;
                _lastPosition = TimeSpan.Zero;
                _lastDuration = next.Stream.TotalTime;
                Retire(previous.Owner);
                SourceChanged?.Invoke(
                    this,
                    new PipelineSourceChangedEventArgs(previous.Track, next.Track, null, 0,
                        (next.Owner as DecodedAudio)?.SourceInfo));
            }
            return written;
        }
    }

    public void Seek(TimeSpan position)
    {
        lock (_sync)
        {
            if (_disposed) return;
            _current.Stream.CurrentTime = position < TimeSpan.Zero ? TimeSpan.Zero : position > _current.Stream.TotalTime ? _current.Stream.TotalTime : position;
            _lastPosition = _current.Stream.CurrentTime;
        }
    }

    private void RaiseCompleted()
    {
        if (_completedRaised) return;
        _completedRaised = true;
        Completed?.Invoke(this, EventArgs.Empty);
    }

    private static bool SameFormat(WaveFormat a, WaveFormat b)
    {
        if (a.SampleRate != b.SampleRate || a.BitsPerSample != b.BitsPerSample ||
            a.Channels != b.Channels || a.Encoding != b.Encoding || a.BlockAlign != b.BlockAlign ||
            a.AverageBytesPerSecond != b.AverageBytesPerSecond || a.ExtraSize != b.ExtraSize)
            return false;
        if (a.Encoding == WaveFormatEncoding.Extensible && a.ExtraSize < 22) return false;
        if (a.ExtraSize == 0) return true;

        // The same tag, width and channel count can mean float or integer PCM, or
        // a different speaker layout. NAudio may expose the extension only as raw
        // extra data, so compare its serialized fmt chunk, outside the render path.
        static byte[] FormatBytes(WaveFormat format)
        {
            using var bytes = new MemoryStream();
            using var writer = new BinaryWriter(bytes);
            format.Serialize(writer);
            return bytes.ToArray();
        }
        var left = FormatBytes(a);
        return left.Length >= sizeof(int) + 18 + a.ExtraSize
            && left.AsSpan().SequenceEqual(FormatBytes(b));
    }
    private static void Retire(IDisposable? owner)
    {
        if (owner is null) return;
        ThreadPool.QueueUserWorkItem(static state =>
        {
            try { ((IDisposable)state!).Dispose(); }
            catch { }
        }, owner);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                _lastPosition = _current.Stream.CurrentTime;
                _lastDuration = _current.Stream.TotalTime;
            }
            catch (ObjectDisposedException)
            {
            }
            _current.Owner.Dispose();
            _next?.Owner.Dispose();
            _next = null;
        }
    }

    private sealed record Source(WaveStream Stream, IDisposable Owner, Track? Track);
}
