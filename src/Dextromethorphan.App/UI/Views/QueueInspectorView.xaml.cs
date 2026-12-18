using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Dextromethorphan.App.ViewModels;

namespace Dextromethorphan.App.UI.Views;

public partial class QueueInspectorView : UserControl
{
    public event EventHandler? DismissInvoked;

    private void DismissInspector_Click(object sender, RoutedEventArgs e) =>
        DismissInvoked?.Invoke(this, EventArgs.Empty);

    private void QueueInspectorView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) RailDensity.SetCompact(this, e.NewSize.Width < 254);
    }

    private void QueueWidthPreset_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && sender is MenuItem { Tag: string value } && int.TryParse(value, out var width))
            vm.SettingsWorkspace.QueuePanelWidth = width;
    }

    private readonly List<ListBoxItem> _queueDragSourceContainers = [];
    private MainViewModel? _viewModel;
    private bool _scrollHandlerAttached;
    private Guid? _lastFollowedEntryId;
    private CancellationTokenSource? _queueScrollCancellation;
    private Point _queueDragStart;
    private Point _queueDragGrip;
    private bool _queueDragStarted;
    private QueueEntryViewModel? _queuePointerEntry;
    private Guid[] _queueDraggedIds = [];
    private int _queueInsertionPlaybackIndex = -1;
    private DateTimeOffset _lastQueueEdgeScroll = DateTimeOffset.MinValue;

    public QueueInspectorView()
    {
        InitializeComponent();
    }

    internal ListBox QueueListControl => QueueList;

    private void OpenLyrics_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not { IsLyricsInspectorAvailable: true, HasCurrentTrack: true } viewModel) return;
        viewModel.SelectNowPlayingInspectorCommand.Execute("Lyrics");
        viewModel.NavigateCommand.Execute("Now Playing");
    }

    internal void ClearInsertionMarker()
    {
        QueueDropIndicator.BeginAnimation(OpacityProperty, null);
        QueueDropIndicator.Opacity = 0;
        QueueDropIndicator.Visibility = Visibility.Collapsed;
        _queueInsertionPlaybackIndex = -1;
    }

    internal Task FollowCurrentEntryAsync(Guid? expectedId = null) =>
        FollowCurrentQueueEntryAsync(expectedId, focusCurrentRow: false);

    private void QueueInspectorView_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachViewModel(_viewModel);
        _viewModel = e.NewValue as MainViewModel;
        AttachViewModel(_viewModel);
    }

    private void QueueInspectorView_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_scrollHandlerAttached)
        {
            QueueList.AddHandler(
                ScrollViewer.ScrollChangedEvent,
                new ScrollChangedEventHandler(QueueList_ScrollChanged));
            _scrollHandlerAttached = true;
        }
        UpdateQueueVisibleRange(null);
    }

    private void QueueInspectorView_Unloaded(object sender, RoutedEventArgs e)
    {
        CancelQueueScroll();
        ClearInsertionMarker();
    }

    private void QueueInspectorView_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible)
        {
            CancelQueueScroll();
            _viewModel?.SetQueueVisibleRange(-1, -1);
            return;
        }

        Dispatcher.BeginInvoke(
            () =>
            {
                UpdateQueueVisibleRange(null);
                _ = FollowCurrentQueueEntryAsync(expectedId: null, focusCurrentRow: false);
            },
            DispatcherPriority.Loaded);
    }

    private void AttachViewModel(MainViewModel? viewModel)
    {
        if (viewModel is null) return;
        viewModel.CurrentQueueEntryChanged += ViewModel_CurrentQueueEntryChanged;
        viewModel.JumpToPlayingRequested += ViewModel_JumpToPlayingRequested;
    }

    private void DetachViewModel(MainViewModel? viewModel)
    {
        if (viewModel is null) return;
        viewModel.CurrentQueueEntryChanged -= ViewModel_CurrentQueueEntryChanged;
        viewModel.JumpToPlayingRequested -= ViewModel_JumpToPlayingRequested;
    }

    private void ViewModel_CurrentQueueEntryChanged(object? sender, Guid? currentId)
    {
        if (currentId is null)
        {
            _lastFollowedEntryId = null;
            CancelQueueScroll();
            return;
        }
        if (_lastFollowedEntryId == currentId) return;
        _lastFollowedEntryId = currentId;
        Dispatcher.BeginInvoke(
            () => _ = FollowCurrentQueueEntryAsync(currentId.Value, focusCurrentRow: false),
            DispatcherPriority.Loaded);
    }

    private void ViewModel_JumpToPlayingRequested(object? sender, EventArgs e)
    {
        var preserveKeyboardFocus = JumpToPlayingButton.IsKeyboardFocusWithin;
        _ = FollowCurrentQueueEntryAsync(expectedId: null, focusCurrentRow: preserveKeyboardFocus);
    }

    private void QueueList_ScrollChanged(object sender, ScrollChangedEventArgs e) =>
        UpdateQueueVisibleRange(e.OriginalSource as ScrollViewer);

    private void UpdateQueueVisibleRange(ScrollViewer? viewer)
    {
        if (_viewModel is null || !QueueList.IsVisible || _viewModel.Queue.Count == 0)
        {
            _viewModel?.SetQueueVisibleRange(-1, -1);
            return;
        }

        viewer ??= FindVisualChild<ScrollViewer>(QueueList);
        if (viewer is null) return;

        if (viewer.ScrollableHeight <= 0 && _viewModel.Queue.Count <= 30)
        {
            _viewModel.SetQueueVisibleRange(0, _viewModel.Queue.Count - 1);
            return;
        }

        var firstVisible = int.MaxValue;
        var lastVisible = -1;
        // The collection can contain tens of thousands of tracks. The panel contains only
        // realized/recycled items: looking these up by source index from zero defeats virtualization.
        if (FindVisualChild<VirtualizingStackPanel>(QueueList) is { } panel)
        {
            var count = VisualTreeHelper.GetChildrenCount(panel);
            for (var n = 0; n < count; n++)
            {
                if (VisualTreeHelper.GetChild(panel, n) is not ListBoxItem item) continue;
                var top = item.TranslatePoint(new Point(0, 0), viewer).Y;
                if (top + item.ActualHeight <= 0 || top >= viewer.ViewportHeight) continue;
                var index = QueueList.ItemContainerGenerator.IndexFromContainer(item);
                if (index < 0) continue;
                firstVisible = Math.Min(firstVisible, index);
                lastVisible = Math.Max(lastVisible, index);
            }
        }

        if (lastVisible >= firstVisible)
        {
            _viewModel.SetQueueVisibleRange(firstVisible, lastVisible);
        }
        else if (viewer.ExtentHeight > 0)
        {
            var approxItemHeight = Math.Max(24.0, viewer.ExtentHeight / _viewModel.Queue.Count);
            var start = Math.Clamp(
                (int)Math.Floor(viewer.VerticalOffset / approxItemHeight),
                0,
                _viewModel.Queue.Count - 1);
            var visibleCount = Math.Max(1, (int)Math.Ceiling(viewer.ViewportHeight / approxItemHeight));
            var end = Math.Clamp(start + visibleCount, start, _viewModel.Queue.Count - 1);
            _viewModel.SetQueueVisibleRange(start, end);
        }
    }

    private async Task FollowCurrentQueueEntryAsync(Guid? expectedId, bool focusCurrentRow)
    {
        if (_viewModel is null || !QueueList.IsVisible || _queueDragStarted) return;
        var current = _viewModel.FindCurrentQueueRow();
        if (current is null || (expectedId is { } id && current.Entry.Id != id)) return;

        CancelQueueScroll();
        _queueScrollCancellation = new CancellationTokenSource();
        var token = _queueScrollCancellation.Token;
        try
        {
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, token);
            var viewer = FindVisualChild<ScrollViewer>(QueueList);
            if (viewer is null || viewer.ViewportHeight <= 0) return;

            var start = viewer.VerticalOffset;
            var container = QueueList.ItemContainerGenerator.ContainerFromItem(current) as ListBoxItem;
            if (container is null)
            {
                QueueList.ScrollIntoView(current);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, token);
                container = QueueList.ItemContainerGenerator.ContainerFromItem(current) as ListBoxItem;
                if (container is null) return;
            }

            var currentTop = container.TranslatePoint(new Point(0, 0), viewer).Y;
            var target = Math.Clamp(viewer.VerticalOffset + currentTop - 2, 0, viewer.ScrollableHeight);
            if (Math.Abs(target - start) >= 0.75)
            {
                if (Math.Abs(viewer.VerticalOffset - start) > 0.75)
                    viewer.ScrollToVerticalOffset(start);

                if (!MotionPolicy.IsEnabled(_viewModel.AnimationsEnabled))
                {
                    viewer.ScrollToVerticalOffset(target);
                }
                else
                {
                    var clock = Stopwatch.StartNew();
                    var duration = Math.Clamp(150 + Math.Abs(target - start) * 0.08, 170, 260);
                    while (clock.Elapsed.TotalMilliseconds < duration)
                    {
                        token.ThrowIfCancellationRequested();
                        var progress = Math.Clamp(clock.Elapsed.TotalMilliseconds / duration, 0, 1);
                        var eased = 1 - Math.Pow(1 - progress, 3);
                        viewer.ScrollToVerticalOffset(start + ((target - start) * eased));
                        await Task.Delay(16, token);
                    }
                    viewer.ScrollToVerticalOffset(target);
                }
            }

            if (focusCurrentRow)
            {
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, token);
                if (QueueList.ItemContainerGenerator.ContainerFromItem(current) is ListBoxItem focusTarget)
                    focusTarget.Focus();
                else
                    QueueList.Focus();
            }
        }
        catch (OperationCanceledException) { }
    }

    private void CancelQueueScroll()
    {
        var previous = _queueScrollCancellation;
        _queueScrollCancellation = null;
        previous?.Cancel();
        previous?.Dispose();
    }

    private void OpenContextMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.ContextMenu is not { } menu) return;
        menu.PlacementTarget = element;
        menu.DataContext = element.DataContext;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void QueueList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _queueDragStart = e.GetPosition(QueueList);
        _queueDragStarted = false;
        var container = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
        _queuePointerEntry = container?.DataContext as QueueEntryViewModel;
        _queueDragGrip = container is null
            ? new Point(24, 24)
            : e.GetPosition(container);
    }

    private void QueueList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_viewModel is null
            || _queuePointerEntry is null
            || !_queuePointerEntry.CanReorder
            || e.LeftButton != MouseButtonState.Pressed
            || _queueDragStarted)
            return;

        var position = e.GetPosition(QueueList);
        if (Math.Abs(position.X - _queueDragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(position.Y - _queueDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _queueDragStarted = true;
        var entry = _queuePointerEntry;
        var entries = QueueList.SelectedItems
            .OfType<QueueEntryViewModel>()
            .Where(item => item.CanReorder)
            .ToArray();
        if (!entries.Contains(entry)) entries = [entry];
        _queueDraggedIds = entries.Select(item => item.Entry.Id).ToArray();
        var data = new DataObject();
        data.SetData(typeof(QueueEntryViewModel), entry);
        data.SetData("Dextromethorphan.QueueEntryIds", _queueDraggedIds);
        BeginQueueDragVisuals(entry, entries);
        try
        {
            DragDrop.DoDragDrop(QueueList, data, DragDropEffects.Move);
        }
        finally
        {
            _queueDragStarted = false;
            EndQueueDragVisuals();
            _queuePointerEntry = null;
        }
    }

    private void QueueList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _queuePointerEntry = null;
        if (!_queueDragStarted) ClearInsertionMarker();
    }

    private void QueueList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        _viewModel?.UpdateQueueSelection(QueueList.SelectedItems.OfType<QueueEntryViewModel>());

    private void QueueList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel is null) return;
        if (FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is not QueueEntryViewModel entry)
            return;
        if (_viewModel.PlayQueueEntryCommand.CanExecute(entry))
            _viewModel.PlayQueueEntryCommand.Execute(entry);
        e.Handled = true;
    }

    private void QueueList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_viewModel is null) return;
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.A)
        {
            QueueList.SelectAll();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.None
                 && e.Key == Key.Enter
                 && QueueList.SelectedItem is QueueEntryViewModel entry
                 && _viewModel.PlayQueueEntryCommand.CanExecute(entry))
        {
            _viewModel.PlayQueueEntryCommand.Execute(entry);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete)
        {
            _viewModel.RemoveSelectedQueueCommand.Execute(null);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Up)
        {
            _viewModel.MoveSelectedQueueBy(-1);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Down)
        {
            _viewModel.MoveSelectedQueueBy(1);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Z)
        {
            _viewModel.UndoQueueCommand.Execute(null);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Y)
        {
            _viewModel.RedoQueueCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void QueueList_DragOver(object sender, DragEventArgs e)
    {
        var isQueueMove = e.Data.GetDataPresent("Dextromethorphan.QueueEntryIds");
        var isTrackDrop = e.Data.GetDataPresent("Dextromethorphan.TrackPaths");
        if (!isQueueMove && !isTrackDrop)
        {
            e.Effects = DragDropEffects.None;
            ClearInsertionMarker();
            e.Handled = true;
            return;
        }

        var pointer = e.GetPosition(QueueList);
        if (Window.GetWindow(this) is MainWindow mainWindow)
            mainWindow.UpdateDragPreviewPosition(e, _queueDragGrip);

        UpdateQueueEdgeScroll(pointer);
        var hit = QueueList.InputHitTest(pointer) as DependencyObject;
        var targetContainer = FindVisualParent<ListBoxItem>(hit);
        if (isQueueMove && targetContainer?.DataContext is QueueEntryViewModel { IsPast: true })
        {
            e.Effects = DragDropEffects.None;
            ClearInsertionMarker();
            e.Handled = true;
            return;
        }

        e.Effects = isQueueMove ? DragDropEffects.Move : DragDropEffects.Copy;
        UpdateQueueInsertionMarker(pointer, targetContainer);
        e.Handled = true;
    }

    private void QueueList_DragLeave(object sender, DragEventArgs e) => ClearInsertionMarker();

    private void QueueList_Drop(object sender, DragEventArgs e)
    {
        var targetIndex = _queueInsertionPlaybackIndex;
        ClearInsertionMarker();
        if (_viewModel is null) return;

        if (e.Data.GetData("Dextromethorphan.TrackPaths") is string[] paths)
        {
            _viewModel.AddPathsToQueue(paths, targetIndex > 0 ? targetIndex : null);
            e.Handled = true;
            return;
        }
        if (e.Data.GetData("Dextromethorphan.QueueEntryIds") is Guid[] ids)
            _viewModel.MoveQueueEntries(ids, targetIndex < 1 ? 1 : targetIndex);
        e.Handled = true;
    }

    private void BeginQueueDragVisuals(
        QueueEntryViewModel primaryEntry,
        IReadOnlyCollection<QueueEntryViewModel> entries)
    {
        _queueDragSourceContainers.Clear();
        foreach (var item in entries)
        {
            if (QueueList.ItemContainerGenerator.ContainerFromItem(item) is not ListBoxItem container)
                continue;
            _queueDragSourceContainers.Add(container);
        }

        if (QueueList.ItemContainerGenerator.ContainerFromItem(primaryEntry) is ListBoxItem source
            && Window.GetWindow(this) is MainWindow mainWindow)
        {
            FrameworkElement previewSource =
                FindVisualChild<ContentPresenter>(source) is { } content ? content : source;
            mainWindow.BeginQueueElementDragPreview(previewSource, entries.Count, _queueDragGrip);
        }

        foreach (var container in _queueDragSourceContainers)
            AnimateQueueSourceOpacity(container, 0.28, 90);
    }

    private void EndQueueDragVisuals()
    {
        ClearInsertionMarker();
        foreach (var container in _queueDragSourceContainers)
            AnimateQueueSourceOpacity(container, 1, 90);
        _queueDragSourceContainers.Clear();
        if (Window.GetWindow(this) is MainWindow mainWindow)
            mainWindow.EndQueueElementDragPreview();
        _queueDraggedIds = [];
        Dispatcher.BeginInvoke(
            () => _ = FollowCurrentQueueEntryAsync(expectedId: null, focusCurrentRow: false),
            DispatcherPriority.Loaded);
    }

    private void AnimateQueueSourceOpacity(ListBoxItem container, double target, double durationMilliseconds)
    {
        container.BeginAnimation(OpacityProperty, null);
        var start = container.Opacity;
        if (_viewModel is null || !MotionPolicy.IsEnabled(_viewModel.AnimationsEnabled))
        {
            container.Opacity = target;
            return;
        }

        container.Opacity = target;
        container.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(start, target, TimeSpan.FromMilliseconds(durationMilliseconds))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
    }

    private void UpdateQueueInsertionMarker(Point pointer, ListBoxItem? targetContainer)
    {
        double lineY;
        if (targetContainer?.DataContext is QueueEntryViewModel target)
        {
            var targetTop = targetContainer.TranslatePoint(new Point(0, 0), QueueList).Y;
            var after = pointer.Y >= targetTop + targetContainer.ActualHeight / 2;
            if (target.IsPlaying)
            {
                _queueInsertionPlaybackIndex = 1;
                lineY = targetTop + targetContainer.ActualHeight;
            }
            else
            {
                _queueInsertionPlaybackIndex = Math.Max(1, target.PlaybackIndex + (after ? 1 : 0));
                lineY = targetTop + (after ? targetContainer.ActualHeight : 0);
            }
        }
        else
        {
            var queueCount = _viewModel?.QueuePlaybackCount() ?? 0;
            _queueInsertionPlaybackIndex = Math.Max(1, queueCount);
            QueueEntryViewModel? last = null;
            if (_viewModel is { Queue.Count: > 0 })
            {
                last = _viewModel.Queue[^1].PlaybackIndex >= 0
                    ? _viewModel.Queue[^1]
                    : _viewModel.Queue.LastOrDefault(entry => entry.PlaybackIndex >= 0);
            }

            if (last is not null
                && QueueList.ItemContainerGenerator.ContainerFromItem(last) is ListBoxItem lastContainer)
            {
                lineY = lastContainer.TranslatePoint(new Point(0, lastContainer.ActualHeight), QueueList).Y;
            }
            else
            {
                lineY = Math.Clamp(pointer.Y, 2, Math.Max(2, QueueList.ActualHeight - 2));
            }
        }

        if (QueueDropIndicator.RenderTransform is TranslateTransform transform)
            transform.Y = Math.Clamp(lineY - 1, 0, Math.Max(0, QueueList.ActualHeight - 2));
        if (QueueDropIndicator.Visibility == Visibility.Visible) return;

        QueueDropIndicator.Visibility = Visibility.Visible;
        QueueDropIndicator.Opacity = 1;
        if (_viewModel is null || !MotionPolicy.IsEnabled(_viewModel.AnimationsEnabled)) return;

        QueueDropIndicator.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(90))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
    }

    private void UpdateQueueEdgeScroll(Point pointer)
    {
        if (DateTimeOffset.UtcNow - _lastQueueEdgeScroll < TimeSpan.FromMilliseconds(16)) return;
        var viewer = FindVisualChild<ScrollViewer>(QueueList);
        if (viewer is null || viewer.ScrollableHeight <= 0) return;

        const double edge = 52;
        const double step = 15;
        if (pointer.Y < edge)
            viewer.ScrollToVerticalOffset(Math.Max(0, viewer.VerticalOffset - step));
        else if (pointer.Y > QueueList.ActualHeight - edge)
            viewer.ScrollToVerticalOffset(Math.Min(viewer.ScrollableHeight, viewer.VerticalOffset + step));
        else
            return;

        _lastQueueEdgeScroll = DateTimeOffset.UtcNow;
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child is not null)
        {
            if (child is T match) return match;
            child = VisualTreeHelper.GetParent(child);
        }
        return null;
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindVisualChild<T>(child) is { } nested) return nested;
        }
        return null;
    }
}
