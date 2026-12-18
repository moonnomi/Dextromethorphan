using System.Reflection;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using Dextromethorphan.App.UI;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Tests;

public sealed partial class PlaybackLifecycleAndCoordinatorTests
{
    [Fact]
    public async Task AssistiveSelectionAndSeekRunRealCommandsAndKeepNativeBindings()
    {
        await using var h = new MainViewModelHarness();
        var vm = h.ViewModel;
        var track = CreateTrack(1, @"C:\fixture\a.flac", "Amber", "Demo", "Ochre", 90);
        var snapshot = new PlaybackSnapshot(track, PlaybackState.Paused, TimeSpan.FromSeconds(11), track.Duration, .6);
        h.Audio.RaiseStateChanged(snapshot);
        await OnShellAuditStaAsync(() =>
        {
            var calls = 0;
            var radio = new NavigationRadioButton { Command = new RelayCommand(_ => calls++) };
            var selection = (ISelectionItemProvider)UIElementAutomationPeer.CreatePeerForElement(radio)!
                .GetPattern(PatternInterface.SelectionItem)!;
            selection.Select();
            selection.Select(); // selecting the active tab is idempotent
            Assert.True(selection.IsSelected);
            Assert.Equal(1, calls);
            radio.IsEnabled = false;
            Assert.Throws<ElementNotEnabledException>(() => selection.Select());

            var slider = new PlaybackSeekSlider { DataContext = vm, Minimum = 0, Maximum = 90 };
            slider.SetBinding(RangeBase.ValueProperty, new Binding(nameof(MainViewModel.PositionSeconds)) { Source = vm, Mode = BindingMode.OneWay });
            var range = (IRangeValueProvider)UIElementAutomationPeer.CreatePeerForElement(slider)!
                .GetPattern(PatternInterface.RangeValue)!;
            range.SetValue(28);
            Assert.Equal(28, h.Audio.Snapshot.Position.TotalSeconds);
            Assert.Equal(28, vm.PositionSeconds);
            var binding = Assert.IsType<BindingExpression>(slider.GetBindingExpression(RangeBase.ValueProperty));
            h.Audio.RaiseStateChanged(snapshot with { Position = TimeSpan.FromSeconds(29) });
            binding.UpdateTarget();
            Assert.Equal(29, range.Value);
            Assert.Throws<ArgumentOutOfRangeException>(() => range.SetValue(91));
            slider.IsEnabled = false;
            Assert.Throws<ElementNotEnabledException>(() => range.SetValue(20));
        });
    }

    private static Task OnShellAuditStaAsync(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { action(); done.SetResult(); }
            catch (Exception error) { done.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AbandonedSeekRestoresCurrentAudioPositionAndCannotTargetNextSong()
    {
        await using var h = new MainViewModelHarness();
        var vm = h.ViewModel;
        var a = CreateTrack(1, @"C:\fixture\a.flac", "Amber", "Demo", "Ochre", 90);
        var b = CreateTrack(2, @"C:\fixture\b.flac", "Blue", "Demo", "Cobalt", 85);
        var initial = new PlaybackSnapshot(a, PlaybackState.Playing, TimeSpan.FromSeconds(11), a.Duration, .6);
        h.Audio.RaiseStateChanged(initial);
        Assert.True(vm.IsCurrentSeekTarget(a.Path));
        vm.BeginSeek();
        vm.PreviewSeek(78);
        h.Audio.RaiseStateChanged(initial with { Position = TimeSpan.FromSeconds(12) });
        Assert.Equal(78, vm.PositionSeconds);
        vm.CancelSeekPreview();
        Assert.Equal(12, vm.PositionSeconds);
        Assert.Equal("0:12", vm.PositionText);
        Assert.Equal(TimeSpan.FromSeconds(12), h.Audio.Snapshot.Position);
        h.Audio.RaiseStateChanged(initial with { Position = TimeSpan.FromSeconds(13) });
        Assert.Equal(13, vm.PositionSeconds);
        await h.Audio.LoadAsync(b); // engine advanced; its presentation notification has not arrived yet
        Assert.Equal(a.Path, vm.CurrentTrack!.Path);
        Assert.False(vm.IsCurrentSeekTarget(a.Path));
        Assert.False(vm.IsCurrentSeekTarget(b.Path));
        h.Audio.RaiseStateChanged(h.Audio.Snapshot);
        Assert.True(vm.IsCurrentSeekTarget(b.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicatingTabPreservesIndependentScrollAnchor(bool duplicateBackground)
    {
        await using var h = new MainViewModelHarness();
        var vm = h.ViewModel;
        var source = vm.ActiveBrowserTab;
        const string key = "primary:Albums";
        source.Scroll.Capture(key, 240, 350, 9, 4);
        // Capture the actual viewport at navigation start, not just the last ScrollChanged.
        vm.NavigationStarting += (_, _) =>
        {
            if (ReferenceEquals(vm.ActiveBrowserTab, source))
                source.Scroll.Capture(key, 508, 350, 16, 12);
        };
        if (duplicateBackground) vm.OpenBrowserTab("Songs");
        vm.OpenBrowserTab(source);
        var copy = vm.ActiveBrowserTab;
        Assert.NotSame(copy, source);
        Assert.Equal(508, copy.Scroll.Get(key).VerticalOffset);
        Assert.Equal(source.Scroll.Get(key), copy.Scroll.Get(key));
        Assert.Same(copy, vm.BrowserTabs[vm.BrowserTabs.IndexOf(source) + 1]);
        copy.Scroll.Capture(key, 30);
        Assert.Equal(508, source.Scroll.Get(key).VerticalOffset);
    }

    [Fact]
    public async Task EmptyPlaylistViewDoesNotKeepThePreviousAlbumsCardOrTitle()
    {
        await using var h = new MainViewModelHarness();
        var vm = h.ViewModel;
        h.Repository.AllTracks = [CreateTrack(1, @"C:\fixture\amber.flac", "Amber", "Demo", "Ochre", 90)];
        await vm.InitializeAsync();
        var album = Assert.Single(vm.GalleryGroups);
        vm.SelectGroupCommand.Execute(album);
        Assert.Equal("Ochre", vm.ActiveBrowserTab.Title);

        vm.NavigateCommand.Execute("Playlists");
        Assert.Empty(vm.SidebarCards);
        Assert.Null(vm.SelectedCard);
        Assert.False(album.IsSelected);
        Assert.Equal("Playlists", vm.ActiveBrowserTab.Title);
        Assert.True(vm.NavigateBack());
        Assert.Equal("Ochre", vm.ActiveBrowserTab.Title);
        Assert.True(vm.NavigateForward());
        Assert.Null(vm.SelectedCard);
    }

    [Fact]
    public async Task SupersededSearchCannotReinsertHistoryAfterTheUserClearsIt()
    {
        await using var h = new MainViewModelHarness();
        var vm = h.ViewModel;
        var amber = CreateTrack(1, @"C:\fixture\a.flac", "Amber", "Demo", "Ochre", 90);
        var blue = CreateTrack(2, @"C:\fixture\b.flac", "Blue", "Demo", "Cobalt", 85);
        h.Repository.AllTracks = [amber, blue];
        await vm.InitializeAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Repository.OnSearch = async (query, _) =>
        {
            if (query == "Amber") { entered.TrySetResult(); await release.Task; return [amber]; }
            return [blue];
        };
        try
        {
            vm.SearchText = "Amber";
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
            vm.OpenBrowserTab("Songs");
            vm.SearchText = "Blue";
            await h.WaitUntilAsync(() => vm.AllTracks.Count == 1 && vm.AllTracks[0].Title == "Blue" && vm.SearchHistory.Contains("Blue"));
            vm.ClearSearchHistoryCommand.Execute(null);
            await h.WaitUntilAsync(() => vm.SearchHistory.Count == 0);
        }
        finally { release.TrySetResult(); }
        // Join the actual obsolete operation before asserting the absence of side effects.
        var tasks = (BackgroundTaskCoordinator)typeof(MainViewModel)
            .GetField("_tasks", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vm)!;
        await tasks.WaitForPendingAsync(TimeSpan.FromSeconds(4));
        await tasks.WaitForSettingsWritesAsync(TimeSpan.FromSeconds(4));
        Assert.Empty(vm.SearchHistory);
        Assert.Equal("Blue", Assert.Single(vm.BrowseTracks).Title);
    }
}
