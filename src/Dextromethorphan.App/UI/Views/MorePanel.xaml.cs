using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.UI.Views;

/// <summary>
/// The page behind the player's three dots: rating, a few round buttons and, when the song has any,
/// its chapters and bookmarks. It also takes in whatever the player has no room to show.
/// </summary>
public partial class MorePanel : UserControl
{
    public MorePanel()
    {
        StandaloneResourceFallback.Ensure(Resources);
        InitializeComponent();
        // A song can end, or the last bookmark go, while its list is open.
        foreach (var list in new[] { ChapterList, BookmarkList })
            ((System.Collections.Specialized.INotifyCollectionChanged)list.Items).CollectionChanged += (_, _) =>
            {
                if (IsListOpen && list.Visibility == Visibility.Visible && !list.HasItems) ShowHome();
            };
        foreach (var button in Tiles.Children.OfType<ButtonBase>().Concat(Stars.Children.OfType<ButtonBase>()).Append(Love))
            PressSpring.Attach(button, ReferenceEquals(button.Parent, Tiles) ? 1.05 : 1.2, .84, () => Motion);
    }

    internal event EventHandler? SpeedRequested;
    internal event EventHandler? FocusViewRequested;
    internal event EventHandler? FullScreenRequested;
    internal event EventHandler? QueueRequested;

    private MainViewModel? Model => DataContext as MainViewModel;
    private bool Motion => MotionPolicy.IsEnabled(Model?.AnimationsEnabled == true);
    internal bool IsListOpen => Deck.Current == 1;

    /// <param name="square">The mini-player: it also lacks volume, queue and focus view.</param>
    /// <param name="noModes">The bar is too narrow for speed, shuffle and repeat.</param>
    internal void Prepare(bool square, bool noModes, bool fullScreen)
    {
        static Visibility If(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;
        VolumeRow.Visibility = QueueTile.Visibility = FocusTile.Visibility = If(square);
        SpeedTile.Visibility = ShuffleTile.Visibility = RepeatTile.Visibility = If(square || noModes);
        (Tiles.Columns, Width) = square ? (5, 348) : (4, 312); // two rows either way
        FullScreenTile.IsChecked = fullScreen;
        ShowHome(animate: false);
    }

    internal void ShowHome(bool animate = true)
    {
        var hadFocus = IsKeyboardFocusWithin;
        Deck.GoTo(0, animate && Motion);
        if (hadFocus) (BookmarksRow.IsVisible ? BookmarksRow : (UIElement)Love).Focus();
    }

    private void ShowList(ItemsControl list, string title)
    {
        ChapterList.Visibility = BookmarkList.Visibility = Visibility.Collapsed;
        list.Visibility = Visibility.Visible;
        ListTitle.Text = title;
        Deck.GoTo(1, Motion);
        Back.Focus();
    }

    private void Chapters_Click(object sender, RoutedEventArgs e) => ShowList(ChapterList, "Chapters");
    private void Bookmarks_Click(object sender, RoutedEventArgs e) => ShowList(BookmarkList, "Bookmarks");
    private void Back_Click(object sender, RoutedEventArgs e) => ShowHome();

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PlaybackBookmark bookmark || Window.GetWindow(this) is not { } window) return;
        var name = TextPromptDialog.Show(window, "Rename bookmark", "Bookmark name", bookmark.Name);
        if (name is not null) Model?.RenameBookmarkCommand.Execute(new BookmarkRenameRequest(bookmark, name));
    }

    // A click flips a toggle by itself. Those that open something, or have three states, show the real one instead.
    private static void Refresh(object toggle) =>
        BindingOperations.GetBindingExpression((DependencyObject)toggle, ToggleButton.IsCheckedProperty)?.UpdateTarget();

    private void Repeat_Click(object sender, RoutedEventArgs e)
    {
        Model?.CycleRepeatCommand.Execute(null);
        Refresh(sender);
    }

    private void Speed_Click(object sender, RoutedEventArgs e)
    {
        Refresh(sender);
        SpeedRequested?.Invoke(this, EventArgs.Empty);
    }

    private void Queue_Click(object sender, RoutedEventArgs e) => QueueRequested?.Invoke(this, EventArgs.Empty);
    private void Focus_Click(object sender, RoutedEventArgs e) => FocusViewRequested?.Invoke(this, EventArgs.Empty);
    private void FullScreen_Click(object sender, RoutedEventArgs e) => FullScreenRequested?.Invoke(this, EventArgs.Empty);
}
