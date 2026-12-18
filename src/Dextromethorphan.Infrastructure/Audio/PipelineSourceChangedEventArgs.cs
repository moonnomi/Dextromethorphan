using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Audio.Dsp;

namespace Dextromethorphan.Infrastructure.Audio;

internal sealed class PipelineSourceChangedEventArgs(
    Track? previousTrack,
    Track? currentTrack,
    SoundTouchSampleProvider? currentTempo,
    double overlapSeconds,
    DecodedSourceInfo? sourceInfo) : EventArgs
{
    public Track? PreviousTrack { get; } = previousTrack;
    public Track? CurrentTrack { get; } = currentTrack;
    public SoundTouchSampleProvider? CurrentTempo { get; } = currentTempo;
    public double OverlapSeconds { get; } = overlapSeconds;
    public DecodedSourceInfo? SourceInfo { get; } = sourceInfo;
}
