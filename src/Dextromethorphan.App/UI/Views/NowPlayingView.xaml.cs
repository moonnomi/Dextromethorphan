using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Dextromethorphan.App.Lyrics;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Models;
using Microsoft.Win32;

namespace Dextromethorphan.App.UI.Views;

public partial class NowPlayingView : UserControl
{
    private MainViewModel? _viewModel;
    private bool _isCompactStripActive;

    public NowPlayingView()
    {
        StandaloneResourceFallback.Ensure(Resources);
        InitializeComponent();
    }

    internal ListBox LyricsListControl => LyricsList;
    internal bool IsCompactStripActive => _isCompactStripActive;
    internal double CurrentArtworkSize => HeroArtworkBorder.Width;

    private void NowPlayingView_Loaded(object sender, RoutedEventArgs e) =>
        UpdateResponsiveLayout();

    private void NowPlayingView_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateResponsiveLayout();

    private void NowPlayingView_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= ViewModel_PropertyChanged;

        _viewModel = e.NewValue as MainViewModel;
        if (_viewModel is not null)
            _viewModel.PropertyChanged += ViewModel_PropertyChanged;

        UpdateResponsiveLayout();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsArtworkDashboardAvailable)
            or nameof(MainViewModel.IsNowPlayingInspectorVisible)
            or nameof(MainViewModel.DashboardModules))
        {
            UpdateResponsiveLayout();
        }
    }

    internal void ApplySizeForLayoutTest(double width, double height)
    {
        Width = width;
        Height = height;
        UpdateResponsiveLayout(width, height);
    }

    private void UpdateResponsiveLayout()
    {
        var width = ActualWidth > 0 ? ActualWidth : Width;
        var height = ActualHeight > 0 ? ActualHeight : Height;
        if (double.IsNaN(width) || width <= 0) width = 900;
        if (double.IsNaN(height) || height <= 0) height = 640;
        UpdateResponsiveLayout(width, height);
    }

    private void UpdateResponsiveLayout(double width, double height)
    {
        var showArtwork = _viewModel?.IsArtworkDashboardAvailable ?? true;
        var showInspector = _viewModel?.IsNowPlayingInspectorVisible ?? true;
        var metrics = NowPlayingLayoutMetrics.Compute(width, height, showArtwork, showInspector);

        _isCompactStripActive = metrics.IsCompactStripActive;
        LayoutRoot.Margin = new Thickness(metrics.OuterMarginHorizontal, metrics.OuterMarginVertical, metrics.OuterMarginHorizontal, metrics.OuterMarginVertical);

        ArtworkColumn.Width = metrics.ShowHeroArtwork
            ? new GridLength(metrics.ShowInspector ? 0.95 : 1, GridUnitType.Star)
            : new GridLength(0);
        InspectorColumn.Width = metrics.ShowInspector
            ? new GridLength(metrics.ShowHeroArtwork ? 1.2 : 1, GridUnitType.Star)
            : new GridLength(0);
        CompactStripRow.Height = metrics.ShowCompactStrip ? GridLength.Auto : new GridLength(0);

        HeroArtworkPane.Visibility = metrics.ShowHeroArtwork ? Visibility.Visible : Visibility.Collapsed;
        HeroArtworkPane.Margin = new Thickness(0, 0, metrics.PaneGap, 0);
        if (metrics.ArtworkSize > 0)
        {
            HeroArtworkBorder.Width = metrics.ArtworkSize;
            HeroArtworkBorder.Height = metrics.ArtworkSize;
        }

        CompactArtworkStrip.Visibility = metrics.ShowCompactStrip ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenContextMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.ContextMenu is not { } menu) return;
        menu.PlacementTarget = element;
        menu.DataContext = element.DataContext;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private async void LyricsSource_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var vm = _viewModel;
        if (vm?.CurrentTrack is not { } track
            || sender is not ComboBox { SelectedItem: LyricsDocument document }
            || ReferenceEquals(document, vm.CurrentLyricsDocument) || !vm.IsDisplayingLyricsFor(track))
            return;

        if (document.Kind == LyricsSourceKind.OnlineCache
            && !ConfirmationDialog.Show(
                Window.GetWindow(this),
                "Use online lyrics?",
                $"Use this result from {document.Attribution ?? "LRCLIB"}? It will be remembered for this track, but your audio file and tags will not be changed.",
                "Use lyrics"))
        {
            RestoreCurrentLyricSource((ComboBox)sender);
            return;
        }

        try
        {
            if (!await TryApplyConfirmedLyricsAsync(vm, track, document))
                RestoreCurrentLyricSource((ComboBox)sender);
        }
        catch (Exception exception) { ErrorDialog.Show(Window.GetWindow(this), exception, "", true, "Lyrics could not be selected"); }
    }

    // A native modal runs a nested dispatcher; verify the original action target rather than
    // treating the current track/source as the one the user approved before playback advanced.
    internal async Task<bool> TryApplyConfirmedLyricsAsync(MainViewModel vm, Track track, LyricsDocument document)
    {
        if (_viewModel != vm || !vm.IsDisplayingLyricsFor(track) || !vm.LyricsSources.Contains(document)
            || (document.Kind == LyricsSourceKind.OnlineCache && !vm.OnlineLyricsEnabled)) return false;
        await vm.SelectLyricsSourceAsync(document);
        return true;
    }

    // A direct SelectedItem assignment would remove the one-way binding for every subsequent track.
    internal void RestoreCurrentLyricSource(ComboBox picker) =>
        picker.SetCurrentValue(ComboBox.SelectedItemProperty, _viewModel?.CurrentLyricsDocument);

    private async void ChooseLyrics_Click(object sender, RoutedEventArgs e)
    {
        var vm = _viewModel;
        if (vm?.CurrentTrack is not { } track) return;
        var dialog = new OpenFileDialog
        {
            Title = "Choose lyrics",
            Filter = "Lyrics files|*.lrc;*.txt|LRC files|*.lrc|Text files|*.txt",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        if (_viewModel != vm || !vm.IsCurrentLyricsTrack(track)) return;
        try { await vm.ChooseLyricsFileAsync(dialog.FileName); }
        catch (Exception exception) { ErrorDialog.Show(Window.GetWindow(this), exception, "", true, "Lyrics could not be opened"); }
    }

    private void TimeWords_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not { } vm) return;
        if (vm.WordTimingProblem is null && !vm.IsWordTimingReady)
        {
            var setup = WordTimingSetupDialog.Show(Window.GetWindow(this), vm);
            if (setup == WordTimingSetup.Download) _ = vm.DownloadWordTimingAsync(thenTime: true);
            if (setup != WordTimingSetup.Ready) return;
        }
        vm.TimeWordsCommand.Execute(null);
    }

    private async void ExportWordTiming_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not { CurrentTrack: { } track } vm || vm.WordTimedLyrics is not { } lyrics) return;
        var media = track.EffectiveMediaPath;
        var dialog = new SaveFileDialog
        {
            Title = "Export word timing",
            Filter = "LRC files|*.lrc",
            FileName = System.IO.Path.GetFileNameWithoutExtension(media) + ".words.lrc",
            InitialDirectory = System.IO.Path.GetDirectoryName(media) ?? ""
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try { await System.IO.File.WriteAllTextAsync(dialog.FileName, lyrics); }
        catch (Exception exception) { ErrorDialog.Show(Window.GetWindow(this), exception, "", true, "Word timing could not be exported"); }
    }

    private async void RemoveLyrics_Click(object sender, RoutedEventArgs e)
    {
        var vm = _viewModel;
        if (vm?.CurrentTrack is not { } track || !vm.IsDisplayingLyricsFor(track)
            || vm.CurrentLyricsDocument is not { CanEdit: true } document
            || !ConfirmationDialog.Show(
                Window.GetWindow(this),
                "Remove local lyrics?",
                "The selected LRC/TXT sidecar will be deleted. The audio file and embedded tags are not changed.",
                "Remove"))
            return;

        try { await TryRemoveConfirmedLyricsAsync(vm, track, document); }
        catch (Exception exception) { ErrorDialog.Show(Window.GetWindow(this), exception, "", true, "Lyrics could not be removed"); }
    }

    internal async Task<bool> TryRemoveConfirmedLyricsAsync(MainViewModel vm, Track track, LyricsDocument document)
    {
        if (_viewModel != vm || !vm.IsDisplayingLyricsFor(track) || !Equals(vm.CurrentLyricsDocument, document)) return false;
        await vm.RemoveCurrentLyricsAsync();
        return true;
    }
}
