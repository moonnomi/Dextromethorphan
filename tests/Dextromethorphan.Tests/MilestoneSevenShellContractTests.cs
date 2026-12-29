using System.Globalization;
using System.Windows;
using System.Xml.Linq;
using Dextromethorphan.App.UI;

namespace Dextromethorphan.Tests;

public sealed class MilestoneSevenShellContractTests
{
    [Fact]
    public void QueuePanelSupportsDockCollapseAndSettingsControl()
    {
        var main = Load("src/Dextromethorphan.App/MainWindow.xaml");
        var queueView = Load("src/Dextromethorphan.App/UI/Views/QueueInspectorView.xaml");
        var queue = NamedElement(main, "QueueInspectorPanel");

        Assert.Contains("QueuePanelColumn", AttachedAttribute(queue, "Column"));
        Assert.Contains("QueuePanelExpanded", Attribute(queue, "Visibility"));
        var transport = NamedElement(main, "FloatingTransport");
        Assert.Contains("ToggleQueueCommand", Attribute(transport.Descendants().Single(element => Attribute(element, "Name") == "TransportQueueButton"), "Command"));
        Assert.DoesNotContain(main.Descendants(), element =>
            Attribute(element, "Visibility")?.Contains("QueuePanelCollapsed", StringComparison.Ordinal) == true);
        Assert.Contains(
            main.Descendants().Concat(queueView.Descendants()),
            element => Attribute(element, "Command")?.Contains(
                "SetQueueDockSideCommand",
                StringComparison.Ordinal) == true);

        var settings = Load("src/Dextromethorphan.App/SettingsWindow.xaml");
        Assert.Contains(
            settings.Descendants(),
            element => Attribute(element, "SelectedItem")?.Contains(
                "QueuePanelDockSide",
                StringComparison.Ordinal) == true);
        Assert.Contains(
            settings.Descendants(),
            element => Attribute(element, "IsChecked")?.Contains(
                "QueuePanelCompact",
                StringComparison.Ordinal) == true);
    }

    [Fact]
    public void PlayerBarCarriesOnlyEssentialControlsAndTheRestHaveAHome()
    {
        var main = Load("src/Dextromethorphan.App/MainWindow.xaml");
        var body = NamedElement(main, "PlayerBody");
        var controls = body.Descendants()
            .Where(element => element.Name.LocalName is "Button" or "Slider" or "PlaybackSeekSlider")
            .Select(element => Attribute(element, "Name") ?? Attribute(element, "Command"))
            .ToArray();
        Assert.Equal(
        [
            "TransportArtworkButton", "TransportTitleButton", "ShuffleButton",
            "{Binding PreviousCommand}", "{Binding TogglePlaybackCommand}", "{Binding NextCommand}", "RepeatButton", "SeekSlider",
            "VolumeButton", "TransportQueueButton", "FocusViewButton", "SpeedButton", "PlaybackMenuButton"
        ], controls);

        var volume = NamedElement(main, "VolumeSlider");
        Assert.Contains(NamedElement(main, "VolumePill"), volume.Ancestors());
        Assert.Equal("Vertical", Attribute(volume, "Orientation"));
        Assert.Single(
            Load("src/Dextromethorphan.App/UI/Views/NowPlayingView.xaml").Descendants(),
            element => element.Name.LocalName == "RatingStars");
    }

    [Fact]
    public void NowPlayingInspectorHasMutuallySelectableLyricsAndDetails()
    {
        var main = Load("src/Dextromethorphan.App/MainWindow.xaml");
        var nowPlaying = Load("src/Dextromethorphan.App/UI/Views/NowPlayingView.xaml");
        var allElements = main.Descendants().Concat(nowPlaying.Descendants()).ToArray();
        var parameters = allElements
            .Where(element => element.Name.LocalName == "RadioButton")
            .Select(element => Attribute(element, "CommandParameter"))
            .Where(value => value is not null)
            .ToArray();

        Assert.Contains("Lyrics", parameters);
        Assert.Contains("Metadata", parameters);
        Assert.Contains(
            allElements,
            element => Attribute(element, "Visibility")?.Contains(
                "IsLyricsInspectorSelected",
                StringComparison.Ordinal) == true);
        Assert.Contains(
            allElements,
            element => Attribute(element, "Visibility")?.Contains(
                "IsMetadataInspectorSelected",
                StringComparison.Ordinal) == true);

        var bindings = allElements
            .SelectMany(element => element.Attributes())
            .Select(attribute => attribute.Value)
            .ToArray();
        Assert.Contains(bindings, value => value.Contains("CurrentTrack.QualityText", StringComparison.Ordinal));
        Assert.Contains(bindings, value => value.Contains("CurrentTrack.ReplayGainDisplayText", StringComparison.Ordinal));
        Assert.Contains(bindings, value => value.Contains("CurrentTrack.Path", StringComparison.Ordinal));
    }

    [Fact]
    public void BooleanGridLengthConverterCollapsesAndRestoresStarColumns()
    {
        var converter = new BooleanToGridLengthConverter();

        var collapsed = Assert.IsType<GridLength>(converter.Convert(
            false,
            typeof(GridLength),
            "0.95*",
            CultureInfo.InvariantCulture));
        var visible = Assert.IsType<GridLength>(converter.Convert(
            true,
            typeof(GridLength),
            "0.95*",
            CultureInfo.InvariantCulture));

        Assert.Equal(0, collapsed.Value);
        Assert.True(visible.IsStar);
        Assert.Equal(0.95, visible.Value, precision: 3);
    }

    [Fact]
    public void SidebarPlaylistContextMenuBindsCommandsViaPlacementTargetTag()
    {
        var main = Load("src/Dextromethorphan.App/MainWindow.xaml");
        var template = Assert.Single(
            main.Descendants(),
            element => Attribute(element, "Key") == "SidebarCardTemplate");
        var button = Assert.Single(template.Elements(), element => element.Name.LocalName == "Button");
        Assert.Contains("AncestorType=ListBox", Attribute(button, "Tag"));

        var menuItems = template.Descendants()
            .Where(element => element.Name.LocalName == "MenuItem")
            .ToArray();
        Assert.Equal(4, menuItems.Length);
        foreach (var item in menuItems)
        {
            var command = Attribute(item, "Command");
            Assert.NotNull(command);
            Assert.Contains("PlacementTarget.Tag.", command);
            Assert.DoesNotContain("PlacementTarget.DataContext.", command);
            Assert.Contains("PlacementTarget.DataContext", Attribute(item, "CommandParameter"));
        }
    }

    private static XDocument Load(string relativePath) =>
        XDocument.Load(Path.Combine(RepositoryRoot(), relativePath));

    private static XElement NamedElement(XDocument document, string name) =>
        Assert.Single(
            document.Descendants(),
            element => Attribute(element, "Name") == name);

    private static string? Attribute(XElement element, string localName) =>
        element.Attributes()
            .FirstOrDefault(attribute => attribute.Name.LocalName == localName)
            ?.Value;

    private static string? AttachedAttribute(XElement element, string property) =>
        element.Attributes()
            .FirstOrDefault(attribute =>
                attribute.Name.LocalName.Equals(property, StringComparison.Ordinal)
                || attribute.Name.LocalName.EndsWith(
                    "." + property,
                    StringComparison.Ordinal))
            ?.Value;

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
