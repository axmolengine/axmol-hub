using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace AxmolHub;

/// <summary>The small outline glyph shared by inspector and message actions.</summary>
internal static class HubActionIcon
{
    /// <summary>A close glyph authored in a fixed square, not stretched from the 24-unit toolbar geometry.
    /// The surrounding target stays easy to hit while the ink remains a quiet, centered cross.</summary>
    internal static Avalonia.Controls.Control Close(double size = 8, double thickness = 1.2)
    {
        var far = size - 1;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Avalonia.Point(1, 1), false);
            ctx.LineTo(new Avalonia.Point(far, far));
            ctx.EndFigure(false);
            ctx.BeginFigure(new Avalonia.Point(far, 1), false);
            ctx.LineTo(new Avalonia.Point(1, far));
            ctx.EndFigure(false);
        }

        var path = new Path
        {
            Data = geometry,
            StrokeThickness = thickness,
            StrokeLineCap = PenLineCap.Round,
            IsHitTestVisible = false,
            Tag = "Hub.Icon.Close",
        };
        path.Bind(Path.StrokeProperty, new DynamicResourceExtension("Hub.TextSecondary"));
        var square = new Avalonia.Controls.Canvas { Width = size, Height = size, IsHitTestVisible = false };
        square.Children.Add(path);
        return square;
    }

    /// <summary>A 1:1 horizontal bar backed by <c>Hub.Icon.Minus</c> with <see cref="Stretch.None"/>.</summary>
    internal static Path Minus(double thickness = 1.1)
        => Create("Hub.Icon.Minus", size: 12, strokeThickness: thickness, stretch: Stretch.None);

    internal static Avalonia.Controls.Control Unsaved()
    {
        var dot = new Avalonia.Controls.Shapes.Ellipse
        {
            Width = 6, Height = 6, IsHitTestVisible = false, Tag = "Hub.Icon.Unsaved",
        };
        dot.Bind(Avalonia.Controls.Shapes.Shape.FillProperty, new DynamicResourceExtension("Hub.TextSecondary"));
        return dot;
    }

    internal static Avalonia.Controls.Control More()
    {
        var square = new Avalonia.Controls.Canvas { Width = 14, Height = 14, IsHitTestVisible = false };
        foreach (var left in new[] { 1.0, 6.0, 11.0 })
        {
            var dot = new Avalonia.Controls.Shapes.Ellipse { Width = 2, Height = 2 };
            dot.Bind(Avalonia.Controls.Shapes.Shape.FillProperty, new DynamicResourceExtension("Hub.TextSecondary"));
            Avalonia.Controls.Canvas.SetLeft(dot, left);
            Avalonia.Controls.Canvas.SetTop(dot, 6);
            square.Children.Add(dot);
        }
        return square;
    }

    internal static Path Refresh(double size = 13, double strokeThickness = 1.1)
    {
        var icon = Create("Hub.Icon.Refresh", size, strokeThickness);
        icon.RenderTransformOrigin = Avalonia.RelativePoint.Center;
        icon.RenderTransform = new RotateTransform();
        return icon;
    }

    internal static Path Create(
        string? geometryKey,
        double size = 13,
        double strokeThickness = 1.1,
        string? strokeKey = "Hub.TextSecondary",
        double? height = null,
        bool hitTestVisible = false,
        Stretch stretch = Stretch.Uniform)
    {
        var icon = new Path
        {
            Width = size,
            Height = height ?? size,
            Stretch = stretch,
            Fill = Brushes.Transparent,
            StrokeThickness = strokeThickness,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            IsHitTestVisible = hitTestVisible,
            // The key is on the icon, not only in the binding: a DynamicResource resolves once the icon has a
            // resource host, and a pane a check built without a tree reads Data as null. Carrying the key here
            // lets an assertion say which glyph a button asked for without standing up the app's dictionaries.
            Tag = geometryKey,
        };
        if (geometryKey is not null)
        {
            if (Avalonia.Application.Current?.TryGetResource(geometryKey, null, out var resource) == true
                && resource is Geometry geometry)
            {
                icon.Data = geometry;
                if (stretch == Stretch.Uniform && height is null)
                    FitBounds(icon, geometry, size, strokeThickness);
            }
            else
                icon.Bind(Path.DataProperty, new DynamicResourceExtension(geometryKey));
        }
        if (strokeKey is not null)
            icon.Bind(Path.StrokeProperty, new DynamicResourceExtension(strokeKey));
        return icon;
    }

    /// <summary>
    /// Avalonia's Path with Stretch.Uniform top-left aligns non-square geometries inside a square box.
    /// Fit the shorter axis to match the glyph's aspect ratio so buttons and menus center the actual ink
    /// without leaving slack on the right or bottom.
    /// </summary>
    internal static void FitBounds(Path icon, Geometry? geometry, double size, double? strokeThickness = null)
    {
        icon.Width = size;
        icon.Height = size;
        if (geometry?.Bounds is not { Width: > 0, Height: > 0 } bounds) return;
        var stroke = strokeThickness ?? icon.StrokeThickness;
        if (bounds.Width > bounds.Height)
        {
            icon.Height = (size - stroke) * (bounds.Height / bounds.Width) + stroke;
            icon.UseLayoutRounding = false;
        }
        else if (bounds.Height > bounds.Width)
        {
            icon.Width = (size - stroke) * (bounds.Width / bounds.Height) + stroke;
            icon.UseLayoutRounding = false;
        }
    }

    internal static Avalonia.Controls.Viewbox FromPathData(
        string pathData,
        double size = 12,
        double strokeThickness = 1.2,
        string strokeKey = "Hub.TextSecondary")
    {
        var path = new Path
        {
            Data = Geometry.Parse(pathData),
            StrokeThickness = strokeThickness,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
        };
        path.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, new DynamicResourceExtension(strokeKey));
        return new Avalonia.Controls.Viewbox { Width = size, Height = size, Child = path };
    }

    internal static void AttachCopyFeedback(
        Avalonia.Controls.Button button,
        Path? icon,
        Func<Task<bool>> copyAsync,
        string copyKey = "Hub.Icon.Copy",
        string successKey = "Hub.Icon.CopySuccess")
    {
        var version = 0;
        Geometry? originalGeometry = null;
        button.Click += async (_, _) =>
        {
            if (!await copyAsync()) return;
            var target = icon ?? Avalonia.VisualTree.VisualExtensions
                .GetVisualDescendants(button)
                .OfType<Path>()
                .FirstOrDefault();
            if (target is null) return;
            originalGeometry ??= target.Data;
            var current = ++version;
            if (Avalonia.Application.Current?.TryGetResource(successKey, null, out var success) == true
                && success is Geometry successGeometry)
                target.Data = successGeometry;
            Avalonia.Threading.DispatcherTimer.RunOnce(() =>
            {
                if (version != current) return;
                if (icon is null)
                {
                    if (originalGeometry is not null) target.Data = originalGeometry;
                }
                else if (Avalonia.Application.Current?.TryGetResource(copyKey, null, out var original) == true
                         && original is Geometry fallback)
                {
                    target.Data = fallback;
                }
            }, TimeSpan.FromSeconds(1.2));
        };
    }
}
