using System;
using System.Collections.Generic;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>
/// Holds the one live <see cref="Conversation"/> instance per session id, and is the shell's only way into
/// <see cref="ConversationStore"/>.
///
/// Loading a second copy of a session is what used to lose messages: renaming or pinning a session that was
/// streaming wrote a whole file built from a freshly loaded copy, taking every turn appended since that load
/// with it. Mutating one instance under a per-session gate keeps the transcript the only version of the truth
/// — and it is what lets a session that is not on screen keep writing while the user works somewhere else.
/// </summary>
internal sealed class ConversationRegistry(ConversationStore store)
{
    /// <summary>Guards the two maps only; a session's own gate is what serializes its writes.</summary>
    private readonly object _maintenance = new();

    /// <summary>The one <see cref="ConversationStore"/> this shell writes through, handed to the cross-session
    /// tool bodies. Sharing it rather than opening a second one is the point: the store's gate is what keeps two
    /// index read-modify-writes from dropping a row, and a second instance would have its own.</summary>
    internal ConversationStore Store => store;

    private readonly Dictionary<string, Conversation> _cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object> _gates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unavailable = new(StringComparer.Ordinal);

    public IReadOnlyList<ConversationSummary> List() => store.List();

    /// <summary>Whether <paramref name="id"/> is currently mid-deletion and cannot be opened.</summary>
    public bool IsUnavailable(string id)
    {
        lock (_maintenance) return _unavailable.Contains(id);
    }

    /// <summary>The cached instance, or <c>null</c> when this shell has never opened the session.</summary>
    public Conversation? Peek(string id)
    {
        lock (_maintenance) return _cache.TryGetValue(id, out var conversation) ? conversation : null;
    }

    /// <summary>Reads the pair atomically at a request boundary, without a dispatcher round trip.</summary>
    internal (string ProviderId, string? ModelName)? ModelSelection(string id)
    {
        var conversation = Peek(id);
        if (conversation is null) return null;
        lock (Gate(id)) return (conversation.ProviderId, conversation.ModelName);
    }

    /// <summary>The single instance for <paramref name="id"/>, reading it off disk on first use. <c>null</c> when unknown.</summary>
    public Conversation? Load(string id)
    {
        lock (_maintenance)
        {
            if (_unavailable.Contains(id)) return null;
            if (_cache.TryGetValue(id, out var cached)) return cached;
            var conversation = store.Load(id);
            if (conversation is not null)
            {
                var migrated = false;
                if (conversation.Messages.Any(turn => (turn.ToolName == ToolNames.FsReplace || ChatChanges.IsManagement(turn.ToolName))
                                                      && turn.ToolCallId is { Length: > 0 })
                    && conversation.HasUnansweredToolCall())
                {
                    if (store.GuardsProvider?.Invoke() is { } guards)
                    {
                        var (write, read) = WorkspacePaths.SplitRoots(conversation.GrantedRoots, conversation.ReadOnlyRoots, guards);
                        var sandbox = new WorkspaceSandbox(conversation.WorkspaceRoot, write, read)
                            { Files = WorkspacePaths.NormalizeFiles(conversation.FileGrants, guards) };
                        var batches = ChatChangeStore.BatchesForConversation(store.DataRoot, id);
                        migrated |= ChatChangeStore.RecoverBatchCalls(store.DataRoot, conversation, batches, sandbox, guards) > 0;
                    }
                }
                if (migrated) store.Save(conversation);
                _cache[id] = conversation;
            }
            return conversation;
        }
    }

    /// <summary>Takes ownership of a session the shell just created — new or branched — and writes it once.</summary>
    public void Adopt(Conversation conversation)
    {
        lock (_maintenance) _cache[conversation.Id] = conversation;
        store.Save(conversation);
    }

    /// <summary>Forgets a session. Later writes for it are refused rather than resurrecting the file.</summary>
    public void Drop(string id)
    {
        lock (_maintenance)
        {
            _cache.Remove(id);
            _gates.Remove(id);
        }
    }

    /// <summary>Reads the file behind a session, past the cache. Only a self-check should want this: it is how
    /// a test proves what actually landed on disk rather than what the shell remembers telling itself.</summary>
    public Conversation? LoadFromDisk(string id) => store.Load(id);

    public void Delete(string id)
    {
        var result = DeleteAsync(id, false).GetAwaiter().GetResult();
        if (result.Kind != FileOperationResultKind.Succeeded) throw new IOException(result.Error ?? "Conversation deletion failed.");
    }

    public async Task<FileOperationResult> DeleteAsync(string id, bool useRecycleBin)
    {
        lock (_maintenance)
            if (!_unavailable.Add(id)) return new(FileOperationResultKind.Cancelled);
        try
        {
            var result = await Task.Run(() =>
            {
                // Wait out an admitted writer off the UI thread. The marker already refuses new writes.
                lock (Gate(id)) { }
                return store.DeleteAsync(id, useRecycleBin);
            }).ConfigureAwait(false);
            if (result.Kind == FileOperationResultKind.Succeeded) Drop(id);
            return result;
        }
        finally
        {
            lock (_maintenance) _unavailable.Remove(id);
        }
    }

    /// <summary>
    /// Applies <paramref name="change"/> to the single instance and persists it. Returns <c>false</c> when the
    /// session is gone: deleting is an intent, so a late write from a run that had not been told yet must not
    /// bring the file back.
    ///
    /// The delegate is synchronous and must not call back into this class for the same id — the gate is a
    /// monitor, and a nested write would be the caller's bug, not this class's.
    /// </summary>
    public bool TryUpdate(string id, Action<Conversation> change)
    {
        var conversation = Load(id);
        if (conversation is null) return false;
        lock (Gate(id))
        {
            lock (_maintenance) if (_unavailable.Contains(id)) return false;
            if (!File.Exists(store.SessionFilePath(id))) return false;
            change(conversation);
            store.Save(conversation);
        }
        return true;
    }

    /// <summary>
    /// Copies the first <paramref name="count"/> turns with the session locked, or returns <c>null</c> when the
    /// history is shorter than that. A fork's cut point has to be decided against a list a running session may
    /// be growing, so neither the count nor the enumeration can happen outside the gate.
    /// </summary>
    public List<ChatTurn>? Snapshot(string id, int count)
    {
        var conversation = Load(id);
        if (conversation is null) return null;
        lock (Gate(id))
        {
            return count < 1 || count > conversation.Messages.Count
                ? null
                : [.. conversation.Messages.Take(count)];
        }
    }

    private object Gate(string id)
    {
        lock (_maintenance)
        {
            if (!_gates.TryGetValue(id, out var gate)) _gates[id] = gate = new object();
            return gate;
        }
    }
}
