using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Tests;

public sealed partial class PlaybackLifecycleAndCoordinatorTests
{
    [Fact]
    public async Task BrowserTabsKeepIndependentHistoryOptionsAndPlayback()
    {
        await using var h = new MainViewModelHarness();
        var vm = h.ViewModel;
        var track = CreateTrack(1, @"C:\fixture\amber.flac", "Amber", "Demo", "Ochre", 90);
        h.Repository.AllTracks = [track];
        await vm.InitializeAsync();
        h.Queue.Replace([track], 0);
        h.Audio.RaiseStateChanged(new PlaybackSnapshot(track, PlaybackState.Playing, TimeSpan.FromSeconds(11), track.Duration, .6));
        var queueId = Assert.Single(h.Queue.Items).Id;
        var first = vm.ActiveBrowserTab;
        vm.NavigateCommand.Execute("Songs");
        vm.SortBy = "Year";
        vm.SortDescending = true;
        vm.OpenBrowserTab();
        var second = vm.ActiveBrowserTab;
        Assert.Equal("Albums", second.Title);
        Assert.False(vm.CanGoBackInTab);
        vm.NavigateCommand.Execute("Songs");
        vm.SortBy = "Rating";
        vm.SortDescending = false;
        vm.QuickFilter = "lossless";
        vm.ActivateBrowserTab(first);
        Assert.Equal("Songs", vm.CurrentView);
        Assert.Equal("Year", vm.SortBy);
        Assert.True(vm.SortDescending);
        Assert.Equal("", vm.QuickFilter);
        Assert.True(vm.NavigateBack());
        Assert.Equal("Albums", vm.CurrentView);
        Assert.False(vm.NavigateBack());
        vm.ActivateBrowserTab(second);
        Assert.Equal("Songs", vm.CurrentView);
        Assert.Equal("Rating", vm.SortBy);
        Assert.False(vm.SortDescending);
        Assert.Equal("lossless", vm.QuickFilter);
        Assert.False(vm.NavigateForward());
        vm.ActivateBrowserTab(first);
        Assert.True(vm.NavigateForward());
        Assert.Equal("Year", vm.SortBy);
        Assert.Equal(queueId, Assert.Single(h.Queue.Items).Id);
        Assert.Equal("Amber", vm.CurrentTitle);
        Assert.Equal(0, h.Audio.StopCount);
    }

    [Fact]
    public async Task BrowserTabsRestoreFilteredDetailAndOpenWholeCollectionSeparately()
    {
        await using var h = new MainViewModelHarness();
        var vm = h.ViewModel;
        h.Repository.AllTracks =
        [
            CreateTrack(1, @"C:\fixture\1.flac", "Amber", "Demo", "Ochre", 62),
            CreateTrack(2, @"C:\fixture\2.flac", "Copper", "Demo", "Ochre", 71),
            CreateTrack(3, @"C:\fixture\3.flac", "Birch", "Other", "Ivory", 81)
        ];
        await vm.InitializeAsync();
        vm.SearchText = "Amber";
        await h.WaitUntilAsync(() => vm.AllTracks.Count == 1 && vm.GalleryGroups.Count == 1);
        var card = Assert.Single(vm.GalleryGroups);
        vm.SelectGroupCommand.Execute(card);
        Assert.True(vm.IsCollectionDetailOpen);
        Assert.Equal("Amber", Assert.Single(vm.BrowseTracks).Title);
        var first = vm.ActiveBrowserTab;
        vm.NewBrowserTabCommand.Execute(card);
        await h.WaitUntilAsync(() => !vm.IsBrowserTabLoading && vm.BrowseTracks.Count == 2);
        Assert.Equal("", vm.SearchText);
        Assert.True(vm.IsCollectionDetailOpen);
        Assert.Equal("Ochre", vm.ActiveBrowserTab.Title);
        Assert.False(vm.CanGoBackInTab);
        vm.ActivateBrowserTab(first);
        await h.WaitUntilAsync(() => !vm.IsBrowserTabLoading && vm.BrowseTracks.Count == 1);
        Assert.True(vm.IsCollectionDetailOpen);
        Assert.Equal("Amber", vm.SearchText);
        Assert.Equal("Amber", Assert.Single(vm.BrowseTracks).Title);
        Assert.Equal("Ochre · Amber", first.Title);
        Assert.True(vm.NavigateBack());
        Assert.True(vm.IsGroupView);
        Assert.Equal("Amber", vm.SearchText);
    }

    [Fact]
    public async Task BrowserTabsDoNotApplyLateResultsToTheNextTab()
    {
        await using var h = new MainViewModelHarness();
        var vm = h.ViewModel;
        var amber = CreateTrack(1, @"C:\fixture\amber.flac", "Amber", "Demo", "Ochre", 90);
        var blue = CreateTrack(2, @"C:\fixture\blue.flac", "Blue", "Demo", "Cobalt", 80);
        h.Repository.AllTracks = [amber, blue];
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Repository.OnSearch = async (query, _) =>
        {
            // Simulate a provider that does not honor cancellation.
            if (query == "Amber") { waiting.TrySetResult(); await release.Task; return [amber]; }
            return [blue];
        };
        await vm.InitializeAsync();
        var first = vm.ActiveBrowserTab;
        vm.SearchText = "Amber";
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
        vm.OpenBrowserTab("Songs");
        vm.SearchText = "Blue";
        release.SetResult();
        await h.WaitUntilAsync(() => vm.BrowseTracks.Count == 1 && vm.BrowseTracks[0].Title == "Blue");
        Assert.Equal("Songs · Blue", vm.ActiveBrowserTab.Title);
        vm.ActivateBrowserTab(first);
        await h.WaitUntilAsync(() => !vm.IsBrowserTabLoading && vm.AllTracks.Count == 1 && vm.AllTracks[0].Title == "Amber");
        Assert.Equal("Albums", vm.CurrentView);
        Assert.Equal("Amber", vm.SearchText);
    }

    [Fact]
    public async Task BrowserTabsKeepNestedFolderSelectedAndVisibleAfterDuplication()
    {
        await using var h = new MainViewModelHarness();
        h.Settings.Current.LibrarySources.Add(new LibrarySourceSettings { Path = @"C:\fixture", Enabled = true, WatchEnabled = false });
        h.Repository.AllTracks = [CreateTrack(1, @"C:\fixture\Records\Ochre\Amber.flac", "Amber", "Demo", "Ochre", 63)];
        var vm = h.ViewModel;
        await vm.InitializeAsync();
        vm.NavigateCommand.Execute("Folders");
        var root = Assert.Single(vm.FolderTree);
        var branch = Assert.Single(root.Children);
        var leaf = Assert.Single(branch.Children);
        vm.SelectFolderNode(leaf);
        var first = vm.ActiveBrowserTab;
        vm.OpenBrowserTab(first);
        Assert.Same(leaf, vm.SelectedFolderNode);
        Assert.True(leaf.IsSelected);
        vm.SelectFolderNode(root);
        branch.IsExpanded = false;
        vm.ActivateBrowserTab(first);
        Assert.Same(leaf, vm.SelectedFolderNode);
        Assert.True(leaf.IsSelected);
        Assert.True(branch.IsExpanded);
        Assert.Equal("Ochre", first.Title);
    }

    [Fact]
    public async Task BrowserTabsCloseBackgroundOrLastWithoutEvictingOthers()
    {
        await using var h = new MainViewModelHarness();
        var vm = h.ViewModel;
        var first = vm.ActiveBrowserTab;
        vm.NavigateCommand.Execute("Artists");
        for (var i = 0; i < 17; i++) vm.OpenBrowserTab("Songs");
        Assert.Equal(18, vm.BrowserTabs.Count);
        var last = vm.ActiveBrowserTab;
        vm.CloseBrowserTab(vm.BrowserTabs[4]);
        Assert.Same(last, vm.ActiveBrowserTab);
        vm.CycleBrowserTab(1);
        Assert.Same(first, vm.ActiveBrowserTab);
        Assert.Equal("Artists", vm.CurrentView);
        while (vm.BrowserTabs.Count > 1) vm.CloseBrowserTab(vm.BrowserTabs[^1]);
        vm.CloseBrowserTab(first);
        var replacement = Assert.Single(vm.BrowserTabs);
        Assert.NotSame(first, replacement);
        Assert.Same(vm.ActiveBrowserTab, replacement);
        Assert.Equal("Albums", vm.CurrentView);
        Assert.False(vm.NavigateBack());
    }
}
