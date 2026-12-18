using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace Dextromethorphan.App.UI;

/// <summary>
/// Puts scroll clearance AFTER the final item, not around the viewport. Rows continue
/// to paint behind the glass. No fake track/album, wrapped ItemsPresenter, disabled
/// virtualization, or spacer that appears between recycled rows.
/// </summary>
public static class ScrollTail
{
    // A 94 DIP card + 18 DIP bottom gutter and comfortable focus clearance.
    public const double TransportInset = 122;
    public static Thickness DockClearance => new(0, 0, 0, TransportInset);
    public static readonly DependencyProperty InsetProperty = DependencyProperty.RegisterAttached(
        "Inset", typeof(double), typeof(ScrollTail), new PropertyMetadata(0d, OnChanged));
    private static readonly DependencyProperty ObserverProperty = DependencyProperty.RegisterAttached(
        "Observer", typeof(Observer), typeof(ScrollTail));

    public static double GetInset(DependencyObject target) => (double)target.GetValue(InsetProperty);
    public static void SetInset(DependencyObject target, double value) => target.SetValue(InsetProperty, value);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ItemsControl items) return;
        (items.GetValue(ObserverProperty) as Observer)?.Dispose();
        items.ClearValue(ObserverProperty);
        if (e.NewValue is double inset && double.IsFinite(inset) && inset > 0)
            items.SetValue(ObserverProperty, new Observer(items, inset));
    }

    private sealed class Observer : IDisposable
    {
        private readonly ItemsControl _items;
        private readonly double _inset;
        private FrameworkElement? _last;
        private Thickness _prior;
        private bool _hadLocal;
        private bool _active;
        private DispatcherOperation? _pending;

        public Observer(ItemsControl items, double inset)
        {
            _items = items;
            _inset = inset;
            _items.Loaded += OnLoaded;
            _items.Unloaded += OnUnloaded;
            if (items.IsLoaded) Attach();
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => Attach();
        private void OnUnloaded(object sender, RoutedEventArgs e) => Detach();

        private void Attach()
        {
            if (_active) return;
            _active = true;
            _items.ItemContainerGenerator.StatusChanged += Generated;
            _items.ItemContainerGenerator.ItemsChanged += CollectionChanged;
            Refresh();
        }

        private void Generated(object? sender, EventArgs e)
        {
            if (_items.ItemContainerGenerator.Status == GeneratorStatus.ContainersGenerated) Refresh();
        }

        private void CollectionChanged(object sender, ItemsChangedEventArgs e)
        {
            if (_pending is not null) return;
            _pending = _items.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                _pending = null;
                if (_active) Refresh();
            });
        }

        private void Refresh()
        {
            var count = _items.Items.Count;
            var next = count == 0 ? null : _items.ItemContainerGenerator.ContainerFromIndex(count - 1) as FrameworkElement;
            if (ReferenceEquals(next, _last)) return;
            Restore();
            if (next is null) return;
            _last = next;
            _prior = next.Margin;
            _hadLocal = next.ReadLocalValue(FrameworkElement.MarginProperty) != DependencyProperty.UnsetValue;
            next.SetCurrentValue(FrameworkElement.MarginProperty, new Thickness(_prior.Left, _prior.Top, _prior.Right, _prior.Bottom + _inset));
        }

        private void Restore()
        {
            if (_last is null) return;
            if (_hadLocal) _last.SetCurrentValue(FrameworkElement.MarginProperty, _prior);
            else _last.ClearValue(FrameworkElement.MarginProperty);
            _last = null;
        }

        private void Detach()
        {
            if (!_active) return;
            _active = false;
            _items.ItemContainerGenerator.StatusChanged -= Generated;
            _items.ItemContainerGenerator.ItemsChanged -= CollectionChanged;
            _pending?.Abort();
            _pending = null;
            Restore();
        }

        public void Dispose()
        {
            Detach();
            _items.Loaded -= OnLoaded;
            _items.Unloaded -= OnUnloaded;
        }
    }
}
