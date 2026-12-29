namespace Dextromethorphan.App.ViewModels;

internal static class ArtworkResolutionPlanner
{
    // The gallery exposes its entire extent to WPF, but opening media files is only
    // worthwhile for visible rows and a small buffer on either side.
    public static IReadOnlyList<LibraryCardViewModel> GalleryWindow(
        IReadOnlyList<GalleryRowViewModel> rows, int firstRow, int visibleRows)
    {
        if (rows.Count == 0 || visibleRows <= 0) return [];
        firstRow = Math.Clamp(firstRow, 0, rows.Count - 1);
        var end = firstRow + Math.Min(visibleRows, rows.Count - firstRow);
        var cards = new List<LibraryCardViewModel>();
        for (var index = firstRow; index < end; index++)
            cards.AddRange(rows[index].Cards);
        for (var distance = 1; distance <= 2; distance++)
        {
            if (end + distance - 1 < rows.Count) cards.AddRange(rows[end + distance - 1].Cards);
            if (firstRow >= distance) cards.AddRange(rows[firstRow - distance].Cards);
        }
        return cards;
    }

    public static IReadOnlyList<LibraryCardViewModel> ForActiveView(
        string currentView,
        bool isCollectionDetailOpen,
        LibraryCardViewModel? selectedCard,
        IReadOnlyList<LibraryCardViewModel> galleryCards,
        IReadOnlyList<LibraryCardViewModel> sidebarCards)
    {
        if (isCollectionDetailOpen)
            return selectedCard is null ? [] : [selectedCard];

        return currentView switch
        {
            "Albums" or "Artists" or "Genres" => galleryCards,
            "Folders" or "Playlists" => sidebarCards,
            _ => []
        };
    }
}
