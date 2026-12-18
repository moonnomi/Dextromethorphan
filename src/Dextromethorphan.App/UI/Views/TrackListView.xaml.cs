using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Models;
using Microsoft.Win32;

namespace Dextromethorphan.App.UI.Views;

public partial class TrackListView : UserControl
{
    private Point _dragStart;
    private ListBoxItem? _dragSource;
    private bool _dragStarted;
    private bool _presentationRefreshPending;
    private bool _applyingPresentation;
    private IReadOnlyList<TrackColumnLayoutEntry>? _columnLayout;
    public TrackListView()
    {
        InitializeComponent();
        DataContextChanged += TrackListView_DataContextChanged;
        IsVisibleChanged += (_, _) => SchedulePresentationRefresh();
    }

    // One width for every realized row and the stationary header. Without an explicit
    // constraint, a horizontally scrollable ItemsPresenter sizes star columns to each
    // row's text, so metadata and column labels drift on a narrow window.
    private static readonly DependencyPropertyKey RowContentWidthPropertyKey =
        DependencyProperty.RegisterReadOnly(nameof(RowContentWidth), typeof(double),
            typeof(TrackListView), new PropertyMetadata(0d));
    public static readonly DependencyProperty RowContentWidthProperty = RowContentWidthPropertyKey.DependencyProperty;
    public double RowContentWidth => (double)GetValue(RowContentWidthProperty);
    private const double RowInset = 6;

    public bool RetainRowsOnHide { get; set; }
    internal ListBox List => TrackList;
    public event RoutedEventHandler? TrackListReady;
    public event ScrollChangedEventHandler? TrackScrollChanged;

    private void TrackListView_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        _columnLayout = null;
        if (e.OldValue is MainViewModel oldViewModel)
            oldViewModel.PropertyChanged -= ViewModel_PropertyChanged;
        if (e.NewValue is MainViewModel viewModel)
            viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _applyingPresentation = true;
        try { TrackList.ItemsSource = null; }
        finally { _applyingPresentation = false; }
        SchedulePresentationRefresh();
    }

    private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.TrackColumnOrder) or nameof(MainViewModel.VisibleTrackColumns) or nameof(MainViewModel.TrackColumnWidths))
        {
            _columnLayout = null;
            Dispatcher.BeginInvoke(ApplyVisibleRows, DispatcherPriority.Loaded);
        }
        if (e.PropertyName is nameof(MainViewModel.BrowseTracks) or nameof(MainViewModel.SelectedTrack) && IsVisible)
            SchedulePresentationRefresh();
    }

    private void SchedulePresentationRefresh()
    {
        if (_presentationRefreshPending) return;
        _presentationRefreshPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.DataBind, () =>
        {
            _presentationRefreshPending = false;
            _applyingPresentation = true;
            try
            {
                if (!IsVisible || DataContext is not MainViewModel viewModel)
                {
                    if (!RetainRowsOnHide) TrackList.ItemsSource = null;
                    return;
                }

                if (!ReferenceEquals(TrackList.ItemsSource, viewModel.BrowseTracks))
                    TrackList.ItemsSource = viewModel.BrowseTracks;
                if (!ReferenceEquals(TrackList.SelectedItem, viewModel.SelectedTrack))
                    TrackList.SelectedItem = viewModel.SelectedTrack;
                if (_columnLayout is null) ApplyVisibleRows();
                viewModel.SetSelectedTracks(TrackList.SelectedItems.OfType<Track>());
            }
            finally { _applyingPresentation = false; }
        });
    }

    private void TrackRow_Loaded(object sender, RoutedEventArgs e) => ApplyRowLayout(sender as Grid);

    private void ApplyVisibleRows()
    {
        if (!TrackList.IsVisible) return;
        ApplyRowLayout(ColumnHeaderGrid);
        UpdateHeaderGeometry();
        if (FindVisualChild<VirtualizingStackPanel>(TrackList) is not { } rows) return;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(rows); index++)
        {
            if (VisualTreeHelper.GetChild(rows, index) is ListBoxItem container
                && FindVisualChild<Grid>(container) is { } row)
                ApplyRowLayout(row);
        }
    }

    private void ApplyRowLayout(Grid? row)
    {
        if (row is null
            || DataContext is not MainViewModel viewModel
            || row.ColumnDefinitions.Count < TrackListColumnLayout.ColumnNames.Count)
            return;
        var children = row.Children
            .OfType<FrameworkElement>()
            .Where(child => child.Tag is string)
            .ToDictionary(
                child => (string)child.Tag,
                StringComparer.OrdinalIgnoreCase);
        var layout = _columnLayout ??= TrackListColumnLayout.Resolve(
            viewModel.TrackColumnOrder,
            viewModel.VisibleTrackColumns,
            viewModel.TrackColumnWidths);
        foreach (var column in layout)
        {
            row.ColumnDefinitions[column.DisplayIndex].Width = column.Width;
            if (!children.TryGetValue(column.Name, out var child)) continue;
            Grid.SetColumn(child, column.DisplayIndex);
            child.Visibility = column.IsVisible
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) return match;
            if (FindVisualChild<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private void TrackList_Loaded(object sender, RoutedEventArgs e)
    {
        ApplyVisibleRows();
        SchedulePresentationRefresh();
        TrackListReady?.Invoke(TrackList, e);
    }

    private void TrackList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_applyingPresentation && IsVisible && DataContext is MainViewModel viewModel
            && ReferenceEquals(TrackList.ItemsSource, viewModel.BrowseTracks))
        {
            viewModel.SelectedTrack = TrackList.SelectedItem as Track;
            viewModel.SetSelectedTracks(TrackList.SelectedItems.OfType<Track>());
        }
    }

    private void TrackList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is ScrollViewer viewer &&
            (e.ViewportWidthChange != 0 || e.HorizontalChange != 0 || e.ExtentWidthChange != 0))
            UpdateHeaderGeometry(viewer);
        TrackScrollChanged?.Invoke(TrackList, e);
    }

    private void UpdateHeaderGeometry(ScrollViewer? viewer = null)
    {
        if (_columnLayout is null || !IsVisible) return;
        viewer ??= FindVisualChild<ScrollViewer>(TrackList);
        var viewportWidth = viewer?.ViewportWidth ?? 0;
        if (viewportWidth <= 0 || !double.IsFinite(viewportWidth)) viewportWidth = TrackList.ActualWidth;
        if (viewportWidth <= 0) return;

        // Respect stored pixel widths. Give flexible fields a readable floor rather than
        // sacrificing all of Title/Artist when a secondary pane or narrow window is open.
        var minWidth = _columnLayout.Where(c => c.IsVisible).Sum(c => c.Width.IsAbsolute
            ? c.Width.Value
            : c.Name switch { "Title" => 148d, "Source" => 160d, _ => 96d });
        var width = Math.Max(minWidth, viewportWidth - 2 * RowInset);
        if (Math.Abs(RowContentWidth - width) > 0.05)
            SetValue(RowContentWidthPropertyKey, width);
        Canvas.SetLeft(ColumnHeaderGrid, RowInset - (viewer?.HorizontalOffset ?? 0));
    }

    private void TrackList_MouseDoubleClick(
        object sender,
        MouseButtonEventArgs e)
    {
        if (DataContext is MainViewModel viewModel
            && viewModel.PlaySelectedCommand.CanExecute(null))
            viewModel.PlaySelectedCommand.Execute(null);
    }

    private void TrackList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.A)
        {
            TrackList.SelectAll();
            if (DataContext is MainViewModel viewModel) viewModel.SetSelectedTracks(TrackList.SelectedItems.OfType<Track>());
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.None
                 && e.Key == Key.Enter
                 && DataContext is MainViewModel viewModel
                 && viewModel.PlaySelectedCommand.CanExecute(null))
        {
            viewModel.PlaySelectedCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void TrackList_PreviewMouseLeftButtonDown(
        object sender,
        MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(TrackList);
        _dragSource = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
        _dragStarted = false;
    }

    private void TrackList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed
            || _dragStarted
            || _dragSource is null) return;
        var point = e.GetPosition(TrackList);
        if (Math.Abs(point.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(point.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var tracks = TrackList.SelectedItems.OfType<Track>().ToArray();
        if (tracks.Length == 0 && _dragSource.DataContext is Track primary)
            tracks = [primary];
        if (tracks.Length == 0) return;

        _dragStarted = true;
        var window = Window.GetWindow(this) as MainWindow;
        var primaryTrack = _dragSource.DataContext as Track ?? tracks[0];
        var artworkPath = (DataContext as MainViewModel)?.GetTrackArtworkPath(primaryTrack)
            ?? primaryTrack.ArtworkPath;
        window?.BeginTrackDragPreview(
            primaryTrack.Title,
            primaryTrack.DisplayArtist,
            artworkPath,
            "♪",
            tracks.Length);
        try
        {
            DragDrop.DoDragDrop(
                TrackList,
                new DataObject(
                    "Dextromethorphan.TrackPaths",
                    tracks.Select(track => track.Path).ToArray()),
                DragDropEffects.Copy | DragDropEffects.Move);
        }
        finally
        {
            window?.EndTrackDragPreview();
            _dragStarted = false;
            _dragSource = null;
        }
    }

    private void TrackList_PreviewMouseLeftButtonUp(
        object sender,
        MouseButtonEventArgs e)
    {
        _dragSource = null;
        if (!_dragStarted)
            (Window.GetWindow(this) as MainWindow)?.EndTrackDragPreview();
    }

    internal static DragDropEffects ResolveDropEffect(
        bool hasTrackPaths,
        DragDropEffects allowedEffects,
        bool isPlaylistTarget)
    {
        if (!hasTrackPaths) return DragDropEffects.None;
        if (isPlaylistTarget && (allowedEffects & DragDropEffects.Move) != 0)
            return DragDropEffects.Move;
        if ((allowedEffects & DragDropEffects.Copy) != 0)
            return DragDropEffects.Copy;
        if ((allowedEffects & DragDropEffects.Move) != 0)
            return DragDropEffects.Move;
        return DragDropEffects.None;
    }

    private void TrackList_DragOver(object sender, DragEventArgs e)
    {
        var isPlaylistTarget = DataContext is MainViewModel
        {
            IsPlaylistView: true,
            SelectedCard.PlaylistId: not null
        };
        e.Effects = ResolveDropEffect(
            e.Data.GetDataPresent("Dextromethorphan.TrackPaths"),
            e.AllowedEffects,
            isPlaylistTarget);
        e.Handled = true;
    }

    private async void TrackList_Drop(object sender, DragEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel || !e.Data.GetDataPresent("Dextromethorphan.TrackPaths")) return;
        try
        {
            var paths = e.Data.GetData("Dextromethorphan.TrackPaths") as string[] ?? [];
            if (viewModel.IsPlaylistView && viewModel.SelectedCard?.PlaylistId is not null)
            {
                var target = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
                var index = target is null ? TrackList.Items.Count : TrackList.ItemContainerGenerator.IndexFromContainer(target);
                var isReorder = paths.Any(path => viewModel.BrowseTracks.Any(track => track.Path.Equals(path, StringComparison.OrdinalIgnoreCase)));
                if (isReorder) await viewModel.MoveTracksInPlaylistAsync(viewModel.SelectedCard, paths, index);
                else await viewModel.AddPathsToPlaylistAsync(viewModel.SelectedCard, paths);
            }
            else
            {
                viewModel.AddPathsToQueue(paths);
            }
            e.Handled = true;
        }
        catch (Exception exception)
        {
            ErrorDialog.Show(Window.GetWindow(this), exception, string.Empty, true, "Track drop failed");
        }
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
        => DependencyObjectTree.FindAncestor<T>(child);

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        TrackList.SelectAll();
        if (DataContext is MainViewModel viewModel) viewModel.SetSelectedTracks(TrackList.SelectedItems.OfType<Track>());
    }

    private async void RatingStar_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Track track } button
            || DataContext is not MainViewModel viewModel
            || !int.TryParse(button.Tag?.ToString(), out var rating))
            return;
        e.Handled = true;
        try
        {
            await viewModel.SetTrackRatingAsync(track, track.Rating == rating ? 0 : rating);
        }
        catch (Exception exception)
        {
            ErrorDialog.Show(Window.GetWindow(this), exception, string.Empty, true, "Track rating could not be updated");
        }
    }

    private async void LocateMissing_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (TrackList.SelectedItem is not Track
            {
                IsMissing: true
            } track
            || DataContext is not MainViewModel viewModel)
            return;

        var dialog = new OpenFileDialog
        {
            Title = $"Locate {track.Title}",
            CheckFileExists = true,
            Multiselect = false,
            Filter = "Audio files|*.flac;*.mp3;*.m4a;*.mp4;*.alac;*.wav;*.wave;*.aif;*.aiff;*.dsf;*.dff;*.ogg;*.opus;*.aac;*.wma|All files|*.*"
        };
        var oldDirectory = Path.GetDirectoryName(track.Path);
        if (!string.IsNullOrWhiteSpace(oldDirectory)
            && Directory.Exists(oldDirectory))
            dialog.InitialDirectory = oldDirectory;

        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            await viewModel.RelinkMissingTrackAsync(
                track,
                dialog.FileName);
        }
        catch (Exception exception)
        {
            ErrorDialog.Show(Window.GetWindow(this), exception, string.Empty, true, "Missing track could not be relinked");
        }
    }
}
