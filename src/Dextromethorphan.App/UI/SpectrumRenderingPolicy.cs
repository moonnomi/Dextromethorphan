namespace Dextromethorphan.App.UI;

internal readonly record struct SpectrumDemandInputs(
    bool UserEnabled,
    bool IsSafeMode,
    bool MotionAllowed,
    bool IsLoaded,
    bool IsVisible,
    bool HasDrawableSpace,
    bool IsWindowMinimized,
    bool IsPlaying,
    bool IsAudioSupported,
    bool IsShuttingDown);

internal static class SpectrumRenderingPolicy
{
    public static bool ShouldRender(in SpectrumDemandInputs inputs) =>
        inputs.UserEnabled
        && !inputs.IsSafeMode
        && inputs.MotionAllowed
        && inputs.IsLoaded
        && inputs.IsVisible
        && inputs.HasDrawableSpace
        && !inputs.IsWindowMinimized
        && inputs.IsPlaying
        && inputs.IsAudioSupported
        && !inputs.IsShuttingDown;
}
