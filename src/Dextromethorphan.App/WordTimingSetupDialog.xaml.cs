using System.Diagnostics;
using System.Windows;
using System.Windows.Navigation;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Models;
using Microsoft.Win32;

namespace Dextromethorphan.App;

internal enum WordTimingSetup { Cancelled, Ready, Download }

/// <summary>Says what word timing needs and where it comes from. Nothing is fetched before the button is pressed.</summary>
public partial class WordTimingSetupDialog : Window
{
    private readonly MainViewModel _viewModel;
    private WordTimingSetup _result;

    internal WordTimingSetupDialog(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        var downloads = viewModel.WordTimingDownloads;
        var megabytes = $"{downloads.Sum(item => item.Bytes) / 1e6:0} MB";
        IntroText.Text = $"It needs {downloads.Count} files that don't come with the app. They are downloaded from the people who make them, and take about 122 MB once they are set up.";
        Files.ItemsSource = downloads.Select(item => new { item.Name, item.Purpose, item.Maker, item.License, Page = new Uri(item.Page), Size = $"{item.Bytes / 1e6:0} MB" }).ToArray();
        DownloadButton.Content = $"_Download · {megabytes}";
        System.Windows.Automation.AutomationProperties.SetName(DownloadButton, $"Download {megabytes}");
    }

    internal static WordTimingSetup Show(Window? owner, MainViewModel viewModel)
    {
        var dialog = new WordTimingSetupDialog(viewModel) { Owner = owner };
        dialog.ShowDialog();
        return dialog._result;
    }

    /// <summary>Asks for a folder. Returns what is wrong with it, or null when it was taken or nothing was chosen.</summary>
    internal static async Task<(bool Chosen, string? Problem)> ChooseAsync(Window owner, MainViewModel viewModel)
    {
        var dialog = new OpenFolderDialog { Title = "Choose the folder with the word timing files" };
        if (dialog.ShowDialog(owner) != true) return (false, null);
        var files = viewModel.InspectWordTiming(dialog.FolderName);
        if (files is not { State: WordTimingFilesState.Ready })
            return (false, files?.State == WordTimingFilesState.Unsupported
                ? "Word timing needs a 64-bit Intel or AMD computer."
                : "That folder is missing: " + string.Join(", ", files?.Problems ?? []));
        await viewModel.ChooseWordTimingFolderAsync(dialog.FolderName);
        return (true, null);
    }

    private void Download_Click(object sender, RoutedEventArgs e)
    {
        _result = WordTimingSetup.Download;
        DialogResult = true;
    }

    private async void Choose_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var (chosen, problem) = await ChooseAsync(this, _viewModel);
            ProblemText.Text = problem ?? "";
            ProblemText.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
            if (!chosen) return;
            _result = WordTimingSetup.Ready;
            DialogResult = true;
        }
        catch (Exception exception) { ErrorDialog.Show(this, exception, "", true, "The folder could not be used"); }
    }

    private void Page_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception exception) { ErrorDialog.Show(this, exception, "", true, "The page could not be opened"); }
        e.Handled = true;
    }
}
