using System.Collections.ObjectModel;
using Dextromethorphan.App.UI;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.ViewModels;

public sealed partial class MainViewModel
{
    // Tabs hold identifiers, not copies of tracks, WPF views, queues or audio engines.
    public sealed class BrowserTab : ObservableObject
    {
        private string _title = "Albums";
        private string _glyph = "\uE93C";
        private bool _isActive;
        public string Title { get => _title; internal set => Set(ref _title, value); }
        public string Glyph { get => _glyph; internal set => Set(ref _glyph, value); }
        public bool IsActive { get => _isActive; internal set => Set(ref _isActive, value); }
        internal NavigationEntry Route { get; set; } = new("Albums", null, null, false);
        internal string Query { get; set; } = "";
        internal Stack<NavigationEntry> Back { get; } = new();
        internal Stack<NavigationEntry> Forward { get; } = new();
        internal Dictionary<string, CardSelection> Cards { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, string> Tracks { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, BrowserViewOptions> Options { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal NavigationViewStateStore Scroll { get; } = new();
    }

    internal readonly record struct BrowserViewOptions(string SortBy, bool SortDescending, LibraryDensity Density, int CoverSize, string QuickFilter)
    {
        public static BrowserViewOptions From(ViewSettings options) =>
            new(options.SortBy, options.SortDescending, options.Density, options.CoverSize, options.QuickFilter);
    }

    private BrowserTab _activeBrowserTab = new() { IsActive = true };
    private bool _switchingBrowserTab;
    private string _appliedBrowserQuery = "";
    private NavigationEntry? _pendingBrowserRoute;
    public BrowserTab ActiveBrowserTab => _activeBrowserTab;
    public ObservableCollection<BrowserTab> BrowserTabs { get; } = [];
    public RelayCommand NewBrowserTabCommand { get; private set; } = null!;
    public RelayCommand ActivateBrowserTabCommand { get; private set; } = null!;
    public RelayCommand CloseBrowserTabCommand { get; private set; } = null!;
    public bool CanGoBackInTab => _backHistory.Count != 0;
    public bool CanGoForwardInTab => _forwardHistory.Count != 0;
    public bool IsBrowserTabLoading => _pendingBrowserRoute is not null;
    public bool BrowserTabLoadFailed { get; private set; }

    private void NotifyBrowserHistory()
    {
        Raise(nameof(CanGoBackInTab));
        Raise(nameof(CanGoForwardInTab));
    }

    private void InitializeBrowserTabs()
    {
        BrowserTabs.Add(_activeBrowserTab);
        NewBrowserTabCommand = new(OpenBrowserTab);
        ActivateBrowserTabCommand = new(p => { if (p is BrowserTab tab) ActivateBrowserTab(tab); });
        CloseBrowserTabCommand = new(p => CloseBrowserTab(p as BrowserTab ?? ActiveBrowserTab));
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(CurrentView) or nameof(DetailTabTitle) or nameof(SelectedCard)
                or nameof(IsCollectionDetailOpen) or nameof(SearchText))
                UpdateBrowserTabTitle();
        };
    }

    private void RememberBrowserOptions() =>
        ActiveBrowserTab.Options[CurrentView] = new(_sortBy, _sortDescending, _density, _albumTileSize, _quickFilter);

    private void RememberActiveBrowserTab()
    {
        ActiveBrowserTab.Route = CaptureNavigation();
        ActiveBrowserTab.Query = SearchText;
        RememberBrowserOptions();
        UpdateBrowserTabTitle();
    }

    private void UpdateBrowserTabTitle()
    {
        if (_switchingBrowserTab || IsBrowserTabLoading) return;
        var title = IsCollectionDetailOpen || IsSidebarView ? SelectedCard?.Title ?? CurrentView : CurrentView;
        SetBrowserTabTitle(ActiveBrowserTab, title, CurrentView, SearchText);
    }

    private static void SetBrowserTabTitle(BrowserTab tab, string title, string view, string query)
    {
        tab.Title = string.IsNullOrWhiteSpace(query) ? title : $"{title} · {query.Trim()}";
        tab.Glyph = view switch
        {
            "Albums" => "\uE93C", "Artists" => "\uE716", "Genres" => "\uE8EC",
            "Folders" => "\uE8B7", "Playlists" => "\uE142", "Favorites" => "\uEB51",
            "Now Playing" => "\uE768", "History" or "Recently Played" => "\uE81C", _ => "\uE8D6"
        };
    }

    public void OpenBrowserTab(object? target = null)
    {
        var tab = new BrowserTab();
        var opener = target as BrowserTab ?? ActiveBrowserTab;
        var capturedOutgoing = false;
        if (target is BrowserTab source)
        {
            if (!BrowserTabs.Contains(source)) return;
            if (ReferenceEquals(source, ActiveBrowserTab))
            {
                CaptureOutgoingBrowserTab();
                capturedOutgoing = true;
            }
            tab.Scroll.CopyFrom(source.Scroll);
            tab.Route = source.Route;
            tab.Query = source.Query;
            tab.Title = source.Title;
            tab.Glyph = source.Glyph;
            foreach (var pair in source.Options) tab.Options.Add(pair.Key, pair.Value);
            foreach (var pair in source.Cards) tab.Cards.Add(pair.Key, pair.Value);
            foreach (var pair in source.Tracks) tab.Tracks.Add(pair.Key, pair.Value);
            foreach (var entry in source.Back.Reverse()) tab.Back.Push(entry);
            foreach (var entry in source.Forward.Reverse()) tab.Forward.Push(entry);
        }
        else if (target is LibraryCardViewModel card)
        {
            var view = card.Kind switch
            {
                "Album" => "Albums", "Artist" => "Artists", "Genre" => "Genres",
                "Playlist" => "Playlists", "Folder" => "Folders", _ => null
            };
            if (view is null) return;
            tab.Route = new(view, card.Kind, card.Key, view is "Albums" or "Artists" or "Genres");
            // Like following an album link, a new collection tab opens the whole record,
            // not just the tracks that happened to match the source tab's search.
            SetBrowserTabTitle(tab, card.Title, view, "");
        }
        else if (target is FolderTreeNodeViewModel folder)
        {
            tab.Route = new("Folders", "Folder", folder.FullPath, false);
            SetBrowserTabTitle(tab, folder.Name, "Folders", "");
        }
        else if (target is string view && Views.Contains(view))
        {
            tab.Route = new(view, null, null, false);
            SetBrowserTabTitle(tab, view, view, "");
        }

        // Insert beside the opener. There is no maximum and no silent eviction.
        BrowserTabs.Insert(BrowserTabs.IndexOf(opener) + 1, tab);
        ActivateBrowserTab(tab, capturedOutgoing);
    }

    private void CaptureOutgoingBrowserTab()
    {
        if (!IsBrowserTabLoading) NavigationStarting?.Invoke(this, EventArgs.Empty);
        RememberActiveBrowserTab();
    }

    public void ActivateBrowserTab(BrowserTab tab) => ActivateBrowserTab(tab, capturedOutgoing: false);

    private void ActivateBrowserTab(BrowserTab tab, bool capturedOutgoing)
    {
        if (ReferenceEquals(ActiveBrowserTab, tab) || !BrowserTabs.Contains(tab)) return;
        if (!capturedOutgoing) CaptureOutgoingBrowserTab();
        _switchingBrowserTab = true;
        try
        {
            var previousQuery = SearchText;
            _tasks.CancelSlot("search");
            _tasks.CancelSlot("quick-filter");
            _tasks.CancelSlot("playlist-load");
            ActiveBrowserTab.IsActive = false;
            _activeBrowserTab = tab;
            tab.IsActive = true;
            SetSelectedTrackForView(null);
            _pendingBrowserRoute = null;
            BrowserTabLoadFailed = false;
            _galleryViews.Clear();
            _sidebarViews.Clear();
            _trackViews.Clear();
            Set(ref _searchText, tab.Query, nameof(SearchText));
            Raise(nameof(SearchSuggestions));
            RaiseLibraryState();
            if (CurrentView == tab.Route.View) LoadViewSettings(restoreTabOptions: true);
            else CurrentView = tab.Route.View;

            // The active library projection is shared. Never apply indexes or display rows
            // from a different query while a tab's own query is being materialized.
            if (!string.Equals(previousQuery, tab.Query, StringComparison.Ordinal)
                || !string.Equals(_appliedBrowserQuery, tab.Query, StringComparison.Ordinal))
            {
                _pendingBrowserRoute = tab.Route;
                IsCollectionDetailOpen = false;
                RaiseBrowsePaneVisibility();
                QueueBrowserSearch(tab.Query, delayMilliseconds: 0);
            }
            else RestoreNavigation(tab.Route, captureScroll: false);
        }
        finally { _switchingBrowserTab = false; }
        UpdateBrowserTabTitle();
        Raise(nameof(ActiveBrowserTab));
        NotifyBrowserHistory();
        Raise(nameof(IsBrowserTabLoading));
        Raise(nameof(BrowserTabLoadFailed));
        Raise(nameof(PrimaryViewStateKey));
        Raise(nameof(ContentViewStateKey));
    }

    public void CloseBrowserTab(BrowserTab tab)
    {
        var index = BrowserTabs.IndexOf(tab);
        if (index < 0) return;
        if (ReferenceEquals(ActiveBrowserTab, tab))
        {
            if (BrowserTabs.Count == 1) OpenBrowserTab();
            else ActivateBrowserTab(BrowserTabs[index + 1 < BrowserTabs.Count ? index + 1 : index - 1]);
        }
        BrowserTabs.Remove(tab);
    }

    public void CycleBrowserTab(int direction)
    {
        var count = BrowserTabs.Count;
        if (count > 1)
            ActivateBrowserTab(BrowserTabs[(BrowserTabs.IndexOf(ActiveBrowserTab) + Math.Sign(direction) + count) % count]);
    }

    private void RetargetPendingBrowserRoute(NavigationEntry route)
    {
        _pendingBrowserRoute = route;
        CurrentView = route.View;
        SetBrowserTabTitle(ActiveBrowserTab, route.CardKey ?? route.View, route.View, SearchText);
        RaiseBrowsePaneVisibility();
    }

    private void QueueBrowserSearch(string query, int delayMilliseconds)
    {
        var tab = ActiveBrowserTab;
        _ = _tasks.RunLatest("search", "library", "browse-search", async token =>
        {
            if (delayMilliseconds > 0) await Task.Delay(delayMilliseconds, token);
            await RefreshLibraryAsync(query, token);
        }, onError: _ =>
        {
            if (!ReferenceEquals(tab, ActiveBrowserTab) || SearchText != query) return;
            if (!IsBrowserTabLoading) { ShowNotice("Could not search the library.", ToastSeverity.Warning); return; }
            BrowserTabLoadFailed = true;
            Raise(nameof(BrowserTabLoadFailed));
        }, useThreadPool: true);
    }

    internal void RetryBrowserTabLoad()
    {
        if (!IsBrowserTabLoading) return;
        BrowserTabLoadFailed = false;
        Raise(nameof(BrowserTabLoadFailed));
        QueueBrowserSearch(SearchText, delayMilliseconds: 0);
    }

    private void ApplyBrowserLibraryResult(string query)
    {
        // A refresh builds fresh card instances. Resolve a detail by its stable identity,
        // never by old track indexes (which may now refer to an entirely different track).
        var route = _pendingBrowserRoute
            ?? (_appliedBrowserQuery == query && IsCollectionDetailOpen ? CaptureNavigation() : null);
        _appliedBrowserQuery = query;
        _pendingBrowserRoute = null;
        BrowserTabLoadFailed = false;
        if (route is null) ApplyCurrentView(true);
        else RestoreNavigation(route, captureScroll: false);
        UpdateBrowserTabTitle();
        Raise(nameof(IsBrowserTabLoading));
        Raise(nameof(BrowserTabLoadFailed));
        Raise(nameof(PrimaryViewStateKey));
        Raise(nameof(ContentViewStateKey));
    }
}
