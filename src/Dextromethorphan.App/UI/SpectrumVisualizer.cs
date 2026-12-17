using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Dextromethorphan.App.ViewModels;

namespace Dextromethorphan.App.UI;

/// <summary>
/// A capped, presentation-only spectrum. Its timer runs only while the
/// visualizer has live rendering demand, keeping hidden and idle cost at zero.
/// </summary>
public sealed class SpectrumVisualizer : FrameworkElement
{
    private const int BandCount = 28;
    private readonly DispatcherTimer _timer;
    private IReadOnlyList<double> _bands = Array.Empty<double>();

    public SpectrumVisualizer()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        _timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(33),
            DispatcherPriority.Background,
            OnFrame,
            Dispatcher);
        Loaded += (_, _) => OnSurfaceStateChanged();
        Unloaded += (_, _) => OnSurfaceStateChanged();
        IsVisibleChanged += (_, _) => OnSurfaceStateChanged();
        SizeChanged += (_, _) => OnSurfaceStateChanged();
        DataContextChanged += (_, _) => OnSurfaceStateChanged();
    }

    public static readonly DependencyProperty IsActiveProperty =
        DependencyProperty.Register(
            nameof(IsActive),
            typeof(bool),
            typeof(SpectrumVisualizer),
            new FrameworkPropertyMetadata(false, OnIsActiveChanged));

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    internal bool HasDrawableSpace =>
        (double.IsNaN(Width) || Width > 0)
        && (double.IsNaN(Height) || Height > 0)
        && ActualWidth > 0
        && ActualHeight > 0;

    internal bool IsTimerRunning => _timer.IsEnabled;

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == WidthProperty || e.Property == HeightProperty)
            OnSurfaceStateChanged();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (!IsActive || !IsVisible || !HasDrawableSpace) return;
        var accent = TryFindResource("AccentBrush") as Brush ?? Brushes.MediumPurple;
        var muted = TryFindResource("TextMutedBrush") as Brush ?? Brushes.Gray;
        var gap = Math.Clamp(ActualWidth / (BandCount * 4), .75, 2);
        var width = Math.Max(1, (ActualWidth - gap * (BandCount - 1)) / BandCount);
        for (var index = 0; index < BandCount; index++)
        {
            var value = index < _bands.Count ? _bands[index] : 0;
            var height = Math.Max(2, value * ActualHeight);
            var x = index * (width + gap);
            var rectangle = new Rect(x, ActualHeight - height, width, height);
            drawingContext.DrawRoundedRectangle(
                value > .035 ? accent : muted,
                null,
                rectangle,
                Math.Min(2, width / 2),
                Math.Min(2, width / 2));
        }
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        if (!IsLoaded || !IsVisible || !IsActive || !HasDrawableSpace)
        {
            UpdateTimer();
            ClearStaleBars();
            return;
        }

        if (DataContext is not MainViewModel viewModel)
        {
            ClearStaleBars();
            return;
        }

        _bands = viewModel.GetVisualizationSnapshot(BandCount).Bands;
        InvalidateVisual();
    }

    private static void OnIsActiveChanged(
        DependencyObject dependencyObject,
        DependencyPropertyChangedEventArgs e)
    {
        var visualizer = (SpectrumVisualizer)dependencyObject;
        if (!(bool)e.NewValue)
            visualizer._bands = Array.Empty<double>();
        visualizer.UpdateTimer();
        visualizer.InvalidateVisual();
    }

    private void OnSurfaceStateChanged()
    {
        if (DataContext is MainViewModel viewModel)
            viewModel.SetSpectrumSurfaceState(IsLoaded, IsVisible, HasDrawableSpace);
        UpdateTimer();
    }

    private void ClearStaleBars()
    {
        if (_bands.Count == 0) return;
        _bands = Array.Empty<double>();
        InvalidateVisual();
    }

    private void UpdateTimer()
    {
        if (IsLoaded && IsVisible && IsActive && HasDrawableSpace)
        {
            if (!_timer.IsEnabled)
                _timer.Start();
        }
        else
        {
            if (_timer.IsEnabled)
                _timer.Stop();
            ClearStaleBars();
        }
    }
}
