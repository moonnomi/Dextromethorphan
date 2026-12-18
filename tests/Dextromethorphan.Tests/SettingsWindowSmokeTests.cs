using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Dextromethorphan.App;
using Dextromethorphan.App.UI;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class SettingsWindowSmokeTests
{
    [Fact]
    public async Task EverySettingsSectionMaterializesOnStaThread()
    {
        var completion =
            new TaskCompletionSource<Exception?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            Application? application = null;
            SettingsWindow? window = null;
            dispatcher.InvokeAsync(() =>
            {
                try
                {
                    application = new Application
                    {
                        ShutdownMode = ShutdownMode.OnExplicitShutdown
                    };
                    application.Resources.MergedDictionaries.Add(
                        new ResourceDictionary
                        {
                            Source = new Uri(
                                "pack://application:,,,/Dextromethorphan;component/UI/Styles/Theme.xaml",
                                UriKind.Absolute)
                        });
                window = new SettingsWindow
                {
                    DataContext = new SettingsBindingProbe()
                };
                Assert.Equal(
                    "Dextromethorphan settings",
                    window.Title);
                var frame = Assert.IsType<
                    System.Windows.Controls.Border>(window.Content);
                var layout = Assert.IsType<
                    System.Windows.Controls.Grid>(frame.Child);
                var tabs = Assert.Single(layout.Children.OfType<
                    System.Windows.Controls.TabControl>());
                var expectedHeaders = new[]
                {
                    "Audio", "Playback", "Library", "Metadata", "Lyrics",
                    "Appearance", "Views", "Diagnostics", "Data", "Shortcuts",
                    "About"
                };
                Assert.Equal(expectedHeaders.Length, tabs.Items.Count);
                Assert.Equal(
                    expectedHeaders,
                    tabs.Items.OfType<System.Windows.Controls.TabItem>()
                        .Select(item => item.Header?.ToString()?.Replace("_", "")));
                window.Show();
                tabs.ApplyTemplate();
                var selectedContentHost = Assert.IsType<
                    System.Windows.Controls.ContentPresenter>(
                    tabs.Template.FindName(
                        "PART_SelectedContentHost",
                        tabs));
                // Large text and a short viewport must still expose all categories.
                tabs.Height = 320;
                window.UpdateLayout();
                var categoryScroll = Assert.IsType<System.Windows.Controls.ScrollViewer>(
                    tabs.Template.FindName("PART_CategoryScrollViewer", tabs));
                Assert.True(categoryScroll.ScrollableHeight > 0);
                categoryScroll.ScrollToEnd();
                window.UpdateLayout();
                Assert.True(categoryScroll.VerticalOffset > 0);
                tabs.ClearValue(System.Windows.FrameworkElement.HeightProperty);
                foreach (var tab in tabs.Items.OfType<System.Windows.Controls.TabItem>())
                {
                    Assert.NotNull(tab.Content);
                    tabs.SelectedItem = tab;
                    window.UpdateLayout();
                    window.Dispatcher.Invoke(
                        () => { },
                        System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    Assert.True(tab.IsSelected);
                    Assert.Same(tab.Content, selectedContentHost.Content);
                    Assert.True(selectedContentHost.IsVisible);
                    Assert.True(
                        System.Windows.Media.VisualTreeHelper.GetChildrenCount(
                            selectedContentHost) > 0);
                }

                // Exercise the actual selector's two-way binding, not just the view model setter.
                var probe = Assert.IsType<SettingsBindingProbe>(window.DataContext);
                Assert.True(window.SelectSettingsTab("Appearance"));
                window.UpdateLayout();
                var layouts = Assert.IsType<ComboBox>(window.FindName("PlayerLayoutSelector"));
                Assert.Equal("Astra", layouts.SelectedItem);
                layouts.SelectedIndex = 1;
                Assert.Equal("Classic", probe.SettingsWorkspace.PlayerLayout);
                layouts.SelectedIndex = 0;
                Assert.Equal("Astra", probe.SettingsWorkspace.PlayerLayout);

                // Reopening SettingsWindow after applying Light theme must inherit Light resources,
                // and selecting a search result must switch tabs despite access-key mnemonics.
                window.Close();
                window = null;
                var lightConfig = new ThemeConfiguration("Light", "#3B5BDB", "Segoe UI", 14);
                var lightPalette = ThemeManager.ApplyToApplication(application, lightConfig);
                window = new SettingsWindow
                {
                    DataContext = new SettingsBindingProbe()
                };
                Assert.Equal(
                    lightPalette.Background,
                    Assert.IsType<SolidColorBrush>(window.Resources["BackgroundBrush"]).Color);

                var searchBox = Assert.IsType<TextBox>(window.FindName("SettingsSearchBox"));
                var searchResults = Assert.IsType<ListBox>(window.FindName("SettingsSearchResults"));
                var settingsTabs = Assert.IsType<TabControl>(window.FindName("SettingsTabs"));
                searchBox.Text = "theme";
                Assert.NotEmpty(searchResults.Items);
                Assert.True(window.SelectSettingsTab("Appearance"));
                var selectedTab = Assert.IsType<TabItem>(settingsTabs.SelectedItem);
                Assert.Equal("Appearance", SettingsWindow.StripAccessKey(selectedTab.Header?.ToString()));

                // Suggestions are a separate native popup: arrow/Enter from the
                // textbox must work without mouse input. This never enables sharing.
                window.Show();
                window.UpdateLayout();
                var popup = Assert.IsType<System.Windows.Controls.Primitives.Popup>(window.FindName("SettingsSearchPopup"));
                void KeyAt(UIElement target, System.Windows.Input.Key key)
                {
                    var input = new System.Windows.Input.KeyEventArgs(
                        System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(target)!,
                        Environment.TickCount, key) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
                    target.RaiseEvent(input);
                    Assert.True(input.Handled);
                }
                searchBox.Focus();
                searchBox.Text = "Discord";
                Assert.Single(searchResults.Items.Cast<object>());
                Assert.True(popup.IsOpen);
                KeyAt(searchBox, System.Windows.Input.Key.Down);
                Assert.Equal(0, searchResults.SelectedIndex);
                KeyAt(searchResults, System.Windows.Input.Key.Enter);
                Assert.False(popup.IsOpen);
                Assert.Equal("Playback", SettingsWindow.StripAccessKey(((TabItem)settingsTabs.SelectedItem).Header?.ToString()));
                searchBox.Focus();
                searchBox.Text = "theme";
                KeyAt(searchBox, System.Windows.Input.Key.Escape);
                Assert.False(popup.IsOpen);
                KeyAt(searchBox, System.Windows.Input.Key.Down);
                Assert.True(popup.IsOpen);
                Assert.Equal(0, searchResults.SelectedIndex);
                KeyAt(searchResults, System.Windows.Input.Key.Escape);
                Assert.False(popup.IsOpen);
                searchBox.Text = "t";
                Assert.Empty(searchResults.Items);
                searchBox.Text = "glass";
                KeyAt(searchBox, System.Windows.Input.Key.Enter);
                Assert.Equal("Appearance", SettingsWindow.StripAccessKey(((TabItem)settingsTabs.SelectedItem).Header?.ToString()));

                var errorDialog = new ErrorDialog(
                    new InvalidOperationException("smoke"),
                    string.Empty,
                    canContinue: true,
                    context: "Smoke check");
                Assert.False(string.IsNullOrWhiteSpace(errorDialog.LogsDirectory));
                Assert.True(Path.IsPathFullyQualified(errorDialog.LogsDirectory));
                errorDialog.Close();
                    completion.TrySetResult(null);
                }
                catch (Exception exception)
                {
                    completion.TrySetResult(exception);
                }
                finally
                {
                    window?.Close();
                    // Avoid Application.Shutdown(): it flips WPF's process-wide static
                    // IsShuttingDown flag, which blocks subsequent Window.Show() tests in
                    // the same AppDomain.
                    dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background);
                }
            });
            System.Windows.Threading.Dispatcher.Run();
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        var error = await completion.Task.WaitAsync(
            TimeSpan.FromSeconds(15),
            TestContext.Current.CancellationToken);
        thread.Join(TimeSpan.FromSeconds(5));
        Assert.Null(error);
    }

    private sealed class SettingsBindingProbe
    {
        public double ReplayGainAnalysisProgress => 42;
        public AppearanceProbe SettingsWorkspace { get; } = new();
    }

    private sealed class AppearanceProbe
    {
        public string[] PlayerLayoutOptions { get; } = ["Astra", "Classic"];
        public string PlayerLayout { get; set; } = "Astra";
    }
}
