using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace Dextromethorphan.App.UI;

internal static class DependencyObjectTree
{
    public static DependencyObject? GetParent(DependencyObject current) =>
        current switch
        {
            ContentElement content =>
                ContentOperations.GetParent(content)
                ?? (content as FrameworkContentElement)?.Parent,
            Visual or Visual3D => VisualTreeHelper.GetParent(current),
            _ => LogicalTreeHelper.GetParent(current)
        };

    public static T? FindAncestor<T>(DependencyObject? current)
        where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = GetParent(current);
        }

        return null;
    }

    /// <summary>Every visual descendant of a type, including those inside collapsed containers.</summary>
    public static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
}
