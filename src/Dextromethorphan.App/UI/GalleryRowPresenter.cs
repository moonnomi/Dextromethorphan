using System.Windows;
using System.Windows.Controls;
using Dextromethorphan.App.ViewModels;

namespace Dextromethorphan.App.UI;

public sealed class GalleryRowPresenter : StackPanel
{
    public static readonly DependencyProperty CardsProperty = DependencyProperty.Register(
        nameof(Cards), typeof(IReadOnlyList<LibraryCardViewModel>), typeof(GalleryRowPresenter),
        new FrameworkPropertyMetadata(null, OnPresentationChanged));

    public static readonly DependencyProperty CardTemplateProperty = DependencyProperty.Register(
        nameof(CardTemplate), typeof(DataTemplate), typeof(GalleryRowPresenter),
        new FrameworkPropertyMetadata(null, OnPresentationChanged));

    public GalleryRowPresenter() => Orientation = Orientation.Horizontal;

    public IReadOnlyList<LibraryCardViewModel>? Cards
    {
        get => (IReadOnlyList<LibraryCardViewModel>?)GetValue(CardsProperty);
        set => SetValue(CardsProperty, value);
    }

    public DataTemplate? CardTemplate
    {
        get => (DataTemplate?)GetValue(CardTemplateProperty);
        set => SetValue(CardTemplateProperty, value);
    }

    internal ContentPresenter? ContainerFromIndex(int index) =>
        index >= 0 && index < Children.Count ? (ContentPresenter)Children[index] : null;

    private static void OnPresentationChanged(DependencyObject element, DependencyPropertyChangedEventArgs args) =>
        ((GalleryRowPresenter)element).UpdateSlots();

    private void UpdateSlots()
    {
        var cards = Cards;
        var template = CardTemplate;
        var count = template is null ? 0 : cards?.Count ?? 0;
        for (var index = 0; index < count; index++)
        {
            var slot = ContainerFromIndex(index);
            if (slot is null)
            {
                slot = new ContentPresenter { ContentTemplate = template };
                Children.Add(slot);
            }
            else if (!ReferenceEquals(slot.ContentTemplate, template))
                slot.ContentTemplate = template;

            if (!ReferenceEquals(slot.Content, cards![index])) slot.Content = cards[index];
        }

        for (var index = count; index < Children.Count; index++)
        {
            var slot = (ContentPresenter)Children[index];
            slot.Content = null;
            slot.Visibility = Visibility.Collapsed;
        }
        for (var index = 0; index < count; index++)
            Children[index].Visibility = Visibility.Visible;
    }
}
