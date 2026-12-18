using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Dextromethorphan.App.UI;

namespace Dextromethorphan.App;

/// <summary>Adaptive shelf, search affordances and native shell chrome.</summary>
public partial class MainWindow
{
    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        ResolveResponsiveShellElements();
        InstallCompactTitleBarActions();
        SearchBox.LostKeyboardFocus -= CompactSearch_LostKeyboardFocus;
        SearchBox.LostKeyboardFocus += CompactSearch_LostKeyboardFocus;
        ApplyResponsiveShellLayout();
        UpdateMaximizePresentation();
    }

    private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) ApplyResponsiveShellLayout();
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        UpdateMaximizePresentation();
        ViewModel.SetWindowMinimized(WindowState == WindowState.Minimized);
    }

    private void ResolveResponsiveShellElements()
    {
        _titleBarGrid = TitleBarHost.Child as Grid;
        _titleSearchHost = SearchHost;
        _titleUtilityHost = TitleUtilities;
        _maximizeWindowButton = MaxRestoreButton;
        _queuePanel = QueueInspectorPanel;
        _playerGrid = PlayerBody;
    }

    private void InstallCompactTitleBarActions()
    {
        if (_titleUtilityHost is null || _compactSearchButton is not null) return;

        _compactSearchButton = new Button
        {
            Content = "\uE721",
            ToolTip = "Search library (Ctrl+F)",
            Style = TryFindResource("IconButton") as Style,
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetName(_compactSearchButton, "Search library");
        _compactSearchButton.Click += (_, _) => FocusSearchBox();
        _titleUtilityHost.Children.Insert(0, _compactSearchButton);

        var buttons = _titleUtilityHost.Children.OfType<Button>().ToArray();
        _missingFilesButton = buttons.FirstOrDefault(value =>
            value != _compactSearchButton
            && string.Equals(value.ToolTip as string, "Missing files", StringComparison.Ordinal));
        _secondaryTitleUtilities = buttons
            .Where(value => value != _compactSearchButton
                            && value != _missingFilesButton
                            && value.ToolTip is string tooltip
                            && tooltip is "Favorites" or "Audio diagnostics")
            .ToArray();
        var more = buttons.FirstOrDefault(value =>
            string.Equals(value.ToolTip as string, "More library views", StringComparison.Ordinal));
        if (more?.ContextMenu is null
            || more.ContextMenu.Items.OfType<MenuItem>().Any(value =>
                Equals(value.Tag, "responsive-title-actions")))
            return;

        more.ContextMenu.Items.Add(new Separator());
        var search = new MenuItem
        {
            Header = "Search library",
            InputGestureText = "Ctrl+F",
            Tag = "responsive-title-actions"
        };
        search.Click += (_, _) => FocusSearchBox();
        more.ContextMenu.Items.Add(search);
        var favorites = new MenuItem { Header = "Favorites" };
        favorites.Click += (_, _) => ViewModel.NavigateCommand.Execute("Favorites");
        more.ContextMenu.Items.Add(favorites);
        _overflowMissingFilesItem = new MenuItem
        {
            Header = "Missing files",
            IsEnabled = ViewModel.HasMissingTracks
        };
        _overflowMissingFilesItem.Click += (_, _) =>
            ViewModel.NavigateCommand.Execute("Missing");
        more.ContextMenu.Items.Add(_overflowMissingFilesItem);
        var diagnostics = new MenuItem { Header = "Audio diagnostics" };
        diagnostics.Click += (_, _) => ViewModel.ToggleDiagnosticsCommand.Execute(null);
        more.ContextMenu.Items.Add(diagnostics);
    }

    private void FocusSearchBox()
    {
        // An explicit Search command (including the system shortcut) needs a real,
        // editable field. Don't send focus to hidden chrome or change the user's
        // fullscreen preference; return to the saved window just as F11 would.
        if (_isFullScreen && TitleBarHost.Visibility != Visibility.Visible)
        {
            ExitFullScreen();
            UpdateLayout();
        }
        if (!ResponsiveShellMetrics.ForWidth(ActualWidth).ShowFullSearch)
        {
            _compactSearchOpen = true;
            ApplyResponsiveShellLayout();
            SearchHost.UpdateLayout();
        }
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void CompactSearch_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_compactSearchOpen || SearchBox.IsKeyboardFocusWithin) return;
        _compactSearchOpen = false;
        ApplyResponsiveShellLayout();
    }

    private void ShelfHeader_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // React to the space the library actually owns, not the monitor width:
        // the user can dock a wide queue on either side.
        if (!e.WidthChanged || ShelfHeading is null || ShelfActions is null || e.NewSize.Width <= 0) return;
        var stacked = RecordShelfMetrics.StackActions(e.NewSize.Width);
        Grid.SetColumnSpan(ShelfHeading, stacked ? 2 : 1);
        Grid.SetRow(ShelfActions, stacked ? 1 : 0);
        Grid.SetColumn(ShelfActions, stacked ? 0 : 1);
        Grid.SetColumnSpan(ShelfActions, stacked ? 2 : 1);
        ShelfActions.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        ShelfActions.Margin = stacked ? new Thickness(0, 6, 0, 0) : new Thickness(0);
    }

    private void ApplyResponsiveShellLayout()
    {
        if (ShellRoot.IsLoaded && ShellRoot.ActualWidth > 0) ApplyShellLayoutForWidth(ActualWidth);
    }

    // The same layout operation is used for real resizes and offscreen WPF qualification.
    // No settings writes or inserted dummy controls are needed to exercise narrow mode.
    internal void ApplyShellLayoutForWidth(double width)
    {
        if (_titleBarGrid is null)
        {
            ResolveResponsiveShellElements();
            InstallCompactTitleBarActions();
        }
        if (_titleBarGrid is null) return;
        var metrics = ResponsiveShellMetrics.ForWidth(width);
        if (metrics.ShowFullSearch) _compactSearchOpen = false;
        var showSearchField = metrics.ShowFullSearch || _compactSearchOpen;
        if (_titleSearchHost is not null)
            _titleSearchHost.Visibility = showSearchField
                ? Visibility.Visible
                : Visibility.Collapsed;
        if (_titleBarGrid.ColumnDefinitions.Count > 2)
            _titleBarGrid.ColumnDefinitions[2].Width = new GridLength(_compactSearchOpen ? 200 : metrics.SearchWidth);
        if (_compactSearchButton is not null)
            _compactSearchButton.Visibility = showSearchField
                ? Visibility.Collapsed
                : Visibility.Visible;
        foreach (var button in _secondaryTitleUtilities)
        {
            button.Visibility = metrics.ShowSecondaryUtilities
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        UpdateMissingFilesButtonVisibility(metrics);

        var inspectorWidth = ViewModel.QueuePanelExpanded
            ? Math.Min(metrics.QueueMaximumWidth, ViewModel.SettingsWorkspace.QueuePanelWidth)
            : 0;
        var preferCompactRail = ViewModel.SettingsWorkspace.LibraryRailCompact;
        var shelf = RecordShelfMetrics.ForWindow(width, inspectorWidth, preferCompactRail);
        var wideRail = shelf.ShowRailLabels;
        LibraryRail.Width = shelf.RailWidth;
        RailDensity.SetCompact(LibraryRail, !wideRail);
        LibraryDensityButton.HorizontalAlignment = wideRail ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        LibraryDensityButton.Content = preferCompactRail ? "\uE76C" : "\uE76B";
        var railToggle = preferCompactRail ? "Use automatic library sidebar width" : "Keep library sidebar compact";
        LibraryDensityButton.ToolTip = railToggle;
        AutomationProperties.SetName(LibraryDensityButton, railToggle);
        AutomationProperties.SetItemStatus(LibraryDensityButton, wideRail ? "Labels shown" : "Icons only");
        LibraryCaption.Visibility = PlaybackCaption.Visibility = wideRail ? Visibility.Visible : Visibility.Collapsed;
        CollectionSidebarColumn.Width = new GridLength(metrics.WidthClass switch
        {
            ShellWidthClass.Compact => 134, ShellWidthClass.Medium => 175, _ => 214
        });
        CollectionSleeve.Width = CollectionSleeve.Height = wideRail ? 120 : metrics.WidthClass == ShellWidthClass.Compact ? 76 : 96;
        if (_queuePanel is not null)
            _queuePanel.MaxWidth = metrics.QueueMaximumWidth;
        ApplyTransportLayout(FloatingTransport.ActualWidth, metrics);
    }

    private void QueueInspector_DismissInvoked(object? sender, EventArgs e)
    {
        // Click is raised before the command hides the inspector. Return focus
        // to the control that restores it instead of dropping it on the window.
        if (TransportQueueButton.IsVisible) TransportQueueButton.Focus();
        else if (MiniOptionsButton.IsVisible) MiniOptionsButton.Focus();
    }

    private void LibraryDensityButton_Click(object sender, RoutedEventArgs e) =>
        ViewModel.SettingsWorkspace.LibraryRailCompact = !ViewModel.SettingsWorkspace.LibraryRailCompact;

    private void ShellDensityPreferenceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModels.SettingsWorkspaceViewModel.IsClassicPlayerLayout))
            RefitTransport();
        if (e.PropertyName is nameof(ViewModels.SettingsWorkspaceViewModel.LibraryRailCompact)
            or nameof(ViewModels.SettingsWorkspaceViewModel.QueuePanelWidth))
            ApplyResponsiveShellLayout();
    }

    private void UpdateMaximizePresentation()
    {
        if (_maximizeWindowButton is null) return;
        var maximized = WindowState == WindowState.Maximized;
        _maximizeWindowButton.Content = maximized ? "\uE923" : "\uE922";
        _maximizeWindowButton.ToolTip = maximized ? "Restore" : "Maximize";
        AutomationProperties.SetName(
            _maximizeWindowButton,
            maximized ? "Restore window" : "Maximize window");
    }

    private void HandleMonitorEnvironmentChanged()
    {
        _windowPlacement.EnsureVisible(this);
        ApplyResponsiveShellLayout();
    }

}
