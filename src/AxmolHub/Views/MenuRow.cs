using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace AxmolHub;

/// <summary>One row of a menu: a glyph, a name, and a tick when this is the answer in force. A row inside a
/// submenu carries no glyph — the parent names the question, the rows under it are its answers — and its title
/// keeps the whole glyph slot as inset, so a child never starts left of its parent. The width is fixed across
/// rows so the ticks land in a column rather than wherever each name happens to end.
///
/// Shared by every MenuFlyout that offers a choice: the assistant's switchboard (<c>MainWindow.BuildBottomMenu</c>)
/// and the diff viewer's view menu draw the same row, so a tick means the same thing in both.</summary>
internal static class MenuRow
{
    internal static Control Build(string? iconKey, string title, bool current, string? badge = null,
        bool chevron = false, double minWidth = 0, double iconSize = 15)
    {
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = minWidth,
        };

        var hasGlyph = iconKey is { Length: > 0 };
        if (hasGlyph)
        {
            var icon = HubActionIcon.Create(iconKey!, iconSize, iconSize <= 12 ? 1.35 : 1.5);
            icon.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(icon, 0);
            header.Children.Add(icon);
        }

        // Named rather than positional: a row's parts are read back by the self-check, and "the first TextBlock
        // in the grid" is a description of where a label sits, not of what it is — the same reason the provider
        // groups carry role tags.
        var text = new TextBlock
        {
            Name = "MenuRowTitle",
            Text = title,
            FontSize = 13,
            FontWeight = FontWeight.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(hasGlyph ? (iconSize <= 12 ? 8 : 10) : 0, 0, 0, 0),
        };
        Grid.SetColumn(text, 1);
        header.Children.Add(text);

        // A badge is a count of what the row would show, so it sits where the eye looks for a number and the tick
        // keeps the column it has always had. A row that opens a submenu gets the chevron instead: it is not an
        // answer to this question, it is another question.
        if (badge is { Length: > 0 })
        {
            var count = new TextBlock
            {
                Name = "MenuRowBadge",
                Text = badge,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0),
            };
            count.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextSecondary"));
            Grid.SetColumn(count, 2);
            header.Children.Add(count);
        }

        if (chevron)
        {
            var arrow = HubActionIcon.Create("Hub.Icon.ChevronRight", 12, 1.7);
            arrow.Name = "MenuRowChevron";
            arrow.VerticalAlignment = VerticalAlignment.Center;
            arrow.Margin = new Thickness(12, 0, 0, 0);
            Grid.SetColumn(arrow, 2);
            header.Children.Add(arrow);
        }

        var tick = Tick(current);
        tick.HorizontalAlignment = HorizontalAlignment.Right;
        tick.Margin = new Thickness(12, 0, 0, 0);
        Grid.SetColumn(tick, 3);
        header.Children.Add(tick);
        return header;
    }

    internal static Avalonia.Controls.Shapes.Path Tick(bool current)
    {
        // Match Hub.Icon.MenuTick's 16:11 aspect ratio (~7.6 DIP tall) so Stretch.Uniform leaves no bottom slack
        // that would push the checkmark above vertical center.
        var tick = HubActionIcon.Create("Hub.Icon.MenuTick", size: 11, strokeThickness: 1.5, height: 8);
        tick.Name = "MenuRowTick";
        tick.VerticalAlignment = VerticalAlignment.Center;
        tick.IsVisible = current;
        return tick;
    }
}
