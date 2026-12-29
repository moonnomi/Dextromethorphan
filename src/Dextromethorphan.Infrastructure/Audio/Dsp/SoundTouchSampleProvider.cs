using Dextromethorphan.Core.Models;
using NAudio.Wave;
using SoundTouch;

namespace Dextromethorphan.Infrastructure.Audio.Dsp;

/// <summary>
/// Pull-based NAudio adapter for SoundTouch's high-quality tempo and pitch
/// processor. One SoundTouch sample is one complete mono/stereo frame. Speed and
/// pitch may be turned while it plays; the caller keeps that apart from Read.
/// </summary>
public sealed class SoundTouchSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly SoundTouchProcessor _processor = new();
    private long _maximumOutputFrames;
    private float[] _inputBuffer = [];
    private bool _sourceEnded;
    private bool _flushed;
    private long _outputFrames;

    public SoundTouchSampleProvider(
        ISampleProvider source,
        long totalInputSamples,
        double speed,
        double pitchSemitones,
        bool preservePitch)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.WaveFormat.Channels is < 1 or > 2)
            throw new NotSupportedException(
                "SoundTouch tempo/pitch processing supports mono and stereo audio.");
        _source = source;
        WaveFormat = source.WaveFormat;
        _processor.SampleRate = WaveFormat.SampleRate;
        _processor.Channels = WaveFormat.Channels;
        _processor.SetSetting(SettingId.UseQuickSeek, 0);
        _processor.SetSetting(SettingId.UseAntiAliasFilter, 1);
        _processor.SetSetting(SettingId.AntiAliasFilterLength, 64);
        Tune(speed, pitchSemitones, preservePitch);
        _maximumOutputFrames = (long)Math.Ceiling(totalInputSamples / (double)WaveFormat.Channels / Speed);
    }

    /// <summary>Continues with new settings from the next frame; what remains is stretched to match.</summary>
    internal void Retune(double speed, double pitchSemitones, bool preservePitch)
    {
        var remaining = (_maximumOutputFrames - _outputFrames) * Speed;
        Tune(speed, pitchSemitones, preservePitch);
        _maximumOutputFrames = _outputFrames + (long)Math.Ceiling(remaining / Speed);
    }

    private void Tune(double speed, double pitchSemitones, bool preservePitch)
    {
        Speed = TuningRange.Speed(speed);
        PitchSemitones = Math.Clamp(pitchSemitones, -12, 12);
        PreservePitch = preservePitch;
        _processor.Rate = PreservePitch ? 1 : Speed;
        _processor.Tempo = PreservePitch ? Speed : 1;
        _processor.PitchSemiTones = PitchSemitones;
        InitialLatencyFrames = _processor.GetSetting(
            SettingId.InitialLatency);
        var nominalOutput = _processor.GetSetting(
            SettingId.NominalOutputSequence);
        AverageLatencyFrames = Math.Max(
            0,
            InitialLatencyFrames - nominalOutput / 2);
    }

    public WaveFormat WaveFormat { get; }
    public double Speed { get; private set; }
    public double PitchSemitones { get; private set; }
    public bool PreservePitch { get; private set; }
    public int InitialLatencyFrames { get; private set; }
    public int AverageLatencyFrames { get; private set; }
    public long MaximumOutputFrames => _maximumOutputFrames;
    public long OutputFrames => _outputFrames;
    public double ProcessingLatencyMilliseconds =>
        AverageLatencyFrames * 1000d / WaveFormat.SampleRate;

    public int Read(float[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (offset < 0 || count < 0 || offset + count > buffer.Length)
            throw new ArgumentOutOfRangeException(nameof(count));
        var channels = WaveFormat.Channels;
        var requestedFrames = count / channels;
        var remainingFrames = _maximumOutputFrames - _outputFrames;
        requestedFrames = (int)Math.Min(requestedFrames, remainingFrames);
        if (requestedFrames <= 0) return 0;

        var writtenFrames = 0;
        while (writtenFrames < requestedFrames)
        {
            var output = buffer.AsSpan(
                offset + writtenFrames * channels,
                (requestedFrames - writtenFrames) * channels);
            var received = _processor.ReceiveSamples(
                output,
                requestedFrames - writtenFrames);
            if (received > 0)
            {
                writtenFrames += received;
                continue;
            }
            if (_flushed) break;

            if (!_sourceEnded)
            {
                const int inputFrames = 4096;
                var required = inputFrames * channels;
                if (_inputBuffer.Length < required)
                    _inputBuffer = new float[required];
                var read = _source.Read(
                    _inputBuffer,
                    0,
                    required);
                if (read > 0)
                {
                    _processor.PutSamples(
                        _inputBuffer.AsSpan(0, read),
                        read / channels);
                    continue;
                }
                _sourceEnded = true;
            }

            _processor.Flush();
            _flushed = true;
        }
        _outputFrames += writtenFrames;
        return writtenFrames * channels;
    }
}
