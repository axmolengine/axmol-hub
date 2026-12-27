using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>
/// Lightweight custom-drawn commit graph cell rendered directly via <see cref="DrawingContext"/>
/// so virtualized commit lists avoid nested shape controls and layout churn.
/// </summary>
internal sealed class GitGraphCell : Control
{
    internal const double RowHeight = 48.0;
    private const double LaneWidth = 12.0;
    private const double HorizontalPad = 8.0;
    private const double LineThickness = 1.6;
    private const int PaletteSize = 6;

    public static readonly StyledProperty<GitGraphRow?> RowProperty =
        AvaloniaProperty.Register<GitGraphCell, GitGraphRow?>(nameof(Row));

    static GitGraphCell()
    {
        AffectsRender<GitGraphCell>(RowProperty);
        AffectsMeasure<GitGraphCell>(RowProperty);
    }

    private ListBoxItem? _hostItem;

    public GitGraphCell() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _hostItem = this.FindAncestorOfType<ListBoxItem>();
        if (_hostItem is not null) _hostItem.PropertyChanged += OnHostPropertyChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_hostItem is not null) _hostItem.PropertyChanged -= OnHostPropertyChanged;
        _hostItem = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnHostPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ListBoxItem.IsSelectedProperty) InvalidateVisual();
    }

    public GitGraphRow? Row
    {
        get => GetValue(RowProperty);
        set => SetValue(RowProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
        => new(HorizontalPad * 2 + Math.Max(1, Row?.LaneCount ?? 1) * LaneWidth, RowHeight);

    public override void Render(DrawingContext context)
    {
        if (Row is not { } row) return;
        var height = Bounds.Height > 0 ? Bounds.Height : RowHeight;
        var midY = height * 0.5;
        var pens = new Pen?[PaletteSize];
        Pen GetPen(int colorIndex)
        {
            var slot = ((colorIndex % PaletteSize) + PaletteSize) % PaletteSize;
            return pens[slot] ??= new Pen(ResolveBrush("Hub.GitGraphLane" + slot) ?? Brushes.CornflowerBlue,
                LineThickness, lineCap: PenLineCap.Round);
        }

        foreach (var rail in row.PassThrough)
        {
            var x = LaneX(rail.Lane);
            context.DrawLine(GetPen(rail.ColorIndex), new(x, 0), new(x, height));
        }
        foreach (var edge in row.Incoming) DrawEdge(context, GetPen(edge.ColorIndex), edge.FromLane, edge.ToLane, 0, midY);
        foreach (var edge in row.Outgoing) DrawEdge(context, GetPen(edge.ColorIndex), edge.FromLane, edge.ToLane, midY, height);

        var selected = _hostItem?.IsSelected == true;
        var nodeBg = ResolveBrush(selected ? "Hub.SurfaceSelected" : "Hub.SurfaceChrome") ?? Brushes.Transparent;
        var nodeBrush = GetPen(row.CommitColorIndex).Brush!;
        var center = new Point(LaneX(row.CommitLane), midY);
        if (row.IsHead)
        {
            context.DrawEllipse(nodeBg, new Pen(nodeBrush, 1.8), center, 4.2, 4.2);
        }
        else if (row.IsMerge)
        {
            context.DrawEllipse(nodeBg, new Pen(nodeBrush, 1.5), center, 4.0, 4.0);
            context.DrawEllipse(nodeBrush, null, center, 1.6, 1.6);
        }
        else
        {
            context.DrawEllipse(nodeBrush, null, center, 3.4, 3.4);
        }
    }

    private static double LaneX(int lane) => HorizontalPad + lane * LaneWidth + LaneWidth * 0.5;

    private static void DrawEdge(DrawingContext context, Pen pen, int fromLane, int toLane, double y0, double y1)
    {
        var x1 = LaneX(fromLane);
        var x2 = LaneX(toLane);
        if (fromLane == toLane)
        {
            context.DrawLine(pen, new(x1, y0), new(x2, y1));
            return;
        }
        var dy = y1 - y0;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new(x1, y0), isFilled: false);
            ctx.CubicBezierTo(new(x1, y0 + dy * 0.55), new(x2, y0 + dy * 0.45), new(x2, y1));
            ctx.EndFigure(isClosed: false);
        }
        context.DrawGeometry(null, pen, geometry);
    }

    private IBrush? ResolveBrush(string key)
        => Application.Current?.TryGetResource(key, ActualThemeVariant, out var value) == true && value is IBrush brush ? brush : null;
}
