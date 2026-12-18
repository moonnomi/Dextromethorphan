using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Dextromethorphan.App.ViewModels;

namespace Dextromethorphan.App.UI.Views;

public partial class BrowserTabStrip : UserControl
{
    private const double HeaderGap = 4;
    private const double IdealPitch = 159;
    private int _visibleSlots = 1;
    private bool _fitQueued;
    public static readonly DependencyProperty HeaderWidthProperty = DependencyProperty.Register(
        nameof(HeaderWidth), typeof(double), typeof(BrowserTabStrip), new PropertyMetadata(IdealPitch - HeaderGap));
    public double HeaderWidth { get => (double)GetValue(HeaderWidthProperty); private set => SetValue(HeaderWidthProperty, value); }

    public BrowserTabStrip()
    {
        StandaloneResourceFallback.Ensure(Resources);
        InitializeComponent();
        Headers.ItemContainerGenerator.ItemsChanged += (_, _) => QueueFit();
        Headers.AddHandler(RequestBringIntoViewEvent, new RequestBringIntoViewEventHandler(Headers_RequestBringIntoView));
        StripScroll.AddHandler(ManipulationCompletedEvent, new EventHandler<ManipulationCompletedEventArgs>((_, _) =>
            Dispatcher.BeginInvoke(() => ScrollWholeHeaders(0), DispatcherPriority.Loaded)), true);
        Loaded += (_, _) => QueueFit();
    }

    private void Strip_SizeChanged(object sender, SizeChangedEventArgs e) => QueueFit();

    private void QueueFit()
    {
        if (_fitQueued) return;
        _fitQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _fitQueued = false;
            if (ActualWidth <= 0 || Headers.Items.Count == 0) return;
            // Leave room for both history arrows, plus, and the overflow menu. The scroll
            // window ends at a tab boundary rather than exposing a detached close button.
            var budget = Math.Max(0, ActualWidth - 59 - NewTab.Width - AllTabs.Width);
            _visibleSlots = Math.Clamp((int)(budget / 128), 1, Headers.Items.Count);
            var pitch = Math.Min(IdealPitch, Math.Floor(budget / _visibleSlots));
            HeaderWidth = Math.Max(1, pitch - HeaderGap);
            StripScroll.Width = Math.Max(0, pitch * _visibleSlots);
            if (DataContext is MainViewModel vm) ScrollWholeHeaders(0, Headers.Items.IndexOf(vm.ActiveBrowserTab));
        }, DispatcherPriority.Loaded);
    }

    private void Headers_RequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        if (e.TargetObject is not FrameworkElement { DataContext: MainViewModel.BrowserTab tab }) return;
        var index = Headers.Items.IndexOf(tab);
        if (index < 0) return;
        e.Handled = true;
        ScrollWholeHeaders(0, index);
    }

    private void ScrollWholeHeaders(int delta, int reveal = -1)
    {
        var pitch = HeaderWidth + HeaderGap;
        var first = (int)Math.Round(StripScroll.HorizontalOffset / pitch) + delta;
        if (reveal >= 0)
        {
            if (reveal < first) first = reveal;
            else if (reveal >= first + _visibleSlots) first = reveal - _visibleSlots + 1;
        }
        var target = Math.Clamp(first, 0, Math.Max(0, Headers.Items.Count - _visibleSlots)) * pitch;
        StripScroll.ScrollToHorizontalOffset(target);
    }

    public void FocusActiveHeader()
    {
        if (DataContext is not MainViewModel vm) return;
        var tab = vm.ActiveBrowserTab;
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible || !ReferenceEquals(tab, vm.ActiveBrowserTab)) return;
            if (Headers.ItemContainerGenerator.ContainerFromItem(tab) is not ContentPresenter item) return;
            item.ApplyTemplate();
            if (item.ContentTemplate?.FindName("Header", item) is not RadioButton header) return;
            // Request the whole item (including its close button), not just its label.
            header.Focus();
            ScrollWholeHeaders(0, vm.BrowserTabs.IndexOf(tab));
        }, DispatcherPriority.Loaded);
    }

    private void Strip_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (StripScroll.ScrollableWidth <= 0) return;
        ScrollWholeHeaders(-Math.Sign(e.Delta));
        e.Handled = true;
    }

    private void Header_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || DataContext is not MainViewModel vm
            || sender is not FrameworkElement { DataContext: MainViewModel.BrowserTab tab }) return;
        vm.CloseBrowserTab(tab);
        FocusActiveHeader();
        e.Handled = true;
    }

    private static MainViewModel.BrowserTab? GetMenuTab(object sender) =>
        sender is MenuItem item && ItemsControl.ItemsControlFromItemContainer(item) is ContextMenu menu
            && menu.PlacementTarget is FrameworkElement { DataContext: MainViewModel.BrowserTab tab } ? tab : null;

    private void DuplicateTab_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && GetMenuTab(sender) is { } tab) vm.OpenBrowserTab(tab);
    }

    private void CloseTab_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && GetMenuTab(sender) is { } tab)
        {
            vm.CloseBrowserTab(tab);
            FocusActiveHeader();
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e) => (DataContext as MainViewModel)?.NavigateBack();
    private void Forward_Click(object sender, RoutedEventArgs e) => (DataContext as MainViewModel)?.NavigateForward();
    private void CloseHeader_Click(object sender, RoutedEventArgs e) => FocusActiveHeader();

    private void AllTabs_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var menu = new ContextMenu { PlacementTarget = AllTabs, Placement = PlacementMode.Bottom };
        for (var i = 0; i < vm.BrowserTabs.Count; i++)
        {
            var tab = vm.BrowserTabs[i];
            var item = new MenuItem
            {
                Header = tab.Title.Replace("_", "__"),
                IsCheckable = true, IsChecked = tab.IsActive,
                InputGestureText = i < 8 ? $"Ctrl+{i + 1}" : i == vm.BrowserTabs.Count - 1 ? "Ctrl+9" : ""
            };
            item.Click += (_, _) => { vm.ActivateBrowserTab(tab); FocusActiveHeader(); };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        Add("Back", "Alt+Left", vm.CanGoBackInTab, () => vm.NavigateBack());
        Add("Forward", "Alt+Right", vm.CanGoForwardInTab, () => vm.NavigateForward());
        Add("Duplicate current tab", "", true, () => vm.OpenBrowserTab(vm.ActiveBrowserTab));
        menu.IsOpen = true;

        void Add(string title, string gesture, bool enabled, Action action)
        {
            var item = new MenuItem { Header = title, InputGestureText = gesture, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
    }
}
