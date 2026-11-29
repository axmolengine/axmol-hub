using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;
using Markdown.Avalonia;

namespace AxmolHub;

internal static partial class MarkdownMessageRenderer
{
    private static bool InstallTableScrollViewers(MarkdownScrollViewer viewer)
    {
        var foundTable = false;
        foreach (var border in viewer.GetVisualDescendants().OfType<Border>().ToArray())
        {
            if (!border.Classes.Contains("Table")) continue;
            if (border.Child is WrappingTableScrollViewer) { foundTable = true; continue; }
            if (border.Child is not Grid table || !table.Classes.Contains("Table")) continue;

            border.Child = null;
            border.Child = new WrappingTableScrollViewer(table);
            foundTable = true;
        }

        return foundTable;
    }

    private sealed class WrappingTableScrollViewer : ScrollViewer
    {
        private const double MinimumColumnWidth = 112;
        private const double MaximumLabelWidth = 240;
        private readonly Grid _table;
        private readonly Control[] _labels;

        protected override Type StyleKeyOverride => typeof(ScrollViewer);

        internal WrappingTableScrollViewer(Grid table)
        {
            _table = table;
            foreach (var row in table.RowDefinitions) row.Height = GridLength.Auto;
            _labels = table.ColumnDefinitions.Count == 2
                ? table.Children.Where(cell => Grid.GetColumn(cell) == 0 && Grid.GetColumnSpan(cell) == 1).ToArray()
                : [];
            if (_labels.Length > 0) table.ColumnDefinitions[0].Width = GridLength.Auto;

            Classes.Add("markdown-table-scroll");
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            Background = Brushes.Transparent;
            Content = table;
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            // A horizontally scrolling presenter measures its child at infinity. Use the viewport width
            // to wrap cells, expanding the table only if there is too little room for useful columns.
            var minimum = _table.ColumnDefinitions.Count * MinimumColumnWidth;
            var viewport = double.IsFinite(availableSize.Width) ? availableSize.Width : Math.Max(minimum, 480);
            var width = Math.Max(viewport, minimum);
            var needsScroll = width > viewport;
            HorizontalScrollBarVisibility = needsScroll ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            _table.Width = width;
            // Hub's horizontal bar overlays the content: reserve its track below the last row.
            _table.Margin = new Thickness(0, 0, 0, needsScroll ? HubMetrics.ScrollBarThickness : 0);

            // Constrain the cells themselves: Grid still measures an Auto column's children at infinity.
            if (_labels.Length > 0)
            {
                var maxLabelWidth = Math.Min(width * 0.4, MaximumLabelWidth);
                _table.ColumnDefinitions[0].MaxWidth = maxLabelWidth;
                foreach (var label in _labels) label.MaxWidth = maxLabelWidth;
            }

            return base.MeasureOverride(availableSize);
        }
    }
}
