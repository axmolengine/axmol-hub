namespace AxmolHub.Core;

/// <summary>
/// A navigable shell destination: a top-level page, plus the active conversation when on <c>Assistant</c>.
/// Non-assistant pages always normalize <see cref="ConversationId"/> to <c>null</c> so switching workbench pages
/// does not depend on whichever background conversation happened to be active.
/// </summary>
public readonly record struct NavigationLocation(
    string PageKey,
    string? ConversationId = null,
    bool AllowArchived = false,
    bool AllowWhenPageHidden = false)
{
    public bool IsAssistant => string.Equals(PageKey, "Assistant", StringComparison.Ordinal);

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
                allowWhenPageHidden)
            : new(pageKey, null, false, allowWhenPageHidden);

    public bool SameTarget(NavigationLocation other)
        => string.Equals(PageKey, other.PageKey, StringComparison.Ordinal)
           && string.Equals(ConversationId, other.ConversationId, StringComparison.Ordinal);
}

/// <summary>
/// Bounded browser-style back/forward stack for shell pages and AI conversations.
/// Entries that become invalid (deleted/archived conversations or pages hidden by the active navigation view)
/// are skipped dynamically on lookup without mutating surviving history.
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
    /// Records a newly visited destination, truncating any forward branch.
    /// Returns <c>true</c> when the current entry changed.
    /// </summary>
    public bool Record(NavigationLocation location)
    {
        if (string.IsNullOrWhiteSpace(location.PageKey))
            return false;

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
            return true;
        }

        TruncateForward();
        _entries.Add(location);
        _index = _entries.Count - 1;

        if (_entries.Count > _maxEntries)
        {
            var overflow = _entries.Count - _maxEntries;
            _entries.RemoveRange(0, overflow);
            _index -= overflow;
        }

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
            if (candidate.SameTarget(current) || !isValid(candidate))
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
            if (!candidate.SameTarget(current) && isValid(candidate))
                return i;
        }

        return -1;
    }
}
