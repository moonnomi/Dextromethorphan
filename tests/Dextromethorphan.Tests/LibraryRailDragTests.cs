using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Dextromethorphan.App.UI;
using Dextromethorphan.App.ViewModels;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class LibraryRailDragTests
{
    [Fact]
    public Task PointerPreviewDoesNotNavigateAndReleaseUsesOneCommand() => OnSta(() =>
    {
        using var rail = new Rail();
        var drag = rail.Drag;
        drag.Press(rail.Center(0));
        Assert.True(drag.Move(rail.Center(1), true, () => true));
        Assert.True(drag.IsDragging);
        Assert.True(LibraryRailDrag.GetIsDropTarget(rail.Tabs[1]));
        Assert.False(LibraryRailDrag.GetIsDropTarget(rail.Tabs[0]));
        Assert.Empty(rail.Calls);
        Assert.True(rail.Tabs[0].IsChecked); // Checked and UIA selection are still the real current view.
        Assert.False(rail.Tabs[1].IsChecked);

        Assert.True(drag.Move(rail.Center(2), true));
        Assert.False(LibraryRailDrag.GetIsDropTarget(rail.Tabs[1]));
        Assert.True(LibraryRailDrag.GetIsDropTarget(rail.Tabs[2]));
        Assert.Empty(rail.Calls);
        Assert.True(drag.Release(rail.Center(2)));
        Assert.False(drag.IsDragging);
        Assert.False(LibraryRailDrag.GetIsDropTarget(rail.Tabs[2]));
        Assert.True(rail.Tabs[2].IsChecked);
        Assert.False(drag.Release(rail.Center(2)));
        Assert.Equal(["Genres"], rail.Calls);
    });

    [Fact]
    public Task ClickAndMovementBelowTheVerticalThresholdAreNotIntercepted() => OnSta(() =>
    {
        using var rail = new Rail();
        void NotCaptured() => throw new InvalidOperationException("Native click must remain armed");
        var source = rail.Center(0);
        rail.Drag.Press(source);
        Assert.False(rail.Drag.Move(source + new Vector(2, 2), true, () => { NotCaptured(); return false; }));
        Assert.False(rail.Drag.Move(source + new Vector(25, 8), true, () => { NotCaptured(); return false; }));
        Assert.False(rail.Drag.Release(source));
        rail.Drag.Press(rail.Center(1)); // Only the already selected button starts a gesture.
        Assert.False(rail.Drag.Move(rail.Center(2), true, () => { NotCaptured(); return false; }));
        Assert.False(rail.Drag.Release(rail.Center(1)));
        Assert.Empty(rail.Calls);

        Assert.False(LibraryRailDrag.Controller.PassedThreshold(new Vector(0, 7), 8));
        Assert.True(LibraryRailDrag.Controller.PassedThreshold(new Vector(4, -8), 8));
    });

    [Fact]
    public Task EscapeLostPointerAndSameViewNeverExecuteOrLeaveFeedbackBehind() => OnSta(() =>
    {
        using var rail = new Rail();
        var drag = rail.Drag;
        for (var pass = 0; pass < 3; pass++)
        {
            drag.Press(rail.Center(0));
            Assert.True(drag.Move(rail.Center(2), true, () => true));
            switch (pass)
            {
                case 0:
                    Assert.True(drag.Cancel());
                    Assert.False(drag.Release(rail.Center(2)));
                    break;
                case 1:
                    Assert.True(drag.Move(rail.Center(2), leftButtonDown: false));
                    Assert.False(drag.Release(rail.Center(2)));
                    break;
                default:
                    Assert.True(drag.Release(rail.Center(0)));
                    break;
            }
            Assert.False(drag.IsDragging);
            Assert.False(LibraryRailDrag.GetIsDropTarget(rail.Tabs[2]));
            Assert.Empty(rail.Calls);
        }

        drag.Press(rail.Center(0));
        Assert.True(drag.Move(rail.Center(1), true, () => true));
        rail.Tabs[1].IsChecked = true; // A keyboard shortcut or another navigation source wins.
        Assert.False(drag.Release(rail.Center(2)));
        Assert.Empty(rail.Calls);
    });

    [Fact]
    public Task SkipsDisabledUnrelatedClippedAndOutsideTargetsEvenWithPointerCapture() => OnSta(() =>
    {
        using var rail = new Rail();
        rail.Tabs[1].IsEnabled = false;
        rail.Tabs[2].Command = new RelayCommand(_ => throw new InvalidOperationException("Unrelated command"));
        rail.ClipToHeight(121); // Folders is below the visible navigation viewport.
        foreach (var point in new[] { rail.Center(1), rail.Center(2), rail.Center(3), rail.Center(2) + new Vector(190, 0) })
        {
            rail.Drag.Press(rail.Center(0));
            Assert.True(rail.Drag.Move(rail.Center(1), true, () => true)); // Cross the vertical threshold first.
            Assert.True(rail.Drag.Move(point, true));
            Assert.DoesNotContain(rail.Tabs, LibraryRailDrag.GetIsDropTarget);
            Assert.True(rail.Drag.Release(point));
            Assert.Empty(rail.Calls);
            Assert.True(rail.Tabs[0].IsChecked);
        }
    });

    [Fact]
    public Task ReducedMotionKeepsRealControlsInPlaceAndOnlyMarksTheDropTarget() => OnSta(() =>
    {
        using var rail = new Rail();
        var start = rail.Center(0);
        rail.Drag.Press(start);
        Assert.True(rail.Drag.Move(rail.Center(1), true, () => true));
        Assert.Equal(start, rail.Center(0));
        Assert.Equal(Visibility.Collapsed, rail.Lens.Visibility);
        Assert.False(LibraryRailDrag.GetSelectionSuppressed(rail.Tabs[0]));
        Assert.True(LibraryRailDrag.GetIsDropTarget(rail.Tabs[1]));
        Assert.True(rail.Drag.Release(rail.Center(1)));
        Assert.Equal(["Artists"], rail.Calls);
    });

    [Fact]
    public Task NativeSelectionUsesOneCommandAndTheSameTravellingLens() => OnSta(() =>
    {
        using var rail = new Rail(allowFlight: true);
        var initialY = rail.Tabs[0].TranslatePoint(new Point(), rail.Panel).Y;
        rail.SelectNative(2);
        Assert.Equal(["Genres"], rail.Calls);
        Assert.True(rail.Tabs[2].IsChecked);
        Assert.Equal(Visibility.Visible, rail.Lens.Visibility);
        Assert.False(rail.Lens.IsHitTestVisible);
        Assert.True(LibraryRailDrag.GetIsLensInFlight(rail.Tabs[1]));
        Assert.Equal(initialY, rail.PlatePosition.Y, precision: 6); // no teleport to the new checked item
        Assert.True(LibraryRailDrag.GetSelectionSuppressed(rail.Tabs[0]));
        Assert.True(LibraryRailDrag.GetSelectionSuppressed(rail.Tabs[2]));

        // A few real frames into the first flight, a quick press on a different row
        // must not restore the first flight's destination.
        for (var i = 0; i < 4; i++) rail.Drag.Advance(1 / 60d);
        var inFlight = rail.PlatePosition.Y;
        Assert.InRange(inFlight, initialY + 1, rail.RowTop(2) - 1);
        rail.Drag.Press(rail.Center(1));
        rail.SelectNative(1);
        Assert.Equal(["Genres", "Artists"], rail.Calls);
        Assert.Equal(inFlight, rail.PlatePosition.Y, precision: 6);
        Assert.True(rail.Tabs[1].IsChecked);
        Assert.False(LibraryRailDrag.GetSelectionSuppressed(rail.Tabs[2]));

        rail.Drag.Cancel();
        Assert.Equal(Visibility.Collapsed, rail.Lens.Visibility);
        Assert.False(LibraryRailDrag.GetIsLensInFlight(rail.Tabs[1]));
        Assert.DoesNotContain(rail.Tabs, LibraryRailDrag.GetSelectionSuppressed);
    });

    [Fact]
    public Task MotionOffLeavesTheNativeDestinationVisibleOnClick() => OnSta(() =>
    {
        using var rail = new Rail();
        rail.SelectNative(3);
        Assert.Equal(["Folders"], rail.Calls);
        Assert.True(rail.Tabs[3].IsChecked);
        Assert.Equal(Visibility.Collapsed, rail.Lens.Visibility);
        Assert.DoesNotContain(rail.Tabs, LibraryRailDrag.GetSelectionSuppressed);
    });

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public Task ATapBouncesPastTheRowThenSettlesAndStopsWorking(int row) => OnSta(() =>
    {
        using var rail = new Rail(allowFlight: true);
        rail.SelectNative(row);
        Assert.True(rail.Drag.IsAwake);
        double furthest = 0, tallest = 0, widest = 0, squashed = 1;
        var frames = 0;
        while (rail.Drag.IsAwake && frames++ < 120)
        {
            rail.Drag.Advance(1 / 60d);
            if (!rail.Drag.IsAwake) break;
            furthest = Math.Max(furthest, rail.PlatePosition.Y);
            tallest = Math.Max(tallest, rail.PlateScale.ScaleY);
            squashed = Math.Min(squashed, rail.PlateScale.ScaleY);
            widest = Math.Max(widest, rail.PlateScale.ScaleX);
        }
        Assert.InRange(frames, 15, 75); // lively, and over in roughly a second at most
        Assert.InRange(furthest - rail.RowTop(row), 2, 9);
        Assert.True(tallest > 1.06);
        Assert.True(squashed < .995);
        Assert.InRange(widest, 1, 1.056); // the rail leaves only 5 DIPs of air on each side
        Assert.False(rail.Drag.IsAwake); // no per-frame callback once the native row takes over
        Assert.Equal(Visibility.Collapsed, rail.Lens.Visibility);
        Assert.DoesNotContain(rail.Tabs, LibraryRailDrag.GetSelectionSuppressed);
    });

    [Fact]
    public Task AHeldLensFollowsThePointerYieldsAtTheEndsAndSleepsWhenStill() => OnSta(() =>
    {
        using var rail = new Rail(allowFlight: true);
        rail.Drag.Press(rail.Center(0));
        Assert.True(rail.Drag.Move(rail.Center(1), true, () => true));
        rail.Drag.Advance(1 / 60d);
        Assert.Equal(rail.RowTop(1), rail.PlatePosition.Y, precision: 3);

        Assert.True(rail.Drag.Move(rail.Center(0) - new Vector(0, 200), true));
        for (var i = 0; i < 120 && rail.Drag.IsAwake; i++) rail.Drag.Advance(1 / 60d);
        Assert.InRange(rail.PlatePosition.Y, -7.001, -1);
        Assert.False(rail.Drag.IsAwake);
        Assert.True(rail.Drag.IsDragging);
        rail.Drag.Cancel();
        Assert.Equal(Visibility.Collapsed, rail.Lens.Visibility);
    });

    [Fact]
    public void RetargetingAFlightKeepsItsMomentum()
    {
        var flight = new RailFlight();
        flight.Place(0);
        flight.Aim(200);
        for (var i = 0; i < 5; i++) flight.Fly(200, 1 / 60d);
        var (y, velocity) = (flight.Y, flight.Velocity);
        Assert.True(velocity > 0);
        flight.Aim(0);
        flight.Fly(0, 1 / 240d);
        Assert.True(flight.Y > y); // still carried downwards before it turns back
        Assert.InRange(flight.Velocity, 0, velocity);
    }

    private sealed class Rail : IDisposable
    {
        private readonly Grid _root = new() { Width = 154, Height = 152, ClipToBounds = true };
        private readonly UniformGrid _panel = new() { Columns = 1 };
        public List<string> Calls { get; } = new();
        public RadioButton[] Tabs { get; }
        public Border Lens { get; } = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        private readonly LibraryRailDrag.Controller? _controlledMotion;
        public LibraryRailDrag.Controller Drag => _controlledMotion ?? LibraryRailDrag.GetController(_panel)!;
        public Panel Panel => _panel;
        public TranslateTransform PlatePosition => (TranslateTransform)((TransformGroup)Lens.RenderTransform).Children[1];
        public ScaleTransform PlateScale => (ScaleTransform)((TransformGroup)Lens.RenderTransform).Children[0];
        public double RowTop(int index) => Tabs[index].TranslatePoint(new Point(), _panel).Y;
        public void SelectNative(int index)
        {
            var peer = UIElementAutomationPeer.CreatePeerForElement(Tabs[index]);
            Assert.IsAssignableFrom<ISelectionItemProvider>(peer.GetPattern(PatternInterface.SelectionItem)).Select();
        }

        public Rail(bool allowFlight = false)
        {
            _root.Children.Add(Lens);
            _root.Children.Add(_panel);
            Tabs = new[] { "Albums", "Artists", "Genres", "Folders" }.Select<string, RadioButton>(title => new NavigationRadioButton
            {
                Content = title, CommandParameter = title
            }).ToArray();
            var command = new RelayCommand(value =>
            {
                var title = Assert.IsType<string>(value);
                Calls.Add(title);
                Tabs.Single(tab => Equals(tab.CommandParameter, title)).IsChecked = true;
            });
            foreach (var tab in Tabs)
            {
                tab.Command = command;
                _panel.Children.Add(tab);
            }
            Tabs[0].IsChecked = true;
            Arrange(_root, 152);
            LibraryRailDrag.SetAnimationsEnabled(_panel, false);
            if (allowFlight)
                _controlledMotion = new LibraryRailDrag.Controller(_panel, Lens, () => true);
            else
                LibraryRailDrag.SetLens(_panel, Lens);
        }

        public Point Center(int index) =>
            Tabs[index].TranslatePoint(new Point(Tabs[index].ActualWidth / 2, Tabs[index].ActualHeight / 2), _panel);

        public void ClipToHeight(double height)
        {
            var viewport = new Border { ClipToBounds = true, Child = _root };
            Arrange(viewport, height);
        }

        private static void Arrange(FrameworkElement element, double height)
        {
            var size = new Size(154, height);
            element.Measure(size);
            element.Arrange(new Rect(size));
            element.UpdateLayout();
        }

        public void Dispose()
        {
            _controlledMotion?.Dispose();
            _panel.ClearValue(LibraryRailDrag.LensProperty);
        }
    }

    private static Task OnSta(Action action)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { action(); result.SetResult(); }
            catch (Exception error) { result.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
    }
}
