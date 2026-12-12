using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using ColorTextBlock.Avalonia;

namespace AxmolHub;

public partial class ChatPanel
{
    // Results are already in reading order. Keep only their per-row ranges, never a reference to a
    // recycled control. The overlay follows layout (including inner scrollers) without selecting text.
    private readonly Dictionary<long, (int Start, int End)> _findRanges = [];

    private void IndexFindRanges()
    {
        _findRanges.Clear();
        for (var start = 0; start < _hits.Count;)
        {
            var key = _hits[start].Part.Key;
            var end = start + 1;
            while (end < _hits.Count && _hits[end].Part.Key == key) end++;
            _findRanges[key] = (start, end);
            start = end;
        }
    }

    private sealed class FindLayer(ChatPanel owner) : Control
    {
        public override void Render(DrawingContext context)
        {
            if (owner._currentHit < 0 || this.FindResource(ActualThemeVariant, "Hub.WarningText") is not IBrush brush) return;
            foreach (var (item, host) in owner._realizedTranscript.Values)
            {
                if (item.Kind == "group" || item.Special is not null && item.Kind != "live"
                    || !owner._findRanges.TryGetValue(item.Key.Occurrence, out var range)) continue;
                for (var i = range.Start; i < range.End;)
                {
                    var part = owner._hits[i].Part;
                    var end = i + 1;
                    while (end < range.End && ReferenceEquals(owner._hits[end].Part, part)) end++;
                    foreach (var block in FindBlocks(host, part))
                    {
                        while (i < end && owner._hits[i].Start + owner._hits[i].Length <= block.Start) i++;
                        if (i == end) break;
                        if (owner._hits[i].Start >= block.Start + block.Length
                            || block.Control.TranslatePoint(default, this) is not { } origin) continue;
                        var clip = new Rect(Bounds.Size).Intersect(new Rect(origin, block.Control.Bounds.Size));
                        foreach (var parent in block.Control.GetVisualAncestors())
                        {
                            if (parent == owner.MessageScroller) break;
                            if (parent.ClipToBounds && parent.TranslatePoint(default, this) is { } corner)
                                clip = clip.Intersect(new Rect(corner, parent.Bounds.Size));
                        }
                        if (clip.Width <= 0 || clip.Height <= 0) continue;
                        using var clipped = context.PushClip(clip);
                        for (var at = i; at < end && owner._hits[at].Start < block.Start + block.Length; at++)
                        {
                            using var opacity = context.PushOpacity(at == owner._currentHit ? 0.58 : 0.24);
                            foreach (var rect in MatchRects(block, owner._hits[at]))
                            {
                                var bounds = rect.Translate(new Vector(origin.X, origin.Y));
                                if (!clip.Intersects(bounds)) continue;
                                context.DrawRectangle(brush, null, bounds, 2, 2);
                            }
                        }
                    }
                    i = end;
                }
            }
        }
    }

    private readonly record struct FindBlock(Control Control, int Start, int Length, int Local = 0);

    // Match the rendered runs to the reading text in document order. Markdown decoration, link
    // targets and fence markers are not text on screen; code editors contribute their document once.
    private static IEnumerable<FindBlock> FindBlocks(StackPanel host, FindPart part)
    {
        var offset = 0;
        foreach (var visual in host.GetVisualDescendants())
        {
            if (visual is not Control { IsEffectivelyVisible: true } control) continue;
            var text = (part.Field, control) switch
            {
                (FindField.Thought, TextBlock t) when t.Classes.Contains("turn-reasoning") => t.Text,
                (FindField.Body, CTextBlock t) => t.Text,
                (FindField.Body, TextEditor editor) => editor.Text,
                (FindField.Body, TextBlock t) when t.Classes.Contains("turn-text") || t.Classes.Contains("CodeBlock")
                    || t.Parent is Grid grid && grid.Classes.Contains("notice") => t.Text,
                (FindField.Output or FindField.Arguments, TextBlock t) when t.Classes.Contains("activity-detail-body")
                    && (t.FindAncestorOfType<ScrollViewer>()?.Classes.Contains("tool-output") == true) == (part.Field == FindField.Output) => t.Text,
                (FindField.Arguments, TextBlock t) when t.Classes.Contains("inspector-diff-line")
                    || t.Classes.Contains("activity-detail-label") => t.Text,
                _ => null,
            };
            if (string.IsNullOrEmpty(text)) continue;
            var content = text.TrimEnd('\r', '\n');
            if (content.Length == 0) continue;
            var at = part.Text.IndexOf(content, offset, StringComparison.Ordinal);
            if (at >= 0)
            {
                yield return new(control, at, content.Length);
                offset = at + content.Length;
            }
            else if (control is CTextBlock)
            {
                // Soft line breaks and list prefixes may be laid out differently by the two Markdown
                // engines. Align individual words in this case, keeping each block's local offsets.
                foreach (Match word in Regex.Matches(content, @"\S+"))
                {
                    at = part.Text.IndexOf(word.Value, offset, StringComparison.Ordinal);
                    if (at < 0) continue;
                    yield return new(control, at, word.Length, word.Index);
                    offset = at + word.Length;
                }
            }
            if (offset >= part.Text.Length) yield break;
        }
    }

    private static IEnumerable<Rect> MatchRects(FindBlock block, FindHit hit)
    {
        var start = Math.Max(0, hit.Start - block.Start);
        var end = Math.Min(block.Length, hit.Start + hit.Length - block.Start);
        if (start >= end) yield break;
        switch (block.Control)
        {
            case TextBlock text:
                foreach (var rect in text.TextLayout.HitTestTextRange(start, end - start))
                    yield return rect.Translate(new Vector(text.Padding.Left, text.Padding.Top));
                break;
            case CTextBlock markdown:
                foreach (var rect in MarkdownSelection.MatchBounds(markdown, block.Local + start, block.Local + end)) yield return rect;
                break;
            case TextEditor editor:
                var view = editor.TextArea.TextView;
                if (view.VisualLinesValid && view.TranslatePoint(default, editor) is { } origin)
                    foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(view, new SimpleSegment(start, end - start)))
                        yield return rect.Translate(new Vector(origin.X, origin.Y));
                break;
        }
    }

    private double? RevealMatchInRow(StackPanel host, FindHit hit)
    {
        if (hit.Part.Field != FindField.Body && host.GetVisualDescendants().OfType<ToggleButton>()
            .FirstOrDefault(button => button.Classes.Contains("activity-row-toggle")) is { IsChecked: not true } toggle)
        {
            toggle.IsChecked = true;
            MessageFlow.UpdateLayout();
        }
        foreach (var block in FindBlocks(host, hit.Part))
        {
            if (block.Start + block.Length <= hit.Start || block.Start >= hit.Start + hit.Length) continue;
            if (block.Control is TextEditor editor)
            {
                var location = editor.Document.GetLocation(Math.Max(0, hit.Start - block.Start));
                editor.ScrollTo(location.Line, location.Column);
                editor.UpdateLayout();
            }
            var rect = MatchRects(block, hit).FirstOrDefault();
            if (rect.Height <= 0) continue;
            // Tool output, reasoning and wide code/table blocks can scroll independently of the transcript.
            foreach (var scroll in block.Control.GetVisualAncestors().OfType<ScrollViewer>())
            {
                if (scroll == MessageScroller) break;
                if (block.Control.TranslatePoint(rect.TopLeft, scroll) is not { } p) continue;
                var x = p.X < 0 || p.X + rect.Width > scroll.Viewport.Width ? p.X - 12 : 0;
                var y = p.Y < 0 || p.Y + rect.Height > scroll.Viewport.Height ? p.Y - 24 : 0;
                if (x == 0 && y == 0) continue;
                scroll.Offset += new Vector(x, y);
                scroll.UpdateLayout();
            }
            return block.Control.TranslatePoint(rect.TopLeft, MessageScroller)?.Y;
        }
        return null;
    }
}
