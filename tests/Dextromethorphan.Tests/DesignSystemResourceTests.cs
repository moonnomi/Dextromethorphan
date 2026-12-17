using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using Dextromethorphan.App.UI;
using Dextromethorphan.App.ViewModels;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class DesignSystemResourceTests
{
    [Fact]
    public async Task SharedThemeMaterializesSemanticTokensAndReusableStyles()
    {
        var error = await RunOnStaAsync(() =>
        {
            var theme = LoadTheme();
            var tokenKeys = new[]
            {
                "Space4", "Space8", "Space12", "Space16", "Space24",
                "ControlPadding", "PopupPadding", "DialogPadding",
                "RadiusSmall", "RadiusControl", "RadiusPopup", "RadiusSurface",
                "TypeCaptionSize", "TypeBodySize", "TypeTitleSize",
                "StateHoverOpacity", "StateDisabledOpacity", "FocusRingThickness",
                "MotionFast", "MotionStandard", "MotionEmphasized",
                "ElevationSubtle", "ElevationPopup", "ElevationFloating"
            };
            foreach (var key in tokenKeys)
                Assert.NotNull(theme[key]);

            var reusableStyles = new[]
            {
                "AppWindowStyle", "DialogWindowStyle", "DialogSurfaceStyle",
                "ThemedPopupStyle", "PopupSurfaceStyle", "ThemedToolTipStyle",
                "ThemedContextMenuStyle", "ThemedMenuItemStyle",
                "ThemedButtonStyle", "ThemedComboBoxStyle",
                "ThemedComboBoxItemStyle", "ThemedCheckBoxStyle",
                "ThemedRadioButtonStyle", "ThemedProgressBarStyle",
                "ThemedTextBoxStyle", "ThemedPasswordBoxStyle",
                "ThemedSliderStyle", "ThemedScrollBarStyle",
                "MetadataLabelText", "MetadataValueText"
            };
            foreach (var key in reusableStyles)
            {
                try
                {
                    Assert.IsType<Style>(theme[key]);
                }
                catch (Exception exception)
                {
                    throw new InvalidOperationException(
                        $"The reusable style '{key}' could not materialize.",
                        exception);
                }
            }
        });

        Assert.Null(error);
    }

    [Fact]
    public async Task StandardControlsUseTheReusableThemeStylesByDefault()
    {
        var error = await RunOnStaAsync(() =>
        {
            var theme = LoadTheme();
            var implicitStyles = new (Type TargetType, string NamedStyle)[]
            {
                (typeof(Window), "AppWindowStyle"),
                (typeof(Popup), "ThemedPopupStyle"),
                (typeof(ToolTip), "ThemedToolTipStyle"),
                (typeof(ContextMenu), "ThemedContextMenuStyle"),
                (typeof(MenuItem), "ThemedMenuItemStyle"),
                (typeof(Button), "ThemedButtonStyle"),
                (typeof(ComboBox), "ThemedComboBoxStyle"),
                (typeof(ComboBoxItem), "ThemedComboBoxItemStyle"),
                (typeof(CheckBox), "ThemedCheckBoxStyle"),
                (typeof(RadioButton), "ThemedRadioButtonStyle"),
                (typeof(ProgressBar), "ThemedProgressBarStyle"),
                (typeof(TextBox), "ThemedTextBoxStyle"),
                (typeof(PasswordBox), "ThemedPasswordBoxStyle"),
                (typeof(Slider), "ThemedSliderStyle"),
                (typeof(ScrollBar), "ThemedScrollBarStyle")
            };

            foreach (var (targetType, namedStyle) in implicitStyles)
            {
                var implicitStyle = Assert.IsType<Style>(theme[targetType]);
                var reusableStyle = Assert.IsType<Style>(theme[namedStyle]);
                Assert.Equal(targetType, reusableStyle.TargetType);
                Assert.Same(reusableStyle, implicitStyle.BasedOn);
            }
        });

        Assert.Null(error);
    }

    [Fact]
    public async Task SemanticStatusPairsRemainReadableAcrossApplicationThemes()
    {
        var error = await RunOnStaAsync(() =>
        {
            var theme = LoadTheme();
            var pairs = new[]
            {
                (Foreground: "WarningBrush", Background: "WarningSoftBrush"),
                (Foreground: "ErrorBrush", Background: "ErrorSoftBrush"),
                (Foreground: "SuccessBrush", Background: "SuccessSoftBrush")
            };

            foreach (var pair in pairs)
            {
                var foreground = Assert.IsType<SolidColorBrush>(theme[pair.Foreground]);
                var background = Assert.IsType<SolidColorBrush>(theme[pair.Background]);
                Assert.True(
                    ThemeManager.ContrastRatio(foreground.Color, background.Color) >= 4.5,
                    $"{pair.Foreground} must remain readable on {pair.Background}.");
            }
        });

        Assert.Null(error);
    }

    [Fact]
    public async Task ToastMessageAndDismissGlyphUseTheActualStatusSurfaceContrast()
    {
        var error = await RunOnStaAsync(() =>
        {
            var document = AccessibilityXamlContractTests.Load("src/Dextromethorphan.App/MainWindow.xaml");
            XNamespace wpf = document.Root!.Name.Namespace;
            XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
            var source = new XElement(Assert.Single(document.Descendants(wpf + "Border"),
                element => (string?)element.Attribute(xaml + "Name") == "NoticeToast"));
            XNamespace ui = "clr-namespace:Dextromethorphan.App.UI;assembly=Dextromethorphan";
            var announcement = Assert.Single(source.Descendants().Attributes(),
                attribute => attribute.Name.LocalName == "LiveRegionBehavior.Announcement");
            announcement.Parent!.SetAttributeValue(ui + announcement.Name.LocalName, announcement.Value);
            announcement.Remove();
            var host = Assert.IsType<Grid>(XamlReader.Parse(new XElement(wpf + "Grid",
                new XAttribute(XNamespace.Xmlns + "x", xaml.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "ui", ui.NamespaceName),
                new XElement(wpf + "Grid.Resources",
                    new XElement(wpf + "ResourceDictionary",
                        new XAttribute("Source", "pack://application:,,,/Dextromethorphan;component/UI/Styles/Theme.xaml"))),
                source).ToString()));
            var toast = Assert.IsType<Border>(Assert.Single(host.Children.OfType<UIElement>()));
            var body = Assert.IsType<Grid>(toast.Child);
            var button = Assert.Single(body.Children.OfType<Button>());
            var dismissed = false;
            var command = new RelayCommand(_ => dismissed = true);

            void CheckTheme()
            {
                foreach (var severity in Enum.GetValues<ToastSeverity>())
                {
                    host.DataContext = new
                    {
                        IsUserNoticeVisible = true,
                        ActiveToast = new ToastNotification("Queue item moved", severity),
                        DismissNoticeCommand = command
                    };
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                    host.Measure(new Size(600, 200));
                    host.Arrange(new Rect(0, 0, 600, 200));
                    var background = Assert.IsType<SolidColorBrush>(toast.Background).Color;
                    foreach (var label in body.Children.OfType<TextBlock>())
                        Assert.True(Contrast(label.Foreground, background) >= 4.5, severity.ToString());
                    Assert.True(Contrast(button.Foreground, background) >= 4.5, severity.ToString());
                    Assert.Same(command, button.Command);
                    Assert.Equal("Dismiss notification", AutomationProperties.GetName(button));
                }
            }

            foreach (var theme in new[] { "Dark", "Light", "Amoled" })
            {
                ThemeManager.Apply(host.Resources, new ThemeConfiguration(theme, "#8290FF", "Segoe UI", 14));
                CheckTheme();
            }
            ThemeManager.ApplyHighContrast(host.Resources,
                new HighContrastThemePalette(Colors.Black, Colors.White, Colors.Yellow, Colors.Black, Colors.Gray));
            CheckTheme();
            var dismiss = Assert.IsAssignableFrom<IInvokeProvider>(
                new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke));
            dismiss.Invoke();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.True(dismissed);
        });
        Assert.Null(error);
    }

    [Theory]
    [InlineData(Orientation.Vertical)]
    [InlineData(Orientation.Horizontal)]
    public async Task ScrollbarsKeepASizeableThumbWhenTheExtentIsLarge(Orientation orientation)
    {
        var error = await RunOnStaAsync(() =>
        {
            var theme = LoadTheme();
            var host = new Grid();
            host.Resources.MergedDictionaries.Add(theme);
            var bar = new ScrollBar
            {
                Orientation = orientation,
                Maximum = 100_000,
                ViewportSize = 300,
                Style = Assert.IsType<Style>(theme["ThemedScrollBarStyle"])
            };
            host.Children.Add(bar);
            var vertical = orientation == Orientation.Vertical;
            var size = vertical ? new Size(14, 400) : new Size(400, 14);
            host.Measure(size);
            host.Arrange(new Rect(size));
            var track = Assert.IsType<Track>(bar.Template.FindName("PART_Track", bar));
            Assert.InRange(vertical ? track.Thumb.ActualHeight : track.Thumb.ActualWidth, 36, 38);
            Assert.True(track.ValueFromDistance(vertical ? 0 : 100, vertical ? 100 : 0) > 0);

            foreach (var themeName in new[] { "Dark", "Light", "Amoled" })
            {
                ThemeManager.Apply(host.Resources, new ThemeConfiguration(themeName, "#8290FF", "Segoe UI", 14));
                var rail = Assert.IsType<SolidColorBrush>(host.FindResource("SurfaceRaisedBrush")).Color;
                Assert.True(Contrast(Assert.IsType<SolidColorBrush>(host.FindResource("ScrollThumbBrush")), rail) >= 3);
            }
            var gallery = new ListBox { Style = Assert.IsType<Style>(theme["GalleryListStyle"]) };
            Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetVerticalScrollBarVisibility(gallery));
            Assert.True(VirtualizingPanel.GetIsVirtualizing(gallery));
        });
        Assert.Null(error);
    }

    [Fact]
    public async Task HighlightTextBlockUsesThemedHighContrastRunsAcrossThemes()
    {
        var error = await RunOnStaAsync(() =>
        {
            var host = new Grid();
            host.Resources.MergedDictionaries.Add(LoadTheme());
            var block = new HighlightTextBlock
            {
                SourceText = "Ambient Echoes",
                Query = "Echo"
            };
            host.Children.Add(block);

            var runs = block.Inlines.OfType<Run>().ToArray();
            var highlighted = Assert.Single(runs, run => run.Text == "Echo");

            foreach (var themeName in new[] { "Dark", "Light", "Amoled" })
            {
                ThemeManager.Apply(host.Resources, new ThemeConfiguration(themeName, "#8290FF", "Segoe UI", 14));
                var bg = Assert.IsType<SolidColorBrush>(highlighted.Background);
                var fg = Assert.IsType<SolidColorBrush>(highlighted.Foreground);
                Assert.True(
                    ThemeManager.ContrastRatio(fg.Color, bg.Color) >= 4.5,
                    $"HighlightTextBlock contrast failed for {themeName} theme.");
            }

            var hcPalette = new HighContrastThemePalette(
                Window: Colors.Black,
                WindowText: Colors.White,
                Highlight: Color.FromRgb(26, 235, 255),
                HighlightText: Colors.Black,
                GrayText: Color.FromRgb(63, 242, 63));
            ThemeManager.ApplyHighContrast(host.Resources, hcPalette);
            Assert.Equal(hcPalette.Highlight, Assert.IsType<SolidColorBrush>(highlighted.Background).Color);
            Assert.Equal(hcPalette.HighlightText, Assert.IsType<SolidColorBrush>(highlighted.Foreground).Color);
        });
        Assert.Null(error);
    }

    private static double Contrast(Brush foreground, Color background) =>
        ThemeManager.ContrastRatio(Assert.IsType<SolidColorBrush>(foreground).Color, background);

    private static ResourceDictionary LoadTheme()
    {
        return Assert.IsType<ResourceDictionary>(
            Application.LoadComponent(
                new Uri(
                    "/Dextromethorphan;component/UI/Styles/Theme.xaml",
                    UriKind.Relative)));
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
}
