using System.ComponentModel;
using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.UI.Focus;

/// <summary>
/// The focus view: the cover floating over a visualizer made from its own colours, with
/// living lyrics beside it. Without lyrics the cover drifts to the middle. It covers the monitor
/// with its own window, so the library underneath keeps its size, scroll position and state.
/// </summary>
internal partial class FocusWindow : Window
{
    private const double OpenSeconds = .62, CloseSeconds = .42;
    private const double IdleSeconds = 2.6;

    private readonly MainWindow _shell;
    private readonly MainViewModel _model;
    private readonly FocusBackdrop _backdrop;
    private readonly MusicPulse _pulse = new();
    private readonly MusicPulse.SampleSource _samples;
    private readonly CoverArt _cover = new();
    private readonly DispatcherTimer _lyricsSettle = new() { Interval = TimeSpan.FromMilliseconds(420) };
    private IntPtr _handle;
    private Rect _shellPixels, _coverStart;
    private Int32Rect _monitor;
    private Spring _side, _flight;
    private bool _wantsWords, _closing, _placed, _moving, _seeking, _listening, _keepsAwake;
    private double _stageTime, _time, _idle, _chrome, _clock, _speed = 1, _openness;
    private long _lastClock;
    private double _baseSize = 480;
    private int _warmUp = 3;
    private bool _playing;
    private TimeSpan _lastFrame = TimeSpan.MinValue;
    private Point _lastMouse = new(double.NaN, 0);
    private int _paletteVersion;
    private string? _requestedCover;
    private FocusCover? _displayedCover;

    internal FocusWindow(MainWindow shell, MainViewModel model)
    {
        InitializeComponent();
        (_shell, _model) = (shell, model);
        _samples = model.CopyAudibleSamples;
        Owner = shell;
        DataContext = model;
        BackdropHost.Child = _backdrop = new FocusBackdrop(model.FocusVisualizer);
        StyleButton.Visibility = _backdrop.IsLive ? Visibility.Visible : Visibility.Collapsed;
        MarkStyle();
        CoverHost.Children.Add(_cover);
        Lyrics.TextScale = model.LyricsFontSize / 24d;
        Lyrics.LineChosen += line => _model.SeekLyricCommand.Execute(line);
        _lyricsSettle.Tick += (_, _) => { _lyricsSettle.Stop(); ShowLyrics(); };
        _model.PropertyChanged += Model_PropertyChanged;
        _model.Lyrics.CollectionChanged += Lyrics_Changed;
    }

    /// <summary>
    /// Loads the markup, the shader and the code of this view while nobody is waiting. The first
    /// opening would otherwise stand still for a fifth of a second.
    /// </summary>
    internal static void Rehearse(MainWindow shell, MainViewModel model)
    {
        var rehearsal = new FocusWindow(shell, model) { _rehearsing = true };
        try
        {
            var stage = new Size(1280, 720);
            rehearsal.Root.Measure(stage);
            rehearsal.Root.Arrange(new Rect(stage));
            rehearsal.ShowLyrics();
            rehearsal._warmUp = 0;
            for (var i = 0; i < 2; i++) rehearsal.Step(1 / 60d);
        }
        finally { rehearsal.Close(); }
        _ = Task.Run(() => CoverArt.Read(model.CurrentArtworkPath));
    }
    private bool _rehearsing;

    /// <summary>For checks: true once the view has fully opened.</summary>
    internal bool IsSettled => !_closing && _openness >= 1;

    internal async void Open(FrameworkElement coverSource)
    {
        var shell = new WindowInteropHelper(_shell).Handle;
        GetWindowRect(shell, out var window);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        GetMonitorInfo(MonitorFromWindow(shell, 2), ref info);
        var m = info.Monitor;
        _monitor = new Int32Rect(m.Left, m.Top, m.Right - m.Left, m.Bottom - m.Top);
        _shellPixels = new Rect(window.Left - m.Left, window.Top - m.Top, window.Right - window.Left, window.Bottom - window.Top);
        _coverStart = CoverOnScreen(coverSource);
        if (_shell.WindowState == WindowState.Minimized)
        {
            // Nothing on screen to open out of, so open from the middle.
            _shellPixels = new Rect(_monitor.Width * .3, _monitor.Height * .3, _monitor.Width * .4, _monitor.Height * .4);
            _coverStart = Rect.Empty;
        }
        var dpi = VisualTreeHelper.GetDpi(_shell);
        (Left, Top, Width, Height) = (m.Left / dpi.DpiScaleX, m.Top / dpi.DpiScaleY, _monitor.Width / dpi.DpiScaleX, _monitor.Height / dpi.DpiScaleY);

        _handle = new WindowInteropHelper(this).EnsureHandle();
        // Nothing may flash before the first frame is ready.
        SetWindowRgn(_handle, CreateRectRgn(0, 0, 0, 0), false);
        SetWindowPos(_handle, IntPtr.Zero, m.Left, m.Top, _monitor.Width, _monitor.Height, 0x0014 /* no z-order, no activate */);
        _moving = MotionPolicy.IsEnabled(_model.AnimationsEnabled);
        ArtworkImageService.SourceInvalidated += CoverInvalidated;
        // The colours come first: opening in a stand-in shade would flash. A slow disk may not hold it up.
        await Task.WhenAny(ReadCover(blend: false), Task.Delay(250));
        if (_closing) return;
        ShowShell();
        ReadClock();
        ShowLyrics();
        _side.Value = _wantsWords ? 1 : 0;
        Show();
        Activate();
        Focus();
        HwndSource.FromHwnd(_handle)?.AddHook(Watch);
        Root.SizeChanged += (_, _) => _placed = false;
        CompositionTarget.Rendering += Frame;
    }

    // A monitor was unplugged or changed size: the library knows how to place itself again.
    private IntPtr Watch(IntPtr window, int message, IntPtr wide, IntPtr low, ref bool handled)
    {
        if (message == 0x007E) Dispatcher.BeginInvoke(Leave);
        return IntPtr.Zero;
    }

    private Rect CoverOnScreen(FrameworkElement source)
    {
        if (!source.IsVisible || source.ActualWidth < 1) return Rect.Empty;
        var (a, b) = (source.PointToScreen(new Point()), source.PointToScreen(new Point(source.ActualWidth, source.ActualHeight)));
        return new Rect(a.X - _monitor.X, a.Y - _monitor.Y, Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y));
    }

    private void ShowShell()
    {
        var content = (FrameworkElement)_shell.Content;
        content.Opacity = 1;
        var dpi = VisualTreeHelper.GetDpi(_shell);
        Origin.Width = _shellPixels.Width / dpi.DpiScaleX;
        Origin.Height = _shellPixels.Height / dpi.DpiScaleY;
        Canvas.SetLeft(Origin, _shellPixels.X / dpi.DpiScaleX);
        Canvas.SetTop(Origin, _shellPixels.Y / dpi.DpiScaleY);
        // One texture that is only touched up where the application changes. A VisualBrush would draw
        // all of it again, glass included, for every frame of the motion. The picture is as large as
        // its contents and some of those reach past the window's edge, so clip them just outside of it.
        _clipsShell |= !content.ClipToBounds;
        content.ClipToBounds = true;
        Origin.Fill = new BitmapCacheBrush((Visual)VisualTreeHelper.GetParent(content))
        {
            BitmapCache = new BitmapCache(dpi.DpiScaleX) { EnableClearType = true, SnapsToDevicePixels = true }, AutoLayoutContent = false
        };
        Origin.Visibility = Visibility.Visible;
    }

    private void HideShell()
    {
        Origin.Fill = null;
        Origin.Visibility = Visibility.Collapsed;
        if (_clipsShell) ((UIElement)_shell.Content).ClipToBounds = false;
        _clipsShell = false;
    }
    private bool _clipsShell;

    internal void Leave()
    {
        if (_closing) return;
        _closing = true;
        Cursor = null;
        if (!IsVisible) { Close(); return; }
        _coverStart = CoverOnScreen(_shell.FocusCoverSource);
        ShowShell();
        if (!_moving) Close();
        else _stageTime = 0;
    }

    protected override void OnClosed(EventArgs e)
    {
        _closing = true;
        ArtworkImageService.SourceInvalidated -= CoverInvalidated;
        CompositionTarget.Rendering -= Frame;
        _lyricsSettle.Stop();
        _model.PropertyChanged -= Model_PropertyChanged;
        _model.Lyrics.CollectionChanged -= Lyrics_Changed;
        KeepAwake(false);
        if (!_rehearsing)
        {
            _model.SetFocusViewListens(false);
            HideShell();
            ((UIElement)_shell.Content).Opacity = 1;
        }
        base.OnClosed(e);
    }

    private void Model_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentArtworkPath)) _ = ReadCover(blend: _moving);
        else if (e.PropertyName == nameof(MainViewModel.LyricsFontSize)) Lyrics.TextScale = _model.LyricsFontSize / 24d;
        else if (e.PropertyName == nameof(MainViewModel.FocusVisualizer)) { _backdrop.Visualizer = _model.FocusVisualizer; MarkStyle(); }
    }

    // A new song clears its lyrics and finds the next ones moments later. Wait for that to
    // settle, or the cover would lunge for the middle between every two songs.
    private void Lyrics_Changed(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _lyricsSettle.Stop();
        if (_model.Lyrics.Count == 0 && Lyrics.HasLines) Lyrics.SetLines([]);
        _lyricsSettle.Interval = TimeSpan.FromMilliseconds(_model.Lyrics.Count == 0 ? 900 : 60);
        _lyricsSettle.Start();
    }

    private void ShowLyrics()
    {
        // Some files keep only a tag such as [au: instrumental]. That is a label, not a lyric.
        var lines = _model.Lyrics.Where(line => line.IsSynced || !IsLabel(line.Text)).ToArray();
        _wantsWords = lines.Any(line => !line.IsInstrumental && !string.IsNullOrWhiteSpace(line.Text));
        if (_wantsWords || Lyrics.HasLines) Lyrics.SetLines(_wantsWords ? lines : []);
    }

    internal static bool IsLabel(string text)
    {
        text = text.Trim();
        return text.Length > 3 && text[0] == '[' && text[^1] == ']' && text.IndexOf(':') is > 1 and < 12
            && text[1..text.IndexOf(':')].All(char.IsAsciiLetter);
    }

    private async Task ReadCover(bool blend)
    {
        var version = ++_paletteVersion;
        var path = _model.CurrentArtworkPath;
        Volatile.Write(ref _requestedCover, path);
        var previous = _displayedCover;
        var fallback = (TryFindResource("AccentBrush") as SolidColorBrush)?.Color ?? Color.FromRgb(96, 110, 140);
        var cover = await Task.Run(() => FocusCover.Load(path, fallback, previous));
        if (version != _paletteVersion || _closing || ReferenceEquals(cover, previous)) return;
        _displayedCover = cover;
        _backdrop.SetPalette(cover.Palette, blend);
        _cover.Show(cover.Picture, cover.Palette.First, blend);
    }

    private void CoverInvalidated(string path)
    {
        if (!string.Equals(path, Volatile.Read(ref _requestedCover), StringComparison.OrdinalIgnoreCase)) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_closing || !string.Equals(path, _requestedCover, StringComparison.OrdinalIgnoreCase)) return;
            _displayedCover = null;
            _ = ReadCover(_moving);
        });
    }

    private void ReadClock()
    {
        var now = _model.PlaybackNow;
        if (now.Timestamp == _lastClock) return;
        _lastClock = now.Timestamp;
        var position = now.Position;
        _playing = now.Playing;
        _speed = now.Speed;
        if (_playing) position += Math.Min(.1, System.Diagnostics.Stopwatch.GetElapsedTime(now.Timestamp).TotalSeconds) * _speed;
        // The device reports time in blocks. Run on our own clock and lean towards it.
        var error = position - _clock;
        _clock += Math.Abs(error) > .30 || !_playing ? error : error * .16;
        KeepAwake(_playing);
    }

    private void Frame(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (now == _lastFrame) return;
        var seconds = _lastFrame == TimeSpan.MinValue ? 1 / 60d : Math.Clamp((now - _lastFrame).TotalSeconds, 0, .05);
        _lastFrame = now;
        _moving = MotionPolicy.IsEnabled(_model.AnimationsEnabled);
        if (_listening != _moving) { _listening = _moving; _model.SetFocusViewListens(_moving); }

        if (_playing && !_seeking) _clock += seconds * _speed;
        ReadClock();
        _pulse.Update(_moving && _playing ? _samples : null, seconds);
        Step(seconds);
    }

    private void Step(double seconds)
    {
        double width = Root.ActualWidth, height = Root.ActualHeight;
        if (width < 100 || height < 100) return;
        if (!_placed) Place(width, height);
        _time += _moving ? seconds : 0;
        // The first frames build every texture. Spend them looking exactly like the application did.
        if (_warmUp > 0) _warmUp--;
        else _stageTime += seconds;
        _openness = _closing ? 1 - Math.Min(1, _stageTime / CloseSeconds) : _moving ? Math.Min(1, _stageTime / OpenSeconds) : 1;
        MoveEdge();
        if (_closing && _openness <= 0) { Close(); return; }

        double words = _wantsWords ? 1 : 0;
        if (_moving)
        {
            _side.Step(words, seconds, 5.2, .86);
            if (_warmUp == 0) _flight.Step(_closing ? 0 : 1, seconds, _closing ? 14 : 8.2, _closing ? .95 : .80);
        }
        else { _side.Value = words; _flight.Value = 1; }

        // Home of the cover: top left beside words, or the middle on its own.
        double small = Math.Min(height * .45, width * .28), large = Math.Min(height * .52, width * .42);
        double left = width * .075, side = _side.Value;
        double size = large + (small - large) * side;
        double centreX = width / 2 + (left + small / 2 - width / 2) * side;
        double centreY = height * .40 + (height * .10 + small / 2 - height * .40) * side;
        var home = new Rect(centreX - size / 2, centreY - size / 2, size, size);
        double textTop = home.Bottom + height * .034;
        // Gravity has not quite let go: slow, never repeating the same path.
        double bobX = height * .0055 * Math.Sin(_time * .43), bobY = height * .0085 * Math.Sin(_time * .67 + 1);
        double tilt = .55 * Math.Sin(_time * .38 + .4);
        var spot = home;
        spot.Offset(bobX, bobY);
        double swell = 1 + (_moving ? .014 * _pulse.Bass + .008 * _pulse.Beat : 0);
        var flight = _flight.Value;
        if (!_coverStart.IsEmpty && flight < 1.2)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var start = new Rect(_coverStart.X / dpi.DpiScaleX, _coverStart.Y / dpi.DpiScaleY, _coverStart.Width / dpi.DpiScaleX, _coverStart.Height / dpi.DpiScaleY);
            spot = new Rect(Mix(start.X, spot.X, flight), Mix(start.Y, spot.Y, flight), Math.Max(1, Mix(start.Width, spot.Width, flight)), Math.Max(1, Mix(start.Height, spot.Height, flight)));
        }
        _cover.Step(seconds, spot, _baseSize, swell, tilt * Math.Clamp(flight, 0, 1), _pulse, Math.Clamp(flight, 0, 1), _moving);

        double scene = Smooth(_closing ? _openness : _openness * 1.35);
        Scene.Opacity = 1;
        Origin.Opacity = 1 - scene;
        if (!_closing && _openness >= 1 && Origin.Fill is not null)
        {
            HideShell();
            // Completely covered, the library would still redraw its glass on every tick of the song.
            // Transparent, it draws nothing, yet stays loaded exactly as it was.
            ((UIElement)_shell.Content).Opacity = 0;
        }
        _backdrop.Step(seconds, _pulse, spot, Math.Clamp(side, 0, 1), 1, _moving);

        double text = Smooth(_closing ? _openness * 2 - 1 : (_openness - .45) / .55);
        Lyrics.Opacity = text;
        Lyrics.Tint = _backdrop.Tint;
        Lyrics.Step(seconds, _seeking ? Seek.Value : _clock, _model.DurationSeconds > 0 ? _clock / _model.DurationSeconds : 0, _pulse, _moving);

        double column = Mix(Math.Max(small, 420), small, side), columnLeft = width / 2 + (left + small / 2 - width / 2) * side - column / 2;
        Words.Opacity = text;
        PlaceText(TitleText, column, columnLeft, textTop, side);
        PlaceText(ArtistText, column, columnLeft, textTop + TitleText.ActualHeight + 4, side);
        StepControls(seconds, columnLeft + column / 2, textTop + TitleText.ActualHeight + ArtistText.ActualHeight + height * .030, text);
    }

    private void Place(double width, double height)
    {
        _placed = true;
        BackdropHost.Width = Scene.Width = width;
        BackdropHost.Height = Scene.Height = height;
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        BackdropHost.CacheMode = new BitmapCache(_backdrop.Resolution(width, height)) { SnapsToDevicePixels = false };
        RenderOptions.SetBitmapScalingMode(BackdropHost, BitmapScalingMode.Linear);
        Lyrics.Width = width * .485;
        Lyrics.Height = height;
        Canvas.SetLeft(Lyrics, width * .455);
        _baseSize = Math.Min(height * .52, width * .42);
        _cover.Prepare(_baseSize, dpi);
        TitleText.FontSize = Math.Clamp(height * .031, 18, 44);
        ArtistText.FontSize = Math.Clamp(height * .0195, 13, 28);
        Controls.Width = Math.Max(300, Math.Min(height * .45, width * .28));
        Canvas.SetLeft(LeaveButton, width - 40 - height * .035);
        Canvas.SetTop(LeaveButton, height * .035);
        Canvas.SetLeft(StyleButton, width - 88 - height * .035);
        Canvas.SetTop(StyleButton, height * .035);
        Canvas.SetRight(Styles, 96 + height * .035);
        Canvas.SetTop(Styles, height * .035);
    }

    private static void PlaceText(TextBlock text, double column, double left, double top, double side)
    {
        if (text.MaxWidth != column) text.MaxWidth = column;
        var x = left + (column - text.ActualWidth) / 2 * (1 - side);
        if (Canvas.GetLeft(text) != x) Canvas.SetLeft(text, x);
        if (Canvas.GetTop(text) != top) Canvas.SetTop(text, top);
    }

    private void StepControls(double seconds, double centre, double top, double text)
    {
        _idle += seconds;
        var show = !_closing && (_idle < IdleSeconds || _seeking || Controls.IsMouseOver || LeaveButton.IsMouseOver || StyleButton.IsMouseOver || Styles.IsMouseOver
            || _tabbing && (Controls.IsKeyboardFocusWithin || LeaveButton.IsKeyboardFocused || StyleButton.IsKeyboardFocused || Styles.IsKeyboardFocusWithin));
        _chrome += ((show ? 1 : 0) - _chrome) * (1 - Math.Exp(-seconds / (show ? .08 : .22)));
        var opacity = _chrome < .01 ? 0 : _chrome * text;
        if (Controls.Opacity != opacity)
            Controls.Opacity = LeaveButton.Opacity = StyleButton.Opacity = Styles.Opacity = opacity;
        var hit = _chrome > .3;
        if (Controls.IsHitTestVisible != hit)
            Controls.IsHitTestVisible = LeaveButton.IsHitTestVisible = StyleButton.IsHitTestVisible = Styles.IsHitTestVisible = hit;
        if (_chrome < .01 && Styles.Visibility != Visibility.Collapsed) Styles.Visibility = Visibility.Collapsed;
        var x = centre - Controls.Width / 2;
        var y = top + 10 * (1 - _chrome);
        if (Canvas.GetLeft(Controls) != x) Canvas.SetLeft(Controls, x);
        if (Canvas.GetTop(Controls) != y) Canvas.SetTop(Controls, y);
        var cursor = show || _closing ? null : Cursors.None;
        if (!ReferenceEquals(Cursor, cursor)) { Cursor = cursor; ForceCursor = cursor is not null; }
    }

    private void MoveEdge()
    {
        if (_rehearsing) return;
        if (_openness >= 1) { if (!_edgeOpen) { _edgeOpen = true; _edge = default; SetWindowRgn(_handle, IntPtr.Zero, true); } return; }
        _edgeOpen = false;
        if (_warmUp > 0) return; // nothing drawn yet
        // The view grows out of the application's own rectangle and folds back into it.
        var t = _closing ? Smooth(_openness) : 1 - Math.Pow(1 - _openness, 4);
        var edge = new PixelBox
        {
            Left = (int)Mix(_shellPixels.Left, 0, t), Top = (int)Mix(_shellPixels.Top, 0, t),
            Right = (int)Math.Ceiling(Mix(_shellPixels.Right, _monitor.Width, t)), Bottom = (int)Math.Ceiling(Mix(_shellPixels.Bottom, _monitor.Height, t))
        };
        if (edge == _edge) return; // a maximized application already fills the monitor
        _edge = edge;
        // Every frame covers the whole monitor already, so the uncovered strip needs no repaint of its own.
        SetWindowRgn(_handle, CreateRectRgn(edge.Left, edge.Top, edge.Right, edge.Bottom), false);
    }
    private PixelBox _edge;
    private bool _edgeOpen, _tabbing;

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        // A window appearing under a still pointer also reports a move.
        var at = e.GetPosition(this);
        if (!double.IsNaN(_lastMouse.X) && (at - _lastMouse).Length < 2) return;
        _lastMouse = at;
        _idle = 0;
        _tabbing = false;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Tab) { _idle = 0; _tabbing = true; return; }
        if (key == Key.Escape)
        {
            e.Handled = true;
            if (!e.IsRepeat) Leave();
            return;
        }
        if (key == Key.Enter && Keyboard.FocusedElement is Button) return;
        if (_shell.HandleFocusShortcut(key)) { e.Handled = true; return; }
        if (key != Key.V || Keyboard.Modifiers != ModifierKeys.None || !_backdrop.IsLive) return;
        e.Handled = true;
        if (e.IsRepeat) return;
        var next = (int)_model.FocusVisualizer + 1;
        _model.FocusVisualizer = Enum.IsDefined((FocusVisualizer)next) ? (FocusVisualizer)next : default;
        Styles.Visibility = Visibility.Visible; // says which one this is
        _idle = 0;
    }

    protected override void OnMouseDoubleClick(MouseButtonEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (ReferenceEquals(e.OriginalSource, Root) || ReferenceEquals(e.OriginalSource, Scene)) Leave();
    }

    private void Leave_Click(object sender, RoutedEventArgs e) => Leave();

    private void Styles_Click(object sender, RoutedEventArgs e) =>
        Styles.Visibility = Styles.IsVisible ? Visibility.Collapsed : Visibility.Visible;

    private void Style_Click(object sender, RoutedEventArgs e)
    {
        _idle = 0;
        _model.FocusVisualizer = (FocusVisualizer)((FrameworkElement)sender).Tag;
    }

    private void MarkStyle()
    {
        foreach (RadioButton choice in StyleChoices.Children) choice.IsChecked = (FocusVisualizer)choice.Tag == _model.FocusVisualizer;
    }

    private void Seek_Down(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_model.CurrentTrack is null || !Seek.CaptureMouse()) return;
        _seeking = true;
        PreviewSeek(e);
    }

    private void Seek_Move(object sender, MouseEventArgs e) { if (_seeking) PreviewSeek(e); }

    private async void Seek_Up(object sender, MouseButtonEventArgs e)
    {
        if (!_seeking) return;
        PreviewSeek(e);
        var target = Seek.Value;
        _clock = target;
        _seeking = false;
        Seek.ReleaseMouseCapture();
        await _model.CommitSeekAsync(target);
    }

    private void Seek_Lost(object sender, MouseEventArgs e)
    {
        if (!_seeking) return;
        _seeking = false;
        _model.CancelSeekPreview();
    }

    private void PreviewSeek(MouseEventArgs e)
    {
        var ratio = Math.Clamp(e.GetPosition(Seek).X / Math.Max(1, Seek.ActualWidth), 0, 1);
        _model.PreviewSeek(ratio * Seek.Maximum);
    }

    private void KeepAwake(bool on)
    {
        if (_keepsAwake == on) return;
        _keepsAwake = on;
        SetThreadExecutionState(on ? 0x80000003 : 0x80000000); // display and system, for as long as music plays here
    }

    private static double Mix(double a, double b, double t) => a + (b - a) * t;
    private static double Smooth(double x) { x = Math.Clamp(x, 0, 1); return x * x * (3 - 2 * x); }

    [StructLayout(LayoutKind.Sequential)] private record struct PixelBox { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public PixelBox Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out PixelBox box);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw); // owns the region afterwards
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint state);
}

/// <summary>The floating cover, its shadow and the light it gives off.</summary>
internal sealed class CoverArt : Canvas
{
    private readonly MatrixTransform _place = new();
    private readonly Grid _body = new();
    private readonly Border _haloLight = new();
    private readonly Grid _halo = new() { Opacity = 0 };
    private readonly System.Windows.Shapes.Rectangle _front = new(), _back = new();
    private double _blend = 1;

    internal CoverArt()
    {
        RenderTransform = _place;
        // The cache sits outside the blur, so the halo is blurred once and afterwards only faded.
        Children.Add(_halo);
        Children.Add(_body);
        _halo.Children.Add(_haloLight);
        _body.Children.Add(new Border { Background = Brushes.Black, Opacity = .55, Effect = new BlurEffect { Radius = 46 }, RenderTransform = new TranslateTransform(0, 20) });
        _body.Children.Add(_back);
        _body.Children.Add(_front);
    }

    internal static BitmapSource? Read(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.DecodePixelWidth = 1000;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException or OverflowException or InvalidOperationException)
        {
            return null;
        }
    }

    internal void Prepare(double size, double dpi)
    {
        _body.Width = _body.Height = _halo.Width = _halo.Height = size;
        foreach (var face in new[] { _front, _back }) face.RadiusX = face.RadiusY = size * .035;
        _haloLight.CornerRadius = new CornerRadius(size * .1);
        // Drawn once, then only moved: a live shadow this large would be blurred again every frame.
        _body.CacheMode = new BitmapCache(dpi) { SnapsToDevicePixels = false };
        _haloLight.Effect = new BlurEffect { Radius = 90, RenderingBias = RenderingBias.Performance };
        _halo.CacheMode = new BitmapCache(.5) { SnapsToDevicePixels = false };
    }

    internal void Show(BitmapSource? picture, Color tint, bool blend)
    {
        _back.Fill = blend ? _front.Fill : null;
        _front.Fill = picture is null ? Blank(tint) : new ImageBrush(picture) { Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapScalingMode(_front, BitmapScalingMode.HighQuality);
        _haloLight.Background = new SolidColorBrush(tint);
        _blend = blend && _back.Fill is not null ? 0 : 1;
    }

    // A record groove instead of an empty square.
    private static Brush Blank(Color tint)
    {
        Color Shade(float by) { var c = Color.Multiply(tint, by); c.A = 255; return c; }
        var drawing = new DrawingGroup();
        using (var context = drawing.Open())
        {
            context.DrawRectangle(new LinearGradientBrush(Shade(.42f), Shade(.16f), 55), null, new Rect(0, 0, 100, 100));
            var groove = new Pen(new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)), .5);
            for (var radius = 12; radius <= 36; radius += 6) context.DrawEllipse(null, groove, new Point(50, 50), radius, radius);
            context.DrawEllipse(new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)), null, new Point(50, 50), 2.4, 2.4);
        }
        var brush = new DrawingBrush(drawing);
        brush.Freeze();
        return brush;
    }

    internal void Step(double seconds, Rect spot, double size, double swell, double tilt, MusicPulse pulse, double settled, bool moving)
    {
        if (_blend < 1)
        {
            _blend = Math.Min(1, _blend + seconds / .7);
            _front.Opacity = _blend * _blend * (3 - 2 * _blend);
            if (_blend >= 1) _back.Fill = null;
        }
        else if (_front.Opacity != 1) _front.Opacity = 1;
        var scale = spot.Width / size * swell;
        var matrix = Matrix.Identity;
        matrix.Translate(-size / 2, -size / 2);
        matrix.Scale(scale, scale);
        matrix.Rotate(tilt);
        matrix.Translate(spot.X + spot.Width / 2, spot.Y + spot.Height / 2);
        _place.Matrix = matrix;
        _halo.Opacity = settled * (moving ? .22 + .38 * pulse.Bass + .22 * pulse.Beat : .25);
    }
}
