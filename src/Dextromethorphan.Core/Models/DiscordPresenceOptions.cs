using System.Globalization;

namespace Dextromethorphan.Core.Models;

/// <summary>Public metadata filters only. An application ID is public and isn't a Discord credential.</summary>
public sealed record DiscordPresenceOptions
{
    public const double MinimumUpdateDelaySeconds = .5;
    public const double MaximumUpdateDelaySeconds = 10;
    public const double DefaultUpdateDelaySeconds = 1;
    public const int MinimumLyricBlockSeconds = 5;
    public const int MaximumLyricBlockSeconds = 10;
    public const int DefaultLyricBlockSeconds = 5;

    public bool Enabled { get; init; }
    public string ApplicationId { get; init; } = "";
    public bool ShareTitle { get; init; } = true;
    public bool ShareArtist { get; init; } = true;
    public bool ShareAlbum { get; init; }
    public bool ShareTime { get; init; }
    public bool ShareArtwork { get; init; }
    public bool ShowArtworkFallback { get; init; }
    public bool ShareSyncedLyric { get; init; }
    public bool LyricBlocksEnabled { get; init; }
    public int LyricBlockSeconds { get; init; } = DefaultLyricBlockSeconds;
    public bool ShowGitHubButton { get; init; }
    public double UpdateDelaySeconds { get; init; } = DefaultUpdateDelaySeconds;

    public static string PublicId(string? input)
    {
        var text = input?.Trim();
        return text is { Length: >= 17 and <= 20 } && text[0] != '0' &&
               text.All(char.IsAsciiDigit) && ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _)
            ? text : "";
    }

    public static double NormalizeUpdateDelay(double seconds) =>
        double.IsFinite(seconds)
            ? Math.Round(Math.Clamp(seconds, MinimumUpdateDelaySeconds, MaximumUpdateDelaySeconds) * 2, MidpointRounding.AwayFromZero) / 2
            : DefaultUpdateDelaySeconds;

    public static int NormalizeLyricBlockSeconds(int seconds) =>
        Math.Clamp(seconds, MinimumLyricBlockSeconds, MaximumLyricBlockSeconds);

    public DiscordPresenceOptions Normalize()
    {
        var id = PublicId(ApplicationId);
        var delay = NormalizeUpdateDelay(UpdateDelaySeconds);
        var blockSeconds = NormalizeLyricBlockSeconds(LyricBlockSeconds);
        return id == ApplicationId && delay == UpdateDelaySeconds && blockSeconds == LyricBlockSeconds
            ? this : this with { ApplicationId = id, UpdateDelaySeconds = delay, LyricBlockSeconds = blockSeconds };
    }
}
