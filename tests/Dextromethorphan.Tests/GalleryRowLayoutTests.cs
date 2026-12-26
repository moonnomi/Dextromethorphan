using Dextromethorphan.App.UI;
using Dextromethorphan.App.ViewModels;

namespace Dextromethorphan.Tests;

public sealed class GalleryRowLayoutTests
{
    [Fact]
    public void PackPreservesEveryCardExactlyOnceAcrossPartialFinalRow()
    {
        var cards = Enumerable.Range(0, 302).Select(Card).ToArray();

        var rows = GalleryRowLayout.Pack(cards, 9);

        Assert.Equal(34, rows.Count);
        Assert.Equal(9, rows[0].Cards.Count);
        Assert.Equal(5, rows[^1].Cards.Count);
        Assert.Equal(cards, rows.SelectMany(row => row.Cards));
        Assert.Equal(
            Enumerable.Range(0, rows.Count).Select(index => index * 9),
            rows.Select(row => row.StartIndex));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(9)]
    [InlineData(17)]
    public void RepackingNeverDropsOrDuplicatesCards(int columns)
    {
        var cards = Enumerable.Range(0, 2_500).Select(Card).ToArray();

        var packed = GalleryRowLayout.Pack(cards, columns)
            .SelectMany(row => row.Cards)
            .ToArray();

        Assert.Equal(cards, packed);
        Assert.Equal(cards.Length, packed.Distinct(ReferenceEqualityComparer.Instance).Count());
    }

    [Fact]
    public void PackTreatsNonPositiveColumnCountAsOne()
    {
        var cards = Enumerable.Range(0, 3).Select(Card).ToArray();

        var rows = GalleryRowLayout.Pack(cards, 0);

        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => Assert.Single(row.Cards));
    }

    [Fact]
    public void EquivalentRepackRecognizesTheSameCardReferences()
    {
        var cards = Enumerable.Range(0, 24).Select(Card).ToArray();

        var first = GalleryRowLayout.Pack(cards, 7);
        var second = GalleryRowLayout.Pack(cards, 7);

        Assert.True(GalleryRowLayout.IsEquivalent(first, second));
        Assert.False(GalleryRowLayout.IsEquivalent(
            first,
            GalleryRowLayout.Pack(cards, 6)));
        var replacements = cards.ToArray();
        replacements[3] = Card(3);
        Assert.False(GalleryRowLayout.IsEquivalent(
            first,
            GalleryRowLayout.Pack(replacements, 7)));
    }

    [Theory]
    [InlineData(24, 60)]
    [InlineData(60, 24)]
    [InlineData(24, 24)]
    [InlineData(0, 24)]
    [InlineData(24, 0)]
    [InlineData(24, 9_000)]
    public void SwitchingViewsShowsTheNewCardsThroughTheRowsAlreadyOnScreen(int before, int after)
    {
        var rows = new ObservableRangeCollection<GalleryRowViewModel>();
        GalleryRowLayout.Apply(rows, GalleryRowLayout.Pack(Enumerable.Range(0, before).Select(Card).ToArray(), 6));
        var realized = rows.Take(4).ToArray();
        var resets = 0;
        rows.CollectionChanged += (_, e) => resets += e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset ? 1 : 0;
        var next = GalleryRowLayout.Pack(Enumerable.Range(1_000, after).Select(Card).ToArray(), 6);

        GalleryRowLayout.Apply(rows, next);

        Assert.True(GalleryRowLayout.IsEquivalent(rows, next));
        var large = Math.Abs(before - after) > 3_072 || before == 0 || after == 0;
        Assert.Equal(large ? 1 : 0, resets);
        if (!large) Assert.Equal(realized, rows.Take(4));
    }

    private static LibraryCardViewModel Card(int index) => new()
    {
        Kind = "Album",
        Key = index.ToString(),
        Title = $"Album {index}",
        TrackCount = 1
    };
}
