using System.Globalization;
using System.Text;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.ViewModels;

internal sealed record DiscordLyricBlock(string Text, TimeSpan Until);

internal sealed partial class LyricPlaybackTimeline
{
    private BlockCache? _discordBlock;

    // The window is on the source clock. One small cache covers repeated UI
    // ticks and seeks within the same uninterrupted lyric section and window.
    internal DiscordLyricBlock? DiscordBlockAt(TimeSpan position, int seconds, TimeSpan duration)
    {
        seconds = DiscordPresenceOptions.NormalizeLyricBlockSeconds(seconds);
        if (position < TimeSpan.Zero || (duration > TimeSpan.Zero && position >= duration)) return null;
        if (_discordBlock is { } cached && cached.Seconds == seconds && cached.Duration == duration &&
            cached.From <= position && position < cached.Until) return cached.Block;

        var target = FindGroup(position);
        if (target < 0 || ActivePrimary(target, position) is not { } active) return null;
        var width = TimeSpan.TicksPerSecond * seconds;
        var boundary = position.Ticks - position.Ticks % width;
        var start = TimeSpan.FromTicks(boundary);
        var end = TimeSpan.FromTicks(boundary + Math.Min(width, TimeSpan.MaxValue.Ticks - boundary));
        if (duration > TimeSpan.Zero && duration < end) end = duration;

        // Do not pull lyrics across an instrumental group or a real timing gap
        // even when both sides happen to be in the same numbered window.
        var first = target;
        for (; first > 0 && _groups[first].Start > start; first--)
        {
            var previous = first - 1;
            if (ActivePrimary(previous, _groups[previous].Start) is not { } line ||
                (line.End is { } stop && stop < _groups[first].Start)) break;
        }
        var last = target;
        var lastLine = active;
        while (last + 1 < _groups.Length && _groups[last + 1].Start < end)
        {
            var next = last + 1;
            var nextStart = _groups[next].Start;
            if ((lastLine.End is { } stop && stop < nextStart) ||
                ActivePrimary(next, nextStart) is not { } nextLine) break;
            last = next;
            lastLine = nextLine;
        }
        var until = end;
        if (lastLine.End is { } lastEnd && lastEnd < until) until = lastEnd;
        if (last + 1 < _groups.Length && _groups[last + 1].Start < until) until = _groups[last + 1].Start;
        var from = _groups[first].Start > start ? _groups[first].Start : start;

        var text = Compose(includeCarry: true);
        // Keep a still-active carry-in alongside new cues when they all fit.
        // On actual overflow, give the new window's own words the space first.
        if (text.Overflowed && _groups[first].Start < start && _groups[last].Start >= start)
            text = Compose(includeCarry: false);

        var block = text.Finish() is { } value ? new DiscordLyricBlock(value, until) : null;
        _discordBlock = new(seconds, duration, from, until, block);
        return block;

        BlockText Compose(bool includeCarry)
        {
            var result = new BlockText();
            for (var groupIndex = first; groupIndex <= last; groupIndex++)
            {
                var group = _groups[groupIndex];
                if (!includeCarry && group.Start < start) continue;
                var at = groupIndex == target ? position : group.Start;
                for (var index = group.First; index < group.End; index++)
                {
                    var line = _lines[index].Line;
                    if (line.Role != LyricLineRole.Primary || !line.IsActive(at) || string.IsNullOrWhiteSpace(line.Text)) continue;
                    if (!result.Append(SelectTimedText(line, start, end))) return result;
                }
            }
            return result;
        }
    }

    private static string SelectTimedText(LyricLine line, TimeSpan start, TimeSpan end)
    {
        var words = line.Words;
        if (words.Count == 0 || (line.Start >= start && words.All(word => word.Start >= start && word.Start < end)))
            return line.Text;

        // Enhanced LRC can time pieces of a single line in separate windows.
        // Copy the original word fragments and punctuation, not an estimate of
        // when untimed words would have been sung.
        var selected = new StringBuilder(Math.Min(line.Text.Length, 128));
        var tagged = new StringBuilder(Math.Min(line.Text.Length, 128));
        for (var index = 0; index < words.Count; index++)
        {
            var word = words[index];
            var stop = word.End ?? (index + 1 < words.Count ? words[index + 1].Start : line.End ?? end);
            tagged.Append(word.Text);
            if (word.Start < end && (word.Start >= start || stop > start))
                selected.Append(word.Text);
        }

        // Enhanced LRC allows text before the first inline word timestamp.
        // Keep that literal intro in windows intersecting its cue-to-word span.
        var original = line.Text.AsSpan().Trim();
        var suffix = tagged.ToString().AsSpan().TrimEnd();
        if (suffix.IsEmpty) return line.Text;
        if (original.SequenceEqual(suffix.TrimStart())) return selected.ToString();
        if (!original.EndsWith(suffix, StringComparison.Ordinal)) return line.Text;
        return line.Start < end && words[0].Start > start
            ? string.Concat(original[..(original.Length - suffix.Length)], selected.ToString().AsSpan())
            : selected.ToString();
    }

    private sealed record BlockCache(int Seconds, TimeSpan Duration, TimeSpan From, TimeSpan Until, DiscordLyricBlock? Block);

    private sealed class BlockText
    {
        // Discord's RPC header specifies 128 bytes for state. In-client truncation
        // or presentation may be stricter. Keep the prefix and delimiters in the budget.
        private const int Budget = 128;
        private const string Note = "\u266A ";
        private const string LineBreak = " \u00B7 ";
        private const string Omitted = " \u2026";
        private readonly StringBuilder _text = new(Note, Budget);
        private int _bytes = Encoding.UTF8.GetByteCount(Note);
        private bool HasText => _text.Length > Note.Length;
        public bool Overflowed { get; private set; }

        /// <returns>False after reaching the byte cap. Overflow is never queued.</returns>
        public bool Append(string line)
        {
            var firstWord = true;
            var rest = line.AsSpan();
            while (rest.Length > 0)
            {
                var i = 0;
                while (i < rest.Length && IsSeparator(rest[i])) i++;
                rest = rest[i..];
                i = 0;
                while (i < rest.Length && !IsSeparator(rest[i])) i++;
                if (i == 0) break;
                var word = rest[..i];
                var between = !HasText ? "" : firstWord ? LineBreak : " ";
                var cost = Encoding.UTF8.GetByteCount(between) + Encoding.UTF8.GetByteCount(word);
                if (cost > Budget - _bytes)
                {
                    Overflowed = true;
                    // If the first token alone is wider than Discord's field (e.g.
                    // unspaced CJK), take a literal prefix of whole text elements.
                    // Otherwise leave the current word out entirely.
                    if (!HasText) AppendFirstTokenPrefix(word);
                    if (HasText && Encoding.UTF8.GetByteCount(Omitted) <= Budget - _bytes) _text.Append(Omitted);
                    return false;
                }
                _text.Append(between).Append(word);
                _bytes += cost;
                firstWord = false;
                rest = rest[i..];
            }
            return true;
        }

        public string? Finish() => HasText ? _text.ToString() : null;

        private void AppendFirstTokenPrefix(ReadOnlySpan<char> token)
        {
            var markerBytes = Encoding.UTF8.GetByteCount(Omitted);
            while (!token.IsEmpty)
            {
                var length = StringInfo.GetNextTextElementLength(token);
                var element = token[..length];
                var cost = Encoding.UTF8.GetByteCount(element);
                if (cost > Budget - _bytes - markerBytes) return;
                _text.Append(element);
                _bytes += cost;
                token = token[length..];
            }
        }

        private static bool IsSeparator(char value) => char.IsWhiteSpace(value) || char.IsControl(value);
    }
}
