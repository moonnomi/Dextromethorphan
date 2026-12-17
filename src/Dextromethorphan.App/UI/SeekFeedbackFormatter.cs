using System;
using System.Collections.Generic;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.UI;

internal static class SeekFeedbackFormatter
{
    public static string FormatTimestamp(TimeSpan position)
    {
        var clamped = position < TimeSpan.Zero ? TimeSpan.Zero : position;
        return clamped.ToString(clamped.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss");
    }

    public static AudioChapter? FindActiveChapter(
        TimeSpan position,
        IEnumerable<AudioChapter>? chapters)
    {
        if (chapters is null) return null;
        var clamped = position < TimeSpan.Zero ? TimeSpan.Zero : position;
        AudioChapter? active = null;
        var bestStart = TimeSpan.MinValue;
        foreach (var chapter in chapters)
        {
            if (chapter.Start <= clamped
                && chapter.Start >= bestStart
                && (chapter.End <= chapter.Start || clamped < chapter.End || chapter.End == chapter.Start))
            {
                bestStart = chapter.Start;
                active = chapter;
            }
        }
        return active;
    }

    public static PlaybackBookmark? FindNearbyBookmark(
        TimeSpan position,
        TimeSpan duration,
        IEnumerable<PlaybackBookmark>? bookmarks)
    {
        if (bookmarks is null) return null;
        var clamped = position < TimeSpan.Zero ? TimeSpan.Zero : position;
        var toleranceSeconds = Math.Clamp(duration.TotalSeconds * 0.015, 1.5, 8.0);
        PlaybackBookmark? nearest = null;
        var bestDistance = double.MaxValue;
        foreach (var bookmark in bookmarks)
        {
            var distance = Math.Abs((bookmark.Position - clamped).TotalSeconds);
            if (distance <= toleranceSeconds && distance < bestDistance)
            {
                bestDistance = distance;
                nearest = bookmark;
            }
        }
        return nearest;
    }

    public static string FormatAutomationStatus(
        TimeSpan position,
        TimeSpan duration,
        IEnumerable<AudioChapter>? chapters,
        IEnumerable<PlaybackBookmark>? bookmarks)
    {
        var timestamp = FormatTimestamp(position);
        var chapter = FindActiveChapter(position, chapters);
        var bookmark = FindNearbyBookmark(position, duration, bookmarks);

        var chapterText = chapter is not null && !string.IsNullOrWhiteSpace(chapter.Title)
            ? chapter.Title.Trim()
            : null;
        var bookmarkText = bookmark is not null
            ? (string.IsNullOrWhiteSpace(bookmark.Name) ? bookmark.PositionText : bookmark.Name.Trim())
            : null;

        if (chapterText is not null && bookmarkText is not null)
            return $"{timestamp} · {chapterText} · Bookmark: {bookmarkText}";
        if (chapterText is not null)
            return $"{timestamp} · {chapterText}";
        if (bookmarkText is not null)
            return $"{timestamp} · Bookmark: {bookmarkText}";
        return timestamp;
    }

    public static string FormatHoverTooltip(
        TimeSpan position,
        TimeSpan duration,
        IEnumerable<AudioChapter>? chapters,
        IEnumerable<PlaybackBookmark>? bookmarks) =>
        $"{FormatAutomationStatus(position, duration, chapters, bookmarks)} · right-click for bookmarks and playback options";
}
