using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;

namespace Dextromethorphan.App.UI;

/// <summary>
/// Expensive, secondary row content (such as five rating buttons) that is built after the row's
/// text is already on screen. Work runs below input and rendering in short slices, and content
/// that never becomes visible is never built. A recycled row keeps what it already has.
/// </summary>
[ContentProperty(nameof(ContentTemplate))]
public sealed class DeferredContent : Decorator
{
    private static readonly TimeSpan Slice = TimeSpan.FromMilliseconds(5);
    [ThreadStatic] private static Queue<DeferredContent>? _pending;
    [ThreadStatic] private static bool _scheduled;
    private DataTemplate? _template;
    private bool _queued;

    public DeferredContent() => IsVisibleChanged += (_, e) => { if (e.NewValue is true) Queue(); };

    // A row template may connect this element before it assigns the template.
    public DataTemplate? ContentTemplate
    {
        get => _template;
        set { _template = value; if (IsVisible) Queue(); }
    }

    private void Queue()
    {
        if (_queued || Child is not null || ContentTemplate is null) return;
        _queued = true;
        (_pending ??= new()).Enqueue(this);
        Schedule(Dispatcher);
    }

    private static void Schedule(Dispatcher dispatcher)
    {
        if (_scheduled) return;
        _scheduled = true;
        dispatcher.BeginInvoke(BuildSlice, DispatcherPriority.Background);
    }

    private static void BuildSlice()
    {
        _scheduled = false;
        var started = Stopwatch.GetTimestamp();
        while (_pending is { } pending && pending.TryDequeue(out var host))
        {
            host._queued = false;
            // Scrolled or navigated away before its turn; becoming visible queues it again.
            if (!host.IsVisible) continue;
            host.Child = host.ContentTemplate?.LoadContent() as UIElement;
            if (Stopwatch.GetElapsedTime(started) < Slice || pending.Count == 0) continue;
            Schedule(host.Dispatcher);
            return;
        }
    }
}
