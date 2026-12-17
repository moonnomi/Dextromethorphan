using System.Windows;
using System.Windows.Controls;
using Dextromethorphan.App;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Core.Playback;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class WpfDialogAndShellRegressionTests
{
    [Fact]
    public void MetadataEditPatchAllowsBlankNumericFieldsForSingleTrack()
    {
        var patch = MetadataEditDialog.BuildPatch(
            trackCount: 1,
            applyEmptyFields: false,
            title: "Updated Title",
            artists: "Artist",
            albumArtist: string.Empty,
            album: "Album",
            genres: string.Empty,
            comment: string.Empty,
            year: string.Empty,
            trackNumber: string.Empty,
            discNumber: string.Empty);

        Assert.Equal("Updated Title", patch.Title);
        Assert.True(patch.Fields.HasFlag(MetadataEditFields.Title));
        Assert.True(patch.Fields.HasFlag(MetadataEditFields.Year));
        Assert.Null(patch.Year);
        Assert.True(patch.Fields.HasFlag(MetadataEditFields.TrackNumber));
        Assert.Null(patch.TrackNumber);
        Assert.True(patch.Fields.HasFlag(MetadataEditFields.DiscNumber));
        Assert.Null(patch.DiscNumber);
    }

    [Fact]
    public void MetadataEditPatchHonorsApplyEmptyFieldsFlagForMultiTrackEdits()
    {
        var skipped = MetadataEditDialog.BuildPatch(
            trackCount: 3,
            applyEmptyFields: false,
            title: string.Empty,
            artists: string.Empty,
            albumArtist: string.Empty,
            album: "Shared Album",
            genres: string.Empty,
            comment: string.Empty,
            year: string.Empty,
            trackNumber: string.Empty,
            discNumber: string.Empty);

        Assert.False(skipped.Fields.HasFlag(MetadataEditFields.Title));
        Assert.True(skipped.Fields.HasFlag(MetadataEditFields.Album));
        Assert.False(skipped.Fields.HasFlag(MetadataEditFields.Comment));
        Assert.False(skipped.Fields.HasFlag(MetadataEditFields.Year));

        var cleared = MetadataEditDialog.BuildPatch(
            trackCount: 3,
            applyEmptyFields: true,
            title: string.Empty,
            artists: string.Empty,
            albumArtist: string.Empty,
            album: "Shared Album",
            genres: string.Empty,
            comment: string.Empty,
            year: string.Empty,
            trackNumber: string.Empty,
            discNumber: string.Empty);

        Assert.False(cleared.Fields.HasFlag(MetadataEditFields.Title));
        Assert.True(cleared.Fields.HasFlag(MetadataEditFields.Album));
        Assert.True(cleared.Fields.HasFlag(MetadataEditFields.Comment));
        Assert.Equal(string.Empty, cleared.Comment);
        Assert.True(cleared.Fields.HasFlag(MetadataEditFields.Year));
        Assert.Null(cleared.Year);
    }

    [Fact]
    public void ErrorDialogDefaultsEmptyLogsPathToAppLogsDirectory()
    {
        var resolved = ErrorDialog.ResolveLogsDirectory(string.Empty);
        Assert.False(string.IsNullOrWhiteSpace(resolved));
        Assert.True(Path.IsPathFullyQualified(resolved));

        var explicitPath = Path.Combine(Path.GetTempPath(), "custom-logs");
        Assert.Equal(explicitPath, ErrorDialog.ResolveLogsDirectory(explicitPath));
    }

    [Fact]
    public async Task RecycledQueueContextMenuTargetsLatestQueueEntry()
    {
        var error = await RunOnStaAsync(() =>
        {
            var first = new QueueEntryViewModel(
                new QueueEntry(Guid.NewGuid(), new Track { Path = @"C:\Music\first.flac", Title = "First" }, DateTimeOffset.UtcNow),
                null);
            var second = new QueueEntryViewModel(
                new QueueEntry(Guid.NewGuid(), new Track { Path = @"C:\Music\second.flac", Title = "Second" }, DateTimeOffset.UtcNow),
                null);

            var menu = new ContextMenu();
            menu.Items.Add(new MenuItem { Header = "Play now" });
            QueueEntryViewModel? located = null;

            menu.DataContext = first;
            MainWindow.RefreshLocateQueueMenuItem(menu, first, entry =>
            {
                located = entry;
                return Task.CompletedTask;
            });

            // Simulate recycled ListBoxItem container bound to a second queue entry.
            menu.DataContext = second;
            MainWindow.RefreshLocateQueueMenuItem(menu, second, entry =>
            {
                located = entry;
                return Task.CompletedTask;
            });

            var locateItems = menu.Items.OfType<MenuItem>()
                .Where(item => Equals(item.Tag, "locate-playback"))
                .ToArray();
            var locate = Assert.Single(locateItems);
            locate.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            Assert.Same(second, located);
        });

        Assert.Null(error);
    }

    [Theory]
    [InlineData(true, false, Visibility.Collapsed)]
    [InlineData(false, false, Visibility.Collapsed)]
    [InlineData(false, true, Visibility.Collapsed)]
    [InlineData(true, true, Visibility.Visible)]
    public void MissingFilesTitleBarButtonRequiresBothWideShellAndMissingTracks(
        bool showSecondaryUtilities,
        bool hasMissingTracks,
        Visibility expected)
    {
        Assert.Equal(
            expected,
            MainWindow.ResolveMissingFilesButtonVisibility(showSecondaryUtilities, hasMissingTracks));
    }

    [Fact]
    public void ReleaseScriptChecksInstallerExitCodeAndInstallerMatchesRuntimeArchitecture()
    {
        var root = RepositoryRoot();
        var script = File.ReadAllText(Path.Combine(root, "scripts", "build-release.ps1"));
        var isccIndex = script.IndexOf("ISCC.exe", StringComparison.OrdinalIgnoreCase);
        Assert.True(isccIndex >= 0);
        Assert.Contains("if ($LASTEXITCODE -ne 0)", script[isccIndex..]);

        var iss = File.ReadAllText(Path.Combine(root, "installer", "Dextromethorphan.iss"));
        Assert.Contains("#if Runtime == \"win-arm64\"", iss);
        Assert.Contains("ArchitecturesAllowed=arm64", iss);
        Assert.Contains("ArchitecturesAllowed=x64compatible", iss);
        Assert.DoesNotContain("ArchitecturesAllowed=x64compatible arm64", iss);
    }

    private static async Task<Exception?> RunOnStaAsync(Action action)
    {
        var completion = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                completion.SetResult(null);
            }
            catch (Exception exception)
            {
                completion.SetResult(exception);
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return await completion.Task.WaitAsync(
            TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken);
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Dextromethorphan.slnx")))
                return directory.FullName;
        }

        throw new DirectoryNotFoundException(
            "Could not locate the Dextromethorphan repository root.");
    }
}
