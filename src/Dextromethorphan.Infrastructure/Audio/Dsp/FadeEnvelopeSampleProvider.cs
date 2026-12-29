using NAudio.Wave;

namespace Dextromethorphan.Infrastructure.Audio.Dsp;

public sealed class FadeEnvelopeSampleProvider(ISampleProvider source, Func<(TimeSpan Position, TimeSpan Duration)> clock, Func<bool>? blockAlreadyCrossfaded = null) : ISampleProvider
{
    private double _fadeInSeconds;
    private double _fadeOutSeconds;

    public WaveFormat WaveFormat => source.WaveFormat;
    public double FadeInSeconds
    {
        get => Volatile.Read(ref _fadeInSeconds);
        set => Volatile.Write(ref _fadeInSeconds, value);
    }
    public double FadeOutSeconds
    {
        get => Volatile.Read(ref _fadeOutSeconds);
        set => Volatile.Write(ref _fadeOutSeconds, value);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        var fadeIn = Volatile.Read(ref _fadeInSeconds);
        var fadeOut = Volatile.Read(ref _fadeOutSeconds);
        var fadeInEnabled = double.IsFinite(fadeIn) && fadeIn > 0;
        var fadeOutEnabled = double.IsFinite(fadeOut) && fadeOut > 0;
        if (!fadeInEnabled && !fadeOutEnabled)
            return source.Read(buffer, offset, count);

        var before = clock();
        var read = source.Read(buffer, offset, count);
        // Crossfade gains already shape both sources. Applying the outgoing
        // track's final fade to their sum would silence the incoming track too.
        if (read == 0 || blockAlreadyCrossfaded?.Invoke() == true) return read;
        var after = clock();
        // Between fades the entire monotonic block has gain one.
        if (before.Duration == after.Duration && before.Position <= after.Position &&
            (!fadeInEnabled || before.Position.TotalSeconds >= fadeIn) &&
            (!fadeOutEnabled || before.Duration <= TimeSpan.Zero || (before.Duration - after.Position).TotalSeconds >= fadeOut))
            return read;
        var channels = WaveFormat.Channels;
        var frames = read / channels;
        for (var frame = 0; frame < frames; frame++)
        {
            var fraction = frames <= 1 ? 1d : frame / (double)(frames - 1);
            var position = before.Position <= after.Position
                ? before.Position + ((after.Position - before.Position) * fraction)
                : after.Position;
            var envelope = 1d;
            if (fadeInEnabled) envelope = Math.Min(envelope, position.TotalSeconds / fadeIn);
            if (fadeOutEnabled && before.Duration > TimeSpan.Zero)
                envelope = Math.Min(envelope, Math.Max(0, (before.Duration - position).TotalSeconds / fadeOut));
            envelope = Math.Clamp(envelope, 0, 1);
            if (envelope >= 1d) continue;
            for (var channel = 0; channel < channels; channel++) buffer[offset + (frame * channels) + channel] *= (float)envelope;
        }
        return read;
    }
}
