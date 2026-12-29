using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.UI.Focus;

/// <summary>
/// Lyrics that breathe. The sung line grows and glows, its words rise and light up as they are
/// sung, and the lines around it fall out of focus with distance. Each line hangs on its own
/// spring, so a change of line runs through the column rather than scrolling it.
/// Text and its blurs are drawn once into textures; every frame only moves and fades them.
/// </summary>
internal sealed class LivingLyrics : FrameworkElement
{
    private const double RestScale = .74;
    private const double Unsung = .36;
    private const double BreakSeconds = 3;
    private const double BrowseSeconds = 3.5;

    private readonly VisualCollection _layers;
    private ContainerVisual _stage = new();
    private ContainerVisual? _leaving;
    private double _leavingFor, _arrivingFor;
    private Row[] _rows = [];
    private int _first, _end;
    private bool _synced;
    private double _fontSize = 44, _laidOutWidth, _laidOutHeight, _total;
    private int _anchor = -1;
    private double _time, _browse, _browseLeft, _glow;
    private double _pixelsPerDip = 1;
    private Brush _tint = Brushes.White;
    private Color _tintColor = Colors.White;
    private Row? _hovered;
    private bool _placed;

    public LivingLyrics() => _layers = new VisualCollection(this) { _stage };

    internal event Action<LyricLineViewModel>? LineChosen;
    internal bool HasLines => _rows.Length > 0;
    internal double TextScale { get; set; } = 1;
    /// <summary>The colour of the glow, taken from the cover.</summary>
    internal Color Tint
    {
        get => _tintColor;
        set
        {
            // Mostly white: a strongly coloured glow would muddy the letters inside it.
            var c = Color.FromRgb((byte)(value.R * .45 + 140), (byte)(value.G * .45 + 140), (byte)(value.B * .45 + 140));
            if (Math.Abs(c.R - _tintColor.R) + Math.Abs(c.G - _tintColor.G) + Math.Abs(c.B - _tintColor.B) < 12) return;
            _tintColor = c;
            _tint = Freeze(new SolidColorBrush(c));
            for (var i = _first; i < _end; i++) _rows[i].DropGlow();
        }
    }

    protected override int VisualChildrenCount => _layers.Count;
    protected override Visual GetVisualChild(int index) => _layers[index];
    protected override HitTestResult HitTestCore(PointHitTestParameters p) => new PointHitTestResult(this, p.HitPoint);

    internal void SetLines(IReadOnlyList<LyricLineViewModel> lines)
    {
        if (_leaving is not null) _layers.Remove(_leaving);
        _leaving = _stage;
        _leavingFor = 0;
        _stage = new ContainerVisual { Opacity = 0 };
        _layers.Add(_stage);
        _arrivingFor = 0;
        _hovered = null;
        _browse = _browseLeft = 0;
        _anchor = -1;
        _placed = false;
        _laidOutWidth = 0;
        _synced = lines.Count > 0 && lines[0].IsSynced;
        var rows = new List<Row>(lines.Count + 1);
        // A long introduction gets its own breathing dots, like any other gap.
        if (_synced && lines[0].Line.Start.TotalSeconds > BreakSeconds + 1)
            rows.Add(new Row(null, 0, lines[0].Line.Start.TotalSeconds));
        rows.AddRange(lines.Select(line => new Row(line, line.Line.Start.TotalSeconds, line.Line.End?.TotalSeconds ?? double.PositiveInfinity)));
        _rows = [.. rows];
        _first = _end = 0;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        _browse -= e.Delta * _fontSize / 60;
        _browseLeft = BrowseSeconds;
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var hovered = _synced ? RowAt(e.GetPosition(this)) : null;
        if (ReferenceEquals(hovered, _hovered)) return;
        _hovered = hovered;
        Cursor = hovered is null ? null : Cursors.Hand;
    }

    protected override void OnMouseLeave(MouseEventArgs e) => _hovered = null;

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!_synced || RowAt(e.GetPosition(this)) is not { Line: { CanSeek: true } line }) return;
        _browseLeft = 0;
        LineChosen?.Invoke(line);
        e.Handled = true;
    }

    private Row? RowAt(Point point)
    {
        foreach (var row in _rows.AsSpan(_first, _end - _first))
            if (row.IsBuilt && !row.IsBreak && Math.Abs(point.Y - row.Y.Value - row.Height / 2) <= row.Height * row.Scale.Value / 2 + _fontSize * .10
                && point.X <= row.Width * row.Scale.Value + _fontSize)
                return row;
        return null;
    }

    /// <param name="progress">How far through the song, 0..1; drives lyrics that carry no timing.</param>
    internal void Step(double seconds, double position, double progress, MusicPulse pulse, bool moving)
    {
        if (_leaving is not null)
        {
            _leavingFor += seconds;
            _leaving.Opacity = Math.Min(_leaving.Opacity, Math.Max(0, 1 - _leavingFor / .28));
            if (_leavingFor >= .28) { _layers.Remove(_leaving); _leaving = null; }
        }
        if (_rows.Length == 0 || ActualWidth < 40 || ActualHeight < 40) return;
        if (_laidOutWidth != ActualWidth || _laidOutHeight != ActualHeight) Arrange();
        _arrivingFor += seconds;
        _stage.Opacity = moving ? Smooth((_arrivingFor - .15) / .6) : 1;
        if (moving) _time += seconds;
        _glow += (pulse.Voice - _glow) * (1 - Math.Exp(-seconds / .12));

        if (_browseLeft > 0)
        {
            _browseLeft -= seconds;
            if (_browseLeft <= 0) _browse = 0;
        }

        if (_synced) FindAnchor(position);
        double height = ActualHeight, eye = height * (_synced ? .42 : .5);
        double origin = _synced
            ? eye - (_anchor < 0 ? 0 : _rows[_anchor].Top + _rows[_anchor].Height / 2)
            : _total <= height * .84 ? (height - _total) / 2 : height * .16 - (_total - height * .68) * Math.Clamp(progress, 0, 1);
        if (_browse != 0)
        {
            double highest = height * .5, lowest = height * .5 - _total;
            _browse = Math.Clamp(_browse, origin - highest, origin - lowest);
        }
        var open = _anchor >= 0 && _rows[_anchor].IsBreak ? _fontSize * 1.2 : 0;

        // Use conservative bounds for overlapping secondary lines and breathing gaps.
        // Keep the exact per-row test below, including its asymmetric gap offsets.
        var first = 0;
        var end = _rows.Length;
        while (first < end)
        {
            var mid = (first + end) / 2;
            if (origin - _browse + _rows[mid].BottomThrough + open / 2 < -height * .35 - 1) first = mid + 1;
            else end = mid;
        }
        end = first;
        while (end < _rows.Length && origin - _browse + _rows[end].TopFrom - open / 2 < height * 1.35 + 1) end++;

        for (var i = _first; i < _end; i++)
        {
            if (i >= first && i < end) continue;
            var leaving = _rows[i];
            leaving.Y.Velocity = 0;
            if (leaving.IsBuilt) leaving.Release(_stage);
        }
        _first = first;
        _end = end;
        for (var i = first; i < end; i++)
        {
            var row = _rows[i];
            var active = _synced && i >= _anchor && _anchor >= 0 && row.Start == _rows[_anchor].Start && position >= row.Start && position < row.End;
            var distance = _anchor < 0 ? i + 1 : Math.Abs(_rows[i].Group - _rows[_anchor].Group);
            var target = origin - _browse + row.Top + (i > _anchor ? open / 2 : -open / 2) * (open > 0 && i != _anchor ? 1 : 0);
            // Near lines lead and far ones follow, which reads as one long, soft body.
            var pace = 11.5 / (1 + .10 * Math.Min(distance, 7) + (i > _anchor ? .10 : 0));
            if (!_placed || !moving) { row.Y.Value = target + (_placed || !moving ? 0 : 60 + 14 * Math.Min(distance, 10)); row.Y.Velocity = 0; }
            var visible = target > -height * .35 - row.Height && target < height * 1.35;
            if (!visible)
            {
                row.Y.Value = target;
                row.Y.Velocity = 0;
                if (row.IsBuilt) row.Release(_stage);
                continue;
            }
            if (!row.IsBuilt)
            {
                row.Build(_stage, _fontSize, _pixelsPerDip, _synced);
                row.Y.Value = _placed ? target : row.Y.Value;
                row.Scale.Value = row.RestScale(_synced);
            }
            row.Y.Step(target, seconds, pace, .86);
            var focus = active && !row.IsQuiet ? 1d : 0;
            if (moving) row.Focus.Step(focus, seconds, focus > row.Focus.Value ? 9 : 7, .95); else row.Focus.Value = focus;
            var lit = Math.Clamp(row.Focus.Value, 0, 1);
            var rest = row.RestScale(_synced);
            var scale = rest + (1 - rest) * row.Focus.Value;
            if (_synced && lit > 0 && moving) scale += lit * (.006 * Math.Sin(_time * 1.35) + .010 * pulse.Bass);
            row.Scale.Value = scale;

            // The float: slow, out of step between neighbours, and smaller than anyone would name.
            double drift = moving ? 1 : 0;
            double floatY = drift * _fontSize * .050 * Math.Sin(_time * .92 + i * .83);
            double floatX = drift * _fontSize * .040 * Math.Sin(_time * .61 + i * 1.27);

            double middle = row.Y.Value + row.Height / 2, y = middle - row.Height * scale / 2;
            double edge = Smooth(Math.Min(middle, height - middle) / (height * .20));
            double near = _browseLeft > 0 || ReferenceEquals(row, _hovered) ? 1 : 0;
            row.Near += (near - row.Near) * (1 - Math.Exp(-seconds / .12));
            double far = _synced ? Math.Min(distance, 6) : 0;
            double soft = _synced ? Math.Clamp(.30 + .26 * (far - 1), 0, 1) * (1 - lit) * (1 - row.Near) : 0;
            double present = _synced ? Math.Max(lit, Math.Max(row.Near * .95, Math.Clamp(1.10 - .13 * far, .34, 1))) : 1;
            row.Place(floatX, y + floatY, scale, present * edge, soft, _synced);
            row.Animate(position, seconds, _time, lit, _synced, _glow, _tint, _pixelsPerDip, moving);
        }
        _placed = true;
    }

    private void FindAnchor(double position)
    {
        var next = -1;
        // Rows are in time order. Start from the last answer; a song only rarely jumps back.
        var from = _anchor >= 0 && _rows[_anchor].Start <= position ? _anchor : 0;
        for (var i = from; i < _rows.Length && _rows[i].Start <= position; i++)
            if (next < 0 || _rows[i].Start > _rows[next].Start) next = i;
        // Before the first words, or in a pause too short to mark, stay with the nearest words.
        if (next < 0) next = 0;
        _anchor = next;
    }

    private void Arrange()
    {
        _laidOutWidth = ActualWidth;
        _laidOutHeight = ActualHeight;
        _pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        _fontSize = Math.Clamp(Math.Min(ActualHeight * .072, ActualWidth * .096), 18, 120) * Math.Clamp(TextScale, .6, 1.6);
        if (!_synced) _fontSize *= .60;
        double top = 0;
        var group = -1;
        double? start = null;
        foreach (var row in _rows)
        {
            if (row.IsBuilt) row.Release(_stage);
            if (start != row.Start || !_synced) { group++; start = row.Start; }
            row.Group = group;
            row.Arrange(_fontSize, ActualWidth, _pixelsPerDip, _synced);
            top += row.IsSecondary ? -_fontSize * .10 : 0;
            row.Top = top;
            top += row.Height + (row.IsBreak ? 0 : _fontSize * (_synced ? .46 : .42));
        }
        double bottom = 0, nextTop = double.PositiveInfinity;
        foreach (var row in _rows)
            row.BottomThrough = bottom = Math.Max(bottom, row.Top + row.Height);
        for (var i = _rows.Length - 1; i >= 0; i--)
            _rows[i].TopFrom = nextTop = Math.Min(nextTop, _rows[i].Top);
        _total = top;
    }

    private static double Smooth(double x) { x = Math.Clamp(x, 0, 1); return x * x * (3 - 2 * x); }
    private static T Freeze<T>(T value) where T : Freezable { value.Freeze(); return value; }

    internal static List<string> SplitWords(string text)
    {
        // Right-to-left text must be shaped as a whole; it lights up as one piece.
        if (text.Any(c => c is >= '\u0590' and <= '\u08FF' or >= '\uFB1D' and <= '\uFEFC')) return [text];
        var pieces = new List<string>();
        var from = 0;
        for (var i = 1; i < text.Length; i++)
        {
            char before = text[i - 1], here = text[i];
            var afterSpace = char.IsWhiteSpace(before) && !char.IsWhiteSpace(here);
            var unspaced = (IsUnspaced(here) || IsUnspaced(before)) && !char.IsWhiteSpace(here) && !char.IsPunctuation(here)
                && !IsOpening(before) && !char.IsSurrogate(here) && !IsSmallKana(here);
            if (!afterSpace && !unspaced) continue;
            pieces.Add(text[from..i]);
            from = i;
        }
        if (from < text.Length) pieces.Add(text[from..]);
        return pieces.Count > 0 ? pieces : [" "];
    }

    private static bool IsUnspaced(char c) => c is >= '\u3040' and <= '\u30FF' or >= '\u3400' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF' or >= '\uFF66' and <= '\uFF9F' or >= '\u0E00' and <= '\u0E7F';
    internal static bool CanBreakBetween(string before, string after) =>
        before.EndsWith(' ') || IsUnspaced(before[^1]) || IsUnspaced(after[0]);
    private static bool IsOpening(char c) => char.GetUnicodeCategory(c) is UnicodeCategory.OpenPunctuation or UnicodeCategory.InitialQuotePunctuation;
    // Never at the start of a line, and Thai marks never leave their letter.
    private static bool IsSmallKana(char c) => "ぁぃぅぇぉっゃゅょゎァィゥェォッャュョヮヵヶー々".Contains(c) || c is >= '\u0E00' and <= '\u0E7F';

    /// <summary>One word (or one syllable, or one character of a language without spaces).</summary>
    private sealed class Word(string text, double start, double end)
    {
        internal readonly string Text = text;
        internal readonly double Start = start, End = end;
        internal double X, Y, Width, Height;
        internal Spring Lift, Swell;
        internal double Glow;
        internal ContainerVisual? Host, GlowHost, Base, Bright, Wiped;
        internal LinearGradientBrush? Wipe;
        internal TranslateTransform? Move;
        internal ScaleTransform? Grow;
    }

    private sealed class Row(LyricLineViewModel? line, double start, double end)
    {
        private static readonly Typeface Face = new(new FontFamily("Segoe UI Variable Display, Segoe UI, Yu Gothic UI, Malgun Gothic, Microsoft YaHei UI"),
            FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        private static readonly Brush White = Freeze(new SolidColorBrush(Colors.White));
        private Word[] _words = [];
        private double _size;
        private bool _timed;
        private ContainerVisual? _root, _sharp, _soft;
        private MatrixTransform? _place;
        private bool _apart;
        private double _opacity, _rest;

        internal LyricLineViewModel? Line { get; } = line;
        internal double Start { get; } = start;
        internal double End { get; } = end;
        internal bool IsBreak => Line is null || Line.IsInstrumental;
        internal bool IsSecondary => Line?.IsSecondary == true;
        /// <summary>A pause too short, or of unknown length, to be worth announcing.</summary>
        internal bool IsQuiet => IsBreak && !(End - Start >= BreakSeconds && double.IsFinite(End));
        internal bool IsBuilt => _root is not null;
        internal int Group;
        internal double Top, Height, Width, Near, BottomThrough, TopFrom;
        internal Spring Y, Scale, Focus;

        internal double RestScale(bool synced) => synced ? LivingLyrics.RestScale : 1;

        internal void Arrange(double fontSize, double width, double dpi, bool synced)
        {
            _size = IsSecondary ? fontSize * .56 : fontSize;
            if (IsBreak)
            {
                Height = synced ? 0 : fontSize * .6;
                Width = fontSize * 3;
                _words = !synced ? [] : [.. Enumerable.Range(0, 3).Select(i => new Word("", 0, 0)
                    { X = i * fontSize * .72, Y = -fontSize * .22, Width = fontSize * .40, Height = fontSize * .40 })];
                return;
            }
            var source = Line!.Line;
            _timed = synced && source.Words.Count > 0;
            var words = _timed ? TimedWords(source) : SplitWords(source.Text).Select(text => new Word(text, 0, 0)).ToList();
            double x = 0, y = 0, lineHeight = _size * 1.24;
            Width = 0;
            for (var i = 0; i < words.Count; i++)
            {
                var word = words[i];
                var text = Shape(word.Text, White, dpi);
                word.Width = text.WidthIncludingTrailingWhitespace;
                word.Height = lineHeight;
                // Break only where the previous piece ended a word: syllables stay together.
                var canBreak = i > 0 && CanBreakBetween(words[i - 1].Text, word.Text);
                if (x > 0 && canBreak && x + RunWidth(words, i, text, dpi) > width * .97) { x = 0; y += lineHeight; }
                word.X = x;
                word.Y = y;
                x += word.Width;
                Width = Math.Max(Width, x);
            }
            Height = y + lineHeight;
            _words = [.. words];
        }

        // The width up to the next place a line may break.
        private double RunWidth(List<Word> words, int first, FormattedText shaped, double dpi)
        {
            var run = words[first].Text;
            // Most runs are already shaped. Ignore trailing spaces for wrapping,
            // but still measure a sequence of timed syllables together for kerning.
            if (first + 1 == words.Count || CanBreakBetween(run, words[first + 1].Text)) return shaped.Width;
            for (var i = first + 1; i < words.Count && !CanBreakBetween(words[i - 1].Text, words[i].Text); i++)
                run += words[i].Text;
            return Shape(run, White, dpi).Width;
        }

        private static List<Word> TimedWords(LyricLine line)
        {
            var words = new List<Word>(line.Words.Count);
            foreach (var word in line.Words)
            {
                if (word.Text.Length == 0) continue;
                double start = word.Start.TotalSeconds, end = word.End?.TotalSeconds ?? start + 1;
                // The file only says when the next word starts. After the last one there may be a long silence.
                end = Math.Min(end, start + Math.Max(.45, word.Text.Trim().Length * .16 + 1.6));
                words.Add(new Word(word.Text, start, Math.Max(end, start + .06)));
            }
            return words.Count > 0 ? words : [new Word(line.Text, line.Start.TotalSeconds, line.Start.TotalSeconds + 1)];
        }

        private FormattedText Shape(string text, Brush brush, double dpi) =>
            new(text, CultureInfo.CurrentUICulture,
                text.Any(c => c is >= '\u0590' and <= '\u08FF' or >= '\uFB1D' and <= '\uFEFC') ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
                Face, _size, brush, null, TextFormattingMode.Ideal, dpi);

        private void Draw(DrawingContext context, Word word, Brush brush, double dpi, double x, double y)
        {
            if (IsBreak)
            {
                context.DrawEllipse(brush, null, new Point(x + word.Width / 2, y + word.Height / 2), word.Width / 2, word.Height / 2);
                return;
            }
            var text = Shape(word.Text, brush, dpi);
            context.DrawText(text, new Point(text.FlowDirection == FlowDirection.RightToLeft ? x + word.Width : x, y));
        }

        private static ContainerVisual Cached(Visual content, double scale)
        {
            // Textures move in fractions of a pixel. Live text would snap its baseline and shiver.
            var host = new ContainerVisual { CacheMode = new BitmapCache(scale) { SnapsToDevicePixels = false, EnableClearType = false } };
            host.Children.Add(content);
            return host;
        }

        private DrawingVisual Picture(IEnumerable<Word> words, Brush brush, double dpi, double blur, bool inPlace)
        {
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
                foreach (var word in words) Draw(context, word, brush, dpi, inPlace ? word.X : 0, inPlace ? word.Y : 0);
            if (blur > 0) visual.Effect = Freeze(new BlurEffect { Radius = blur, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance });
            return visual;
        }

        // At rest a line is one picture (and its blurred twin). Only the line being sung is taken
        // apart into words, so a full column costs little more than the one line that moves.
        internal void Build(ContainerVisual stage, double fontSize, double dpi, bool synced)
        {
            _place = new MatrixTransform();
            _root = new ContainerVisual { Transform = _place };
            if (!IsBreak)
            {
                _sharp = Cached(Picture(_words, White, dpi, 0, true), dpi);
                _sharp.Opacity = 0;
                _root.Children.Add(_sharp);
                if (synced)
                {
                    _soft = Cached(Picture(_words, White, dpi, fontSize * .26, true), dpi * .5);
                    _soft.Opacity = 0;
                    _root.Children.Add(_soft);
                }
            }
            stage.Children.Add(_root);
        }

        private void TakeApart(double dpi)
        {
            foreach (var word in _words)
            {
                word.Lift = word.Swell = default;
                word.Glow = 0;
                word.Move = new TranslateTransform(word.X, word.Y);
                word.Grow = new ScaleTransform(1, 1, word.Width / 2, word.Height * .6);
                word.Host = new ContainerVisual { Transform = new TransformGroup { Children = { word.Grow, word.Move } } };
                word.Base = Cached(Picture([word], White, dpi, 0, false), dpi);
                word.Host.Children.Add(word.Base);
                _root!.Children.Add(word.Host);
            }
            _apart = true;
        }

        private void PutTogether()
        {
            foreach (var word in _words)
            {
                _root?.Children.Remove(word.Host);
                word.Host = word.GlowHost = word.Base = word.Bright = word.Wiped = null;
                word.Move = null;
                word.Grow = null;
                word.Wipe = null;
            }
            _apart = false;
        }

        internal void Release(ContainerVisual stage)
        {
            if (_apart) PutTogether();
            stage.Children.Remove(_root);
            _root = _sharp = _soft = null;
            _place = null;
            Focus = default;
        }

        internal void DropGlow()
        {
            foreach (var word in _words)
            {
                if (word.GlowHost is null || word.Glow > .02) continue;
                word.Host?.Children.Remove(word.GlowHost);
                word.GlowHost = null;
            }
        }

        // Opacity goes on the pictures themselves. On a group it would need a layer of its own.
        internal void Place(double x, double y, double scale, double opacity, double soft, bool synced)
        {
            _place!.Matrix = new Matrix(scale, 0, 0, scale, x, y);
            _opacity = opacity * (IsBreak ? Math.Clamp(Focus.Value, 0, 1) : 1);
            _rest = _opacity * (1 - soft) * (synced ? Unsung : .88);
            if (_sharp is null) return;
            _sharp.Opacity = _apart ? 0 : _rest;
            if (_soft is not null) _soft.Opacity = _opacity * soft * Unsung * 1.25;
        }

        internal void Animate(double position, double seconds, double time, double focus, bool synced, double voice, Brush tint, double dpi, bool moving)
        {
            if (!synced) return;
            if (focus <= .004)
            {
                // Settled: the words lie exactly where the picture has them.
                if (_apart && _words.All(word => Math.Abs(word.Lift.Value) < .002 && word.Glow < .02)) PutTogether();
                if (!_apart) return;
            }
            else if (!_apart) TakeApart(dpi);
            if (_sharp is not null) _sharp.Opacity = 0;

            for (var i = 0; i < _words.Length; i++)
            {
                var word = _words[i];
                // Where the words are timed, follow the singer. Where only the line is, do not pretend
                // to: let the whole line catch light in a quick ripple.
                double start, end;
                if (IsBreak) { var third = (End - Start) / 3; (start, end) = (Start + third * i, Start + third * (i + 1)); }
                else if (_timed) (start, end) = (word.Start, word.End);
                else { start = Start - .05 + i * Math.Min(.075, .75 / _words.Length); end = start + .42; }
                double sung = Math.Clamp((position - start) / (end - start), 0, 1);
                if (!moving) sung = sung > 0 ? 1 : 0;

                bool singing = focus > .05 && sung is > 0 and < 1;
                double held = _timed ? Math.Clamp((end - start - .7) / 1.1, 0, 1) : 0;
                if (moving)
                {
                    double wave = sung > 0 ? .012 * Math.Sin(time * 1.7 - word.X / _size * .55) : 0;
                    word.Lift.Step(focus * ((sung > 0 ? -.055 : 0) + wave), seconds, 8.5, .62);
                    word.Swell.Step(singing ? (.025 + .06 * held) * Math.Min(1, 1.8 * _size / Math.Max(1, word.Width)) : IsBreak ? .10 * Math.Sin(time * 2.4 - i * .7) : 0, seconds, 8, .7);
                }
                else word.Lift = word.Swell = default;
                word.Move!.Y = word.Y + word.Lift.Value * _size;
                word.Grow!.ScaleX = word.Grow.ScaleY = 1 + word.Swell.Value;
                word.Base!.Opacity = _rest;

                double bright = sung <= 0 ? 0 : _opacity * focus * (IsBreak || !_timed ? sung : 1) * (IsSecondary ? .62 : 1);
                if (bright > 0 && word.Bright is null)
                {
                    word.Bright = Cached(Picture([word], White, dpi, 0, false), dpi);
                    word.Wiped = new ContainerVisual();
                    word.Wiped.Children.Add(word.Bright);
                    word.Host!.Children.Add(word.Wiped);
                }
                if (word.Bright is not null)
                {
                    word.Bright.Opacity = bright;
                    if (_timed && sung < 1) Wipe(word, sung);
                    else if (word.Wiped!.OpacityMask is not null) word.Wiped.OpacityMask = null;
                }

                // Bloom: strongest on the word being sung, then an ember for as long as the line lasts.
                double glow = focus * (singing ? .75 + .25 * held : sung >= 1 ? _timed ? .50 : .80 : 0) * (.70 + .60 * voice);
                word.Glow += (glow - word.Glow) * (1 - Math.Exp(-seconds / (glow > word.Glow ? .09 : .30)));
                if (word.Glow > .02 && word.GlowHost is null && !IsSecondary)
                {
                    word.GlowHost = Cached(Picture([word], tint, dpi, _size * .85, false), dpi * .5);
                    word.Host!.Children.Insert(0, word.GlowHost);
                }
                if (word.GlowHost is not null) word.GlowHost.Opacity = Math.Min(1, word.Glow) * _opacity;
            }
        }

        private void Wipe(Word word, double sung)
        {
            if (word.Wipe is null)
                word.Wipe = new LinearGradientBrush([new(Colors.White, 0), new(Colors.Transparent, 1)], 0) { MappingMode = BrushMappingMode.Absolute };
            var feather = Math.Max(_size * .55, word.Width * .25);
            var edge = sung * (word.Width + feather);
            word.Wipe.StartPoint = new Point(edge - feather, 0);
            word.Wipe.EndPoint = new Point(edge, 0);
            word.Wiped!.OpacityMask ??= word.Wipe;
        }
    }
}
