using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.ViewModels;

internal sealed partial class LyricPlaybackTimeline
{
    private readonly IReadOnlyList<LyricLineViewModel> _lines;
    private readonly TimestampGroup[] _groups;
    private int _currentGroup = -1;
    private int _highlightGroup = -1;

    public LyricPlaybackTimeline(IReadOnlyList<LyricLineViewModel> lines)
    {
        _lines = lines;
        var groups = new List<TimestampGroup>();
        for (var first = 0; first < lines.Count;)
        {
            var start = lines[first].Line.Start;
            var end = first + 1;
            while (end < lines.Count && lines[end].Line.Start == start) end++;
            groups.Add(new TimestampGroup(start, first, end));
            first = end;
        }
        _groups = groups.ToArray();
    }

    public LyricLineViewModel? Update(TimeSpan position, bool animateWords)
    {
        var target = FindGroup(position);
        if (target > _currentGroup)
        {
            for (var index = Math.Max(0, _currentGroup); index < target; index++)
                SetInactive(index, past: true);
        }
        else if (target < _currentGroup)
        {
            for (var index = _currentGroup; index > target; index--)
                SetInactive(index, past: false);
        }
        _currentGroup = target;

        LyricLineViewModel? active = null;
        if (target >= 0)
        {
            var group = _groups[target];
            for (var index = group.First; index < group.End; index++)
            {
                var line = _lines[index];
                line.UpdatePosition(position, animateWords);
                if (line.IsActive && (active is null || line.Role == LyricLineRole.Primary))
                    active = line;
            }
        }

        var nextHighlight = active is null ? -1 : target;
        if (_highlightGroup != nextHighlight)
        {
            if (_highlightGroup >= 0) SetNeighbors(_highlightGroup, false);
            if (nextHighlight >= 0) SetNeighbors(nextHighlight, true);
            _highlightGroup = nextHighlight;
        }
        return active;
    }

    // Read the committed clock independently of UI seek previews. Do not change
    // the lyric list, its highlight, or its animation state when Discord samples it.
    internal LyricLine? PrimaryAt(TimeSpan position)
    {
        var target = FindGroup(position);
        return target < 0 ? null : ActivePrimary(target, position);
    }

    private LyricLine? ActivePrimary(int target, TimeSpan position)
    {
        var group = _groups[target];
        for (var i = group.First; i < group.End; i++)
        {
            var line = _lines[i].Line;
            if (line.Role == LyricLineRole.Primary && line.IsActive(position) && !string.IsNullOrWhiteSpace(line.Text))
                return line;
        }
        return null;
    }

    private int FindGroup(TimeSpan position)
    {
        if (_currentGroup >= 0
            && _groups[_currentGroup].Start <= position
            && (_currentGroup + 1 == _groups.Length || _groups[_currentGroup + 1].Start > position))
            return _currentGroup;

        var low = 0;
        var high = _groups.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (_groups[middle].Start <= position) low = middle + 1;
            else high = middle;
        }
        return low - 1;
    }

    private void SetInactive(int index, bool past)
    {
        var group = _groups[index];
        for (var line = group.First; line < group.End; line++) _lines[line].SetInactive(past);
    }

    private void SetNeighbors(int index, bool value)
    {
        if (index > 0)
        {
            var previous = _groups[index - 1];
            for (var line = previous.First; line < previous.End; line++) _lines[line].IsPrevious = value;
        }
        if (index + 1 < _groups.Length)
        {
            var next = _groups[index + 1];
            for (var line = next.First; line < next.End; line++) _lines[line].IsNext = value;
        }
    }

    private readonly record struct TimestampGroup(TimeSpan Start, int First, int End);
}
