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
    // Ranges cover the whole transcript. Only realized matching rows own geometry, in block-local
    // coordinates so that scrolling and changing the current hit don't remeasure the text.
    private readonly Dictionary<long, (int Start, int End)> _findRanges = [];
    private readonly Dictionary<TranscriptItemKey, FindRow> _findRows = [];

    private void IndexFindRanges()
    {
        _findRows.Clear();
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

    private sealed record FindRow(StackPanel Host, Size Size, List<FindBand> Bands);

    private sealed class FindBand(FindBlock block, int first, int end)
    {
        private (Size Size, Vector Scroll, bool Ready)? _layout;
        public Point Origin { get; private set; }
        public Rect Clip { get; private set; }
        public FindBlock Block => block;
        public bool Contains(int index, FindHit hit) => index >= first && index < end && hit.Start < block.Start + block.Length;
        public readonly List<(int Index, Rect Bounds)> Marks = [];

        public bool Update(ChatPanel owner)
        {
            var control = block.Control;
            var view = (control as TextEditor)?.TextArea.TextView;
            var layout = (control.Bounds.Size, view?.ScrollOffset ?? default, view?.VisualLinesValid ?? true);
            var origin = control.IsEffectivelyVisible ? control.TranslatePoint(default, owner.FindMarks) : null;
            if (origin is null)
            {
                var visible = Clip != default;
                Clip = default;
                _layout = null;
                return visible;
            }
            if (_layout == layout && Origin == origin.Value) return false;
            Origin = origin.Value;
            Clip = new Rect(Origin, control.Bounds.Size);
            foreach (var parent in control.GetVisualAncestors())
            {
                if (parent == owner.MessageScroller) break;
                if (parent.ClipToBounds && parent.TranslatePoint(default, owner.FindMarks) is { } corner)
                    Clip = Clip.Intersect(new Rect(corner, parent.Bounds.Size));
            }
            if (_layout == layout) return true;
            _layout = layout;
            Marks.Clear();
            for (var at = first; at < end && owner._hits[at].Start < block.Start + block.Length; at++)
                foreach (var rect in MatchRects(block, owner._hits[at])) Marks.Add((at, rect));
            return true;
        }
    }

    private FindRow MapFindRow(StackPanel host, (int Start, int End) range)
    {
        var bands = new List<FindBand>();
        for (var i = range.Start; i < range.End;)
        {
            var part = _hits[i].Part;
            var end = i + 1;
            while (end < range.End && ReferenceEquals(_hits[end].Part, part)) end++;
            foreach (var block in FindBlocks(host, part))
            {
                while (i < end && _hits[i].Start + _hits[i].Length <= block.Start) i++;
                if (i == end) break;
                if (_hits[i].Start < block.Start + block.Length) bands.Add(new(block, i, end));
            }
            i = end;
        }
        return new(host, host.Bounds.Size, bands);
    }

    private void UpdateFindMarks(bool changed = false)
    {
        if (!FindMarks.IsEffectivelyVisible) return;
        foreach (var (item, host) in _realizedTranscript.Values)
        {
            if (item.Kind == "group" || item.Special is not null && item.Kind != "live"
                || !_findRanges.TryGetValue(item.Key.Occurrence, out var range)) continue;
            if (_activeInlineEdit?.OccurrenceKey == item.Key.Occurrence)
            {
                changed |= _findRows.Remove(item.Key);
                continue;
            }
            if (!_findRows.TryGetValue(item.Key, out var row) || row.Host != host || row.Size != host.Bounds.Size)
            {
                _findRows[item.Key] = row = MapFindRow(host, range);
                changed = true;
            }
            foreach (var band in row.Bands) changed |= band.Update(this);
        }
        if (changed) FindMarks.Child?.InvalidateVisual();
    }

    private sealed class FindLayer(ChatPanel owner) : Control
    {
        public override void Render(DrawingContext context)
        {
            if (owner._currentHit < 0 || this.FindResource(ActualThemeVariant, "Hub.WarningText") is not IBrush brush) return;
            foreach (var row in owner._findRows.Values)
            foreach (var band in row.Bands)
            {
                var clip = new Rect(Bounds.Size).Intersect(band.Clip);
                if (clip.Width <= 0 || clip.Height <= 0) continue;
                using var clipped = context.PushClip(clip);
                foreach (var (index, local) in band.Marks)
                {
                    var bounds = local.Translate(new Vector(band.Origin.X, band.Origin.Y));
                    if (!clip.Intersects(bounds)) continue;
                    using var opacity = context.PushOpacity(index == owner._currentHit ? 0.58 : 0.24);
                    context.DrawRectangle(brush, null, bounds, 2, 2);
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

    private double? RevealMatchInRow(TranscriptItemKey key, StackPanel host, FindHit hit)
    {
        if (hit.Part.Field != FindField.Body && host.GetVisualDescendants().OfType<ToggleButton>()
            .FirstOrDefault(button => button.Classes.Contains("activity-row-toggle")) is { IsChecked: not true } toggle)
        {
            toggle.IsChecked = true;
            MessageFlow.UpdateLayout();
        }
        // The jump may have just realized this row or expanded its details. Use the same mapping
        // for scrolling and painting, even when the hit crosses multiple formatted blocks.
        UpdateFindMarks();
        if (!_findRows.TryGetValue(key, out var row)) return null;
        foreach (var band in row.Bands)
        {
            if (!band.Contains(_currentHit, hit)) continue;
            var block = band.Block;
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
