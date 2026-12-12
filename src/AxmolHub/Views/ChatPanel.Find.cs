using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AxmolHub.Core;

namespace AxmolHub;

public partial class ChatPanel
{
    private WeakReference<Control>? _findReturnFocus;
    private CancellationTokenSource? _findWork;
    private enum FindField { Body, Thought, Arguments, Output }
    private sealed record FindPart(long Key, FindField Field, string Text);
    private readonly record struct FindHit(FindPart Part, int Start, int Length);
    private readonly record struct FindOptions(string Query, bool MatchCase, bool Word, bool Regex);
    private List<FindHit> _hits = [];
    private int _currentHit = -1;
    private ChatTurn[] _findTurns = [];
    private bool _findThinking;
    private bool _findLiveDirty;
    private string? _findLanguage;

    private void InitializeFind()
    {
        FindMarks.Child = new FindLayer(this);
        ChatFindClose.Click += (_, _) => CloseFind();
        ChatFindPrevious.Click += (_, _) => MoveFind(-1);
        ChatFindNext.Click += (_, _) => MoveFind(1);
        ChatFindBox.TextChanged += (_, _) => StartFind();
        ChatFindCase.IsCheckedChanged += (_, _) => StartFind();
        ChatFindWord.IsCheckedChanged += (_, _) => StartFind();
        ChatFindRegex.IsCheckedChanged += (_, _) => StartFind();
        ResetFind();
    }

    private void ResetFind(bool keepStatusSpace = false)
    {
        _findWork?.Cancel();
        _findWork = null;
        _findTurns = [];
        _findLiveDirty = false;
        _hits = [];
        _findRows.Clear();
        _findRanges.Clear();
        _currentHit = -1;
        UpdateFindStatus(keepStatusSpace && ChatFindStatus.IsVisible ? "…" : null);
    }

    private void UpdateFindStatus(string? message)
    {
        FindMarks.IsVisible = ChatFindPrevious.IsEnabled = ChatFindNext.IsEnabled = _hits.Count > 0;
        UpdateFindMarks(changed: true);
        ChatFindStatus.Text = _hits.Count > 0
            ? string.Format(HubStrings.Get("ChatFindCount"), _currentHit + 1, _hits.Count)
            : message;
        ChatFindStatus.IsVisible = ChatFindStatus.Text is { Length: > 0 };
    }

    private void MoveFind(int direction)
    {
        if (_hits.Count == 0) return;
        _currentHit = (_currentHit + direction + _hits.Count) % _hits.Count;
        UpdateFindStatus(null);
        RevealHit(_hits[_currentHit]);
    }

    private void RevealHit(FindHit hit)
    {
        if (_renderedConversationId is not { } session) return;
        VirtualTranscriptItem? target;
        if (hit.Part.Key == 0) target = _transcriptItems.FirstOrDefault(item => item.Kind == "live");
        else
        {
            if (_projection?.TryResolve(hit.Part.Key, out var index) != true) return;
            var group = _transcriptItems.FirstOrDefault(item => item.GroupTurns?.Any(slot => slot.Index == index) == true);
            if (group?.GroupKey is { } key && !IsFoldOpen(_expandedGroups, session, key))
            {
                RememberFold(_expandedGroups, session, key, true);
                RenderMessages();
            }
            target = _transcriptItems.FirstOrDefault(item => item.Key.Occurrence == hit.Part.Key && item.Kind != "group");
        }
        if (target is null) return;
        // Settle the status line and any opened group before issuing a jump. Otherwise a resize
        // restores the previous viewport anchor after the jump has already landed.
        MessageFlow.UpdateLayout();
        JumpToRow(target, hit);
    }

    private void RefreshTranscriptFind(Conversation? conversation)
    {
        if (!ChatFindBar.IsVisible || string.IsNullOrEmpty(ChatFindBox.Text)) return;
        if (conversation is null || _findThinking != _chat.ShowThinking || HubStrings.Language != _findLanguage
            || !_findTurns.SequenceEqual(conversation.Messages, ReferenceEqualityComparer.Instance))
            StartFind(refresh: true);
    }

    private void RefreshLiveFind()
    {
        if (!ChatFindBar.IsVisible || string.IsNullOrEmpty(ChatFindBox.Text)) return;
        // Coalesce deltas without starving a search during uninterrupted streaming.
        if (_findWork is not null) _findLiveDirty = true;
        else StartFind(refresh: true, liveOnly: true);
    }

    private async void StartFind(bool refresh = false, bool liveOnly = false)
    {
        if (!ChatFindBar.IsVisible) return;
        if (refresh) _findWork?.Cancel();
        else ResetFind(keepStatusSpace: !string.IsNullOrEmpty(ChatFindBox.Text));
        if (ChatFindBox.Text is not { Length: > 0 } query) return;
        var options = new FindOptions(query, ChatFindCase.IsChecked == true,
            ChatFindWord.IsChecked == true, ChatFindRegex.IsChecked == true);
        using var work = _findWork = new CancellationTokenSource();
        var token = work.Token;
        try
        {
            // Freeze references only. Neither the mutable message list nor Avalonia controls cross threads.
            var snapshot = liveOnly ? null : _virtualSnapshot;
            if (!liveOnly) _findTurns = _projection?.SnapshotTurns() ?? [];
            var turns = liveOnly ? [] : _findTurns;
            var thinking = _findThinking = _chat.ShowThinking;
            _findLanguage = HubStrings.Language;
            await Task.Delay(liveOnly ? 250 : 120, token);
            _findLiveDirty = false;
            var body = _live?.PaintedText;
            var thought = thinking && _live?.Thought.Shell.IsVisible == true ? _live.Thought.Text.Text : null;
            List<FindHit> hits;
            try
            {
                hits = await Task.Run(() => SearchTranscript(options, snapshot, turns, thinking, token, body, thought), token);
            }
            catch (Exception ex) when (ex is RegexParseException or RegexMatchTimeoutException)
            {
                if (token.IsCancellationRequested) return;
                ResetFind();
                UpdateFindStatus(HubStrings.Get(ex is RegexMatchTimeoutException ? "ChatFindTimeout" : "ChatFindInvalid"));
                return;
            }
            if (token.IsCancellationRequested) return;
            var previous = _currentHit < 0 ? default : _hits[_currentHit];
            if (liveOnly)
            {
                _findRows.Remove("live");
                if (_findRanges.Remove(0, out var tail)) _hits.RemoveRange(tail.Start, tail.End - tail.Start);
                if (hits.Count > 0) _findRanges[0] = (_hits.Count, _hits.Count + hits.Count);
                _hits.AddRange(hits);
            }
            else
            {
                _hits = hits;
                IndexFindRanges();
            }
            if (_hits.Count == 0)
            {
                _currentHit = -1;
                UpdateFindStatus(HubStrings.Get("ChatFindNone"));
            }
            else if (!refresh || previous.Part is null) MoveFind(1);
            else
            {
                if (_findRanges.TryGetValue(previous.Part.Key, out var range))
                {
                    var index = _hits.FindIndex(range.Start, range.End - range.Start,
                        hit => hit.Part.Field == previous.Part.Field && hit.Start == previous.Start);
                    if (index >= 0) _currentHit = index;
                }
                _currentHit = Math.Min(_currentHit, _hits.Count - 1);
                UpdateFindStatus(null);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (_findWork == work)
            {
                _findWork = null;
                if (_findLiveDirty) RefreshLiveFind();
            }
        }
    }

    private static List<FindHit> SearchTranscript(FindOptions options, TranscriptSnapshot? snapshot,
        ChatTurn[] turns, bool thinking, CancellationToken token, string? liveText, string? liveThought)
    {
        var pattern = options.Regex ? options.Query : Regex.Escape(options.Query);
        if (options.Word) pattern = @"(?<!\w)(?:" + pattern + @")(?!\w)";
        var regex = new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.Multiline
            | (options.MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase), TimeSpan.FromMilliseconds(200));
        var hits = new List<FindHit>();
        void Search(long key, FindField field, string? text)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(text)) return;
            var part = new FindPart(key, field, text);
            foreach (var match in regex.EnumerateMatches(text))
            {
                token.ThrowIfCancellationRequested();
                if (match.Length > 0) hits.Add(new(part, match.Index, match.Length));
            }
        }
        void Message(long key, ChatTurn turn, bool markdown)
        {
            if (turn.PlanApprovalState is { Length: > 0 }) return;
            if (thinking && turn.Role == ChatRoles.Assistant) Search(key, FindField.Thought, turn.Reasoning);
            Search(key, FindField.Body, markdown && !IsLiteralTranscriptProse(turn.Text)
                ? MarkdownMessageRenderer.ReadingText(turn.Text) : turn.Text);
        }

        // The projection retains even the children of a closed group. Use its occurrence keys, never
        // the virtualized controls or the truncated, one-result-per-session global search index.
        var visible = turns.Where(turn => turn.Role != ChatRoles.System).ToArray();
        foreach (var entry in snapshot?.Entries ?? [])
        {
            token.ThrowIfCancellationRequested();
            switch (entry)
            {
                case TranscriptMessage message:
                    Message(message.TurnKey, turns[message.SourceIndex], message.Markdown);
                    break;
                case TranscriptNotice notice:
                    Search(notice.TurnKey, FindField.Body, turns[notice.SourceIndex].Text);
                    break;
                case TranscriptActivity activity:
                    var children = activity.Piece.Children;
                    if (children.Count == 0) break;
                    var piece = activity.Piece;
                    var calls = ActivityCalls(new ArraySegment<ChatTurn>(visible, piece.FirstVisible, piece.EndVisible - piece.FirstVisible));
                    foreach (var row in children)
                    {
                        var turn = turns[row.SourceIndex];
                        if (row.Kind == TranscriptRowKind.ToolExchange)
                        {
                            var call = calls.GetValueOrDefault(turn.ToolCallId!);
                            Search(row.TurnKey, FindField.Arguments, PatchText.ForCall(call) is { } patch
                                ? string.Join('\n', patch.Sections.Select(section => section.Path + "\n" + string.Join('\n', section.Lines)))
                                : FormatToolArguments(call));
                            Search(row.TurnKey, FindField.Output, FormatToolResult(turn));
                        }
                        else if (row.Kind == TranscriptRowKind.Thought)
                        {
                            if (thinking) Search(row.TurnKey, FindField.Thought, turn.Reasoning);
                        }
                        else Message(row.TurnKey, turn, row.Markdown);
                    }
                    break;
            }
        }
        Search(0, FindField.Thought, liveThought);
        if (!string.IsNullOrEmpty(liveText)) Search(0, FindField.Body, MarkdownMessageRenderer.ReadingText(liveText));
        return hits;
    }

    internal void OpenFind()
    {
        if (!ChatFindBar.IsVisible)
        {
            if (IsKeyboardFocusWithin && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Control previous)
                _findReturnFocus = new(previous);
            ChatFindBar.IsVisible = true;
        }
        // Let a sidebar flyout finish restoring its own focus first.
        Dispatcher.UIThread.Post(() =>
        {
            if (!ChatFindBar.IsEffectivelyVisible) return;
            ChatFindBox.Focus();
            ChatFindBox.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void CloseFind(bool restoreFocus = true)
    {
        ChatFindBar.IsVisible = false;
        ChatFindBox.Text = "";
        ResetFind();
        if (restoreFocus)
        {
            if (_findReturnFocus is null || !_findReturnFocus.TryGetTarget(out var previous)
                || !previous.IsEffectivelyVisible || !previous.Focus()) InputBox.Focus();
        }
        _findReturnFocus = null;
    }

    private bool HandleFindKey(KeyEventArgs e)
    {
        if (!ChatFindBar.IsVisible || e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift)
            || (e.Source as Control)?.FindAncestorOfType<AvaloniaEdit.TextEditor>(includeSelf: true) is not null) return false;
        if (e.Key == Key.Escape && (ChatFindBar.IsKeyboardFocusWithin || !DecisionHost.IsKeyboardFocusWithin
            && _activeInlineEdit?.Row.IsKeyboardFocusWithin != true))
            CloseFind();
        else if (e.Key == Key.F3 || e.Key == Key.Enter && ChatFindBox.IsKeyboardFocusWithin)
        {
            MoveFind(e.KeyModifiers == KeyModifiers.Shift ? -1 : 1);
        }
        else return false;
        e.Handled = true;
        return true;
    }
}
