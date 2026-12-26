using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Dextromethorphan.App.UI;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class RowRealizationTests
{
    [Fact]
    public Task RowsKnowTheirHeightOnTheFirstPassAndBuildSecondaryContentAfterwards() => OnSta(() =>
    {
        const string xaml = """
            <ListBox xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                     xmlns:ui="clr-namespace:Dextromethorphan.App.UI;assembly=Dextromethorphan"
                     ui:RowMetrics.Height="50" Width="300" Height="500" BorderThickness="0" Padding="0"
                     VirtualizingPanel.ScrollUnit="Pixel" VirtualizingPanel.CacheLength="0">
              <ListBox.ItemTemplate><DataTemplate>
                <Grid Height="{Binding Path=(ui:RowMetrics.Height), RelativeSource={RelativeSource Self}}">
                  <TextBlock Text="{Binding}"/>
                  <ui:DeferredContent><DataTemplate><Button Content="{Binding}"/></DataTemplate></ui:DeferredContent>
                </Grid>
              </DataTemplate></ListBox.ItemTemplate>
            </ListBox>
            """;
        var list = (ListBox)XamlReader.Parse(xaml);
        list.ItemsSource = Enumerable.Range(0, 400).ToArray();
        using var host = new HwndSource(new HwndSourceParameters("rows", 300, 500) { WindowStyle = unchecked((int)0x80000000) }) { RootVisual = list };
        list.UpdateLayout();
        Assert.InRange(Find<ListBoxItem>(list).Count(), 9, 12); // not several screens of them
        Assert.Empty(Find<Button>(list).Where(button => button.DataContext is int));

        Pump();
        Assert.All(Find<DeferredContent>(list), deferred => Assert.True(deferred.IsVisible, "visible"));
        Assert.All(Find<DeferredContent>(list), deferred => Assert.IsType<Button>(deferred.Child));
        host.RootVisual = null;
    });

    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Find<T>(child)) yield return nested;
        }
    }

    private static Task OnSta(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { action(); done.SetResult(); }
            catch (Exception error) { done.SetException(error); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
    }
}
