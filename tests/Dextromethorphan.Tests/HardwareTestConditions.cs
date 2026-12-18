namespace Dextromethorphan.Tests;

/// <summary>
/// Centralizes opt-in predicates and skip reasons for xunit v3 hardware tests.
/// </summary>
public static class HardwareTestConditions
{
    public const string AudioHardwareEnvironmentVariable =
        "DEXTROMETHORPHAN_RUN_AUDIO_HARDWARE_TESTS";

    public const string CrossfadeHardwareEnvironmentVariable =
        "DEXTROMETHORPHAN_RUN_CROSSFADE_TEST";

    public const string AudioHardwareSkipReason =
        "Hardware audio test disabled. Set DEXTROMETHORPHAN_RUN_AUDIO_HARDWARE_TESTS=1 on Windows to run.";

    public const string CrossfadeHardwareSkipReason =
        "WASAPI crossfade hardware test disabled. Set DEXTROMETHORPHAN_RUN_CROSSFADE_TEST=1 on Windows to run.";

    public static bool IsAudioHardwareEnabled =>
        IsOptInEnabled(
            Environment.GetEnvironmentVariable(AudioHardwareEnvironmentVariable),
            OperatingSystem.IsWindows());

    public static bool IsCrossfadeHardwareEnabled =>
        IsOptInEnabled(
            Environment.GetEnvironmentVariable(CrossfadeHardwareEnvironmentVariable),
            OperatingSystem.IsWindows());

    public static bool IsOptInEnabled(string? environmentValue, bool isWindows) =>
        isWindows && string.Equals(environmentValue, "1", StringComparison.Ordinal);
}
