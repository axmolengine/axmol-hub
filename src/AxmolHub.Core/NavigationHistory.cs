namespace AxmolHub.Core;

/// <summary>
/// A navigable shell destination: a top-level page, plus the active conversation and optional editor file/cursor
/// coordinates when on <c>Assistant</c>. Non-assistant pages always normalize conversation and file fields to
/// <c>null</c> so switching workbench pages does not depend on background chat or editor state.
/// </summary>
public readonly record struct NavigationLocation(
    string PageKey,
    string? ConversationId = null,
    bool AllowArchived = false,
    bool AllowWhenPageHidden = false,
    string? FilePath = null,
    int? Line = null,
    int? Column = null)
{
    public const int SignificantLineJumpThreshold = 10;

    public bool IsAssistant => string.Equals(PageKey, "Assistant", StringComparison.Ordinal);
    public bool HasFile => !string.IsNullOrEmpty(FilePath);

    public static NavigationLocation ForPage(
        string pageKey,
        string? conversationId = null,
        bool allowArchived = false,
        bool allowWhenPageHidden = false)
        => string.Equals(pageKey, "Assistant", StringComparison.Ordinal)
            ? new(
                "Assistant",
                string.IsNullOrEmpty(conversationId) ? null : conversationId,
                allowArchived && !string.IsNullOrEmpty(conversationId),
                allowWhenPageHidden,
                null,
                null,
                null)
            : new(pageKey, null, false, allowWhenPageHidden, null, null, null);

    public static NavigationLocation ForFile(
        string? conversationId,
        string filePath,
        int line = 1,
        int column = 1,
        bool allowArchived = false,
        bool allowWhenPageHidden = false)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("File path cannot be empty.", nameof(filePath));

        return new(
            "Assistant",
            string.IsNullOrEmpty(conversationId) ? null : conversationId,
            allowArchived && !string.IsNullOrEmpty(conversationId),
            allowWhenPageHidden,
            filePath,
            Math.Max(1, line),
            Math.Max(1, column));
    }

    public bool SameFileTarget(NavigationLocation other)
        => IsAssistant && other.IsAssistant
           && string.Equals(ConversationId, other.ConversationId, StringComparison.Ordinal)
           && HasFile && other.HasFile
           && PathEquals(FilePath!, other.FilePath!);

    public bool IsNearbyInSameFile(NavigationLocation other, int lineThreshold = SignificantLineJumpThreshold)
        => SameFileTarget(other)
           && Math.Abs((Line ?? 1) - (other.Line ?? 1)) < lineThreshold;

    public bool SameTarget(NavigationLocation other)
    {
        if (!string.Equals(PageKey, other.PageKey, StringComparison.Ordinal)
            || !string.Equals(ConversationId, other.ConversationId, StringComparison.Ordinal))
            return false;

        if (!HasFile && !other.HasFile)
            return true;

        if (!HasFile || !other.HasFile || !PathEquals(FilePath!, other.FilePath!))
            return false;

        return (Line ?? 1) == (other.Line ?? 1) && (Column ?? 1) == (other.Column ?? 1);
    }

    internal bool IsRedundantStepFrom(NavigationLocation current)
    {
        if (SameTarget(current))
            return true;

        // Stepping from a file location to a bare Assistant entry in the exact same conversation changes neither
        // page, conversation, nor editor focus, so skip it to avoid no-op Back/Forward clicks.
        return current.IsAssistant && current.HasFile
               && IsAssistant && !HasFile
               && string.Equals(current.ConversationId, ConversationId, StringComparison.Ordinal);
    }

    private static bool PathEquals(string left, string right)
        => string.Equals(
            left,
            right,
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);
}

/// <summary>
/// Bounded browser-style back/forward stack for shell pages, AI conversations, and editor file/cursor locations.
/// Entries that become invalid (deleted/archived conversations, missing files, or pages hidden by the active
/// navigation view) are skipped dynamically on lookup without mutating surviving history.
/// </summary>
public sealed class NavigationHistory
{
    public const int DefaultMaxEntries = 100;

    private readonly List<NavigationLocation> _entries = [];
    private readonly int _maxEntries;
    private int _index = -1;

    public NavigationHistory(int maxEntries = DefaultMaxEntries)
    {
        if (maxEntries < 2)
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "History capacity must be at least 2.");
        _maxEntries = maxEntries;
    }

    public int Count => _entries.Count;
    public int Index => _index;
    public NavigationLocation? Current => _index >= 0 && _index < _entries.Count ? _entries[_index] : null;

    /// <summary>
    /// Records a newly visited page or conversation destination, truncating any forward branch.
    /// Returns <c>true</c> when the current entry changed.
    /// </summary>
    public bool Record(NavigationLocation location)
    {
        if (string.IsNullOrWhiteSpace(location.PageKey))
            return false;

        if (location.HasFile)
            return RecordFilePosition(location, explicitJump: true);

        location = NavigationLocation.ForPage(
            location.PageKey,
            location.ConversationId,
            location.AllowArchived,
            location.AllowWhenPageHidden);

        if (_index >= 0 && _entries[_index].SameTarget(location))
        {
            var merged = MergeFlags(_entries[_index], location);
            if (merged != _entries[_index])
                _entries[_index] = merged;
            return false;
        }

        // Replace an uninitialized empty Assistant placeholder in place when a real conversation opens,
        // so Back returns to the page/session before entering the empty screen rather than stopping on it.
        if (_index >= 0
            && _entries[_index].IsAssistant
            && _entries[_index].ConversationId is null
            && location.IsAssistant
            && location.ConversationId is not null)
        {
            ReplaceCurrentAndCoalescePrevious(location);
            return true;
        }

        AppendEntry(location);
        return true;
    }

    /// <summary>
    /// Records an editor file and cursor position on <c>Assistant</c>.
    /// When <paramref name="explicitJump"/> is <c>false</c> and the new cursor is within
    /// <see cref="NavigationLocation.SignificantLineJumpThreshold"/> lines of the current entry in the same file,
    /// updates the current entry's line/column in place without pushing a new entry or truncating forward history.
    /// Returns <c>true</c> when the stack structure changed (a new entry was added or replaced).
    /// </summary>
    public bool RecordFilePosition(
        NavigationLocation location,
        bool explicitJump = false,
        int lineThreshold = NavigationLocation.SignificantLineJumpThreshold)
    {
        if (!location.HasFile)
            return false;

        location = NavigationLocation.ForFile(
            location.ConversationId,
            location.FilePath!,
            location.Line ?? 1,
            location.Column ?? 1,
            location.AllowArchived,
            location.AllowWhenPageHidden);

        if (_index >= 0)
        {
            var current = _entries[_index];

            if (current.SameTarget(location))
            {
                var merged = MergeFlags(current, location);
                if (merged != current)
                    _entries[_index] = merged;
                return false;
            }

            // Small cursor adjustments or typing within the same file refine the current stop in place so
            // Back returns to the exact line the user left without flooding the stack or discarding Forward.
            if (!explicitJump && current.IsNearbyInSameFile(location, lineThreshold))
            {
                _entries[_index] = MergeFlags(current, location) with
                {
                    Line = location.Line,
                    Column = location.Column,
                };
                return false;
            }

            // Upgrade a bare Assistant entry for the same conversation (or empty placeholder) in place so
            // Back does not stop on an invisible no-op entry before leaving the conversation.
            // Passive cursor focus (explicitJump == false) refines the entry without truncating Forward.
            if (current.IsAssistant
                && !current.HasFile
                && (string.Equals(current.ConversationId, location.ConversationId, StringComparison.Ordinal)
                    || (current.ConversationId is null && location.ConversationId is not null)))
            {
                var merged = MergeFlags(location, current);
                if (explicitJump)
                {
                    ReplaceCurrentAndCoalescePrevious(merged);
                    return true;
                }
                _entries[_index] = merged;
                return false;
            }
        }

        AppendEntry(location);
        return true;
    }

    public bool CanGoBack(Func<NavigationLocation, bool> isValid) => FindStepIndex(-1, isValid) >= 0;

    public bool CanGoForward(Func<NavigationLocation, bool> isValid) => FindStepIndex(+1, isValid) >= 0;

    public bool TryGoBack(Func<NavigationLocation, bool> isValid, out NavigationLocation target)
        => TryStep(-1, isValid, out target);

    public bool TryGoForward(Func<NavigationLocation, bool> isValid, out NavigationLocation target)
        => TryStep(+1, isValid, out target);

    /// <summary>
    /// Walks backward until an entry both passes <paramref name="isValid"/> and succeeds in <paramref name="tryApply"/>.
    /// Leaves the cursor unchanged if no entry succeeds.
    /// </summary>
    public bool TryGoBack(Func<NavigationLocation, bool> isValid, Func<NavigationLocation, bool> tryApply)
        => TryStep(-1, isValid, tryApply);

    /// <summary>
    /// Walks forward until an entry both passes <paramref name="isValid"/> and succeeds in <paramref name="tryApply"/>.
    /// Leaves the cursor unchanged if no entry succeeds.
    /// </summary>
    public bool TryGoForward(Func<NavigationLocation, bool> isValid, Func<NavigationLocation, bool> tryApply)
        => TryStep(+1, isValid, tryApply);

    public void Clear()
    {
        _entries.Clear();
        _index = -1;
    }

    private void ReplaceCurrentAndCoalescePrevious(NavigationLocation location)
    {
        TruncateForward();
        if (_index > 0 && _entries[_index - 1].SameTarget(location))
        {
            _entries[_index - 1] = MergeFlags(_entries[_index - 1], location);
            _entries.RemoveAt(_index);
            _index--;
        }
        else
        {
            _entries[_index] = location;
        }
    }

    private void AppendEntry(NavigationLocation location)
    {
        TruncateForward();
        _entries.Add(location);
        _index = _entries.Count - 1;

        if (_entries.Count > _maxEntries)
        {
            var overflow = _entries.Count - _maxEntries;
            _entries.RemoveRange(0, overflow);
            _index -= overflow;
        }
    }

    private static NavigationLocation MergeFlags(NavigationLocation existing, NavigationLocation incoming)
        => existing with
        {
            AllowArchived = existing.AllowArchived || incoming.AllowArchived,
            AllowWhenPageHidden = existing.AllowWhenPageHidden || incoming.AllowWhenPageHidden,
        };

    private void TruncateForward()
    {
        if (_index >= 0 && _index < _entries.Count - 1)
            _entries.RemoveRange(_index + 1, _entries.Count - _index - 1);
    }

    private bool TryStep(int direction, Func<NavigationLocation, bool> isValid, out NavigationLocation target)
    {
        var next = FindStepIndex(direction, isValid);
        if (next < 0)
        {
            target = default;
            return false;
        }

        _index = next;
        target = _entries[next];
        return true;
    }

    private bool TryStep(int direction, Func<NavigationLocation, bool> isValid, Func<NavigationLocation, bool> tryApply)
    {
        ArgumentNullException.ThrowIfNull(isValid);
        ArgumentNullException.ThrowIfNull(tryApply);

        if (_index < 0 || _index >= _entries.Count)
            return false;

        var current = _entries[_index];
        for (var i = _index + direction; i >= 0 && i < _entries.Count; i += direction)
        {
            var candidate = _entries[i];
            if (candidate.IsRedundantStepFrom(current) || !isValid(candidate))
                continue;
            if (!tryApply(candidate))
                continue;
            _index = i;
            return true;
        }

        return false;
    }

    private int FindStepIndex(int direction, Func<NavigationLocation, bool> isValid)
    {
        ArgumentNullException.ThrowIfNull(isValid);

        if (_index < 0 || _index >= _entries.Count)
            return -1;

        var current = _entries[_index];
        for (var i = _index + direction; i >= 0 && i < _entries.Count; i += direction)
        {
            var candidate = _entries[i];
            if (!candidate.IsRedundantStepFrom(current) && isValid(candidate))
                return i;
        }

        return -1;
    }
}
