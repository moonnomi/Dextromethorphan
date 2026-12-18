using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Dextromethorphan.App.UI;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class ScrollTailTests
{
    [Fact]
    public Task AppendingOrRemovingMusicMovesOnlyTheTailAndRestoresTheRealMargin()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var titles = new ObservableCollection<string> { "first", "second" };
                var rowStyle = new Style(typeof(ListBoxItem));
                rowStyle.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(2, 1, 2, 3)));
                var list = new ListBox { ItemsSource = titles, ItemContainerStyle = rowStyle };
                ScrollTail.SetInset(list, 122);
                var root = new Grid { Children = { list } };
                void Layout()
                {
                    root.Measure(new Size(380, 390));
                    root.Arrange(new Rect(0, 0, 380, 390));
                    root.UpdateLayout();
                    root.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                }
                double Bottom(int index) => Assert.IsType<ListBoxItem>(
                    list.ItemContainerGenerator.ContainerFromIndex(index)).Margin.Bottom;
                Layout();
                list.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent, list));
                Layout();
                Assert.Equal(3, Bottom(0));
                Assert.Equal(125, Bottom(1));
                titles.Add("third");
                Layout();
                Assert.Equal(3, Bottom(0));
                Assert.Equal(3, Bottom(1));
                Assert.Equal(125, Bottom(2));
                titles.RemoveAt(2);
                Layout();
                Assert.Equal(3, Bottom(0));
                Assert.Equal(125, Bottom(1));
                ScrollTail.SetInset(list, 0);
                Assert.Equal(3, Bottom(1));
                done.SetResult();
            }
            catch (Exception e) { done.SetException(e); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
    }
}
