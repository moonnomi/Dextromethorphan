using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Dextromethorphan.App.UI;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class ShellPolishTests
{
    [Fact]
    public Task OnlyVisibleSelectionSamplesTheRailAndInkIsNotAShaderInput() => OnSta(() =>
    {
        var theme = (ResourceDictionary)Application.LoadComponent(
            new Uri("/Dextromethorphan;component/UI/Styles/Theme.xaml", UriKind.Relative));
        var root = new Grid();
        root.Resources.MergedDictionaries.Add(theme);
        var backplate = new Border { Background = Brushes.SteelBlue };
        var buttons = new UniformGrid { Columns = 1 };
        LibraryRailDrag.SetBackdropSource(buttons, backplate);
        root.Children.Add(backplate);
        root.Children.Add(buttons);
        RadioButton Tab(string name) => new() { Content = name, Style = (Style)theme["LibraryRailTab"] };
        var first = Tab("Albums");
        var second = Tab("Artists");
        buttons.Children.Add(first);
        buttons.Children.Add(second);
        first.IsChecked = true;
        var size = new Size(155, 74);
        root.Measure(size);
        root.Arrange(new Rect(size));
        root.UpdateLayout();

        var firstLens = Assert.IsType<TransportOptics>(first.Template.FindName("RailOptics", first));
        var secondLens = Assert.IsType<TransportOptics>(second.Template.FindName("RailOptics", second));
        var glyph = Assert.IsType<TextBlock>(first.Template.FindName("Glyph", first));
        Assert.Same(backplate, firstLens.BackdropSource);
        Assert.Same(backplate, secondLens.BackdropSource);
        Assert.False(backplate.IsAncestorOf(firstLens));
        Assert.False(backplate.IsAncestorOf(glyph));
        Assert.False(firstLens.IsAncestorOf(glyph));
        Assert.False(firstLens.Focusable || firstLens.IsHitTestVisible);

        Assert.Equal(Visibility.Visible, firstLens.Visibility);
        Assert.Equal(Visibility.Collapsed, secondLens.Visibility);
        // A disconnected/software HWND keeps the existing, opaque-to-type native indicator.
        Assert.False(firstLens.IsActive);
        Assert.NotNull(Assert.IsType<Border>(first.Template.FindName("Indicator", first)).Background);
        second.IsChecked = true;
        Assert.Equal(Visibility.Collapsed, firstLens.Visibility);
        Assert.Equal(Visibility.Visible, secondLens.Visibility);
    });

    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    [InlineData("Amoled")]
    public void IdleSearchHasAContinuousThemeSafeOutline(string theme)
    {
        var resources = new ResourceDictionary();
        var p = ThemeManager.Apply(resources, new ThemeConfiguration(theme, "#739BFF", "Segoe UI", 14));
        var outline = Assert.IsType<SolidColorBrush>(resources["SearchOutlineBrush"]).Color;
        Assert.Equal(255, outline.A);
        Assert.True(ThemeManager.ContrastRatio(outline, p.SurfaceRaised) >= 3);
        Assert.True(ThemeManager.ContrastRatio(outline, GlassMaterials.FieldLipColor(p)) >= 3);
        var hc = new HighContrastThemePalette(Colors.Black, Colors.Yellow, Colors.Blue, Colors.White, Colors.Gray);
        ThemeManager.ApplyHighContrast(resources, hc);
        Assert.Equal(hc.WindowText, Assert.IsType<SolidColorBrush>(resources["SearchOutlineBrush"]).Color);
    }

    private static Task OnSta(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { action(); done.SetResult(); }
            catch (Exception error) { done.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
    }
}
