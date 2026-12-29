using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Dextromethorphan.App.UI;

/// <summary>Cards side by side, one in view. It is as large as that card, so whatever holds it can follow.</summary>
public sealed class SlideDeck : Panel
{
    private static readonly SpringEase Arrive = new();
    internal int Current { get; private set; }

    internal void GoTo(int index, bool animate)
    {
        if (index == Current && InternalChildren[index].Visibility == Visibility.Visible) return;
        var forward = index > Current;
        var old = InternalChildren[Current];
        Current = index;
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var card = InternalChildren[i];
            var arrives = i == index;
            if (card.RenderTransform is not TranslateTransform { IsFrozen: false } slide) card.RenderTransform = slide = new TranslateTransform();
            slide.BeginAnimation(TranslateTransform.XProperty, null);
            card.BeginAnimation(OpacityProperty, null);
            card.IsHitTestVisible = arrives;
            if (!animate || !arrives && !ReferenceEquals(card, old))
            {
                (slide.X, card.Opacity, card.Visibility) = (0, 1, arrives ? Visibility.Visible : Visibility.Collapsed);
                continue;
            }
            card.Visibility = Visibility.Visible;
            double side = arrives == forward ? 1 : -1, distance = Math.Max(120, ActualWidth);
            var move = arrives
                ? new DoubleAnimation(side * distance * .7, 0, TimeSpan.FromMilliseconds(460)) { EasingFunction = Arrive }
                : new DoubleAnimation(0, side * distance * .5, TimeSpan.FromMilliseconds(190)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            if (!arrives) move.Completed += (_, _) => { if (InternalChildren.IndexOf(card) != Current) card.Visibility = Visibility.Collapsed; };
            slide.BeginAnimation(TranslateTransform.XProperty, move);
            card.BeginAnimation(OpacityProperty, new DoubleAnimation(arrives ? 0 : 1, arrives ? 1 : 0, TimeSpan.FromMilliseconds(arrives ? 170 : 110)));
        }
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (UIElement card in InternalChildren) card.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        return InternalChildren.Count == 0 ? default : InternalChildren[Current].DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (UIElement card in InternalChildren) card.Arrange(new Rect(0, 0, finalSize.Width, card.DesiredSize.Height));
        return finalSize;
    }
}
