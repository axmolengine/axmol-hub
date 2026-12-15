using System.Text.Json;

namespace AxmolHub.Core;

/// <summary>
/// Persists conversations under <c>data-root/ai/sessions/</c>: one <c>{id}.json</c> per conversation plus an
/// <c>index.json</c> of headers.
///
/// The index exists so the session picker never has to read every message body — listing is the common
/// operation and message files grow without bound. The index is a derived cache of the headers: if it is
/// missing or stale, <see cref="List"/> rebuilds it from the individual files, so it can never be the only
/// copy of anything.
/// </summary>
public sealed class ConversationStore(string root)
{
    public string DataRoot => root;
    private static readonly JsonSerializerOptions Json = StateStore.ReadOptions;

    /// <summary>
    /// The index is read-modify-written as a whole file, so two saves that overlap would drop one of the two
    /// rows. Every path that reads or rewrites it takes this gate; it is re-entrant, so the helpers below can
    /// call each other.
    /// </summary>
    private readonly object _indexGate = new();
    private const int IndexSchema = 2;
    private List<ConversationSummary>? _cachedIndex;
    private (DateTime LastWriteUtc, long Length) _cachedIndexStamp;
    private string DeletedSessionsDirectory => Path.Combine(root, "ai", "deleted-sessions");

    private string SessionsDirectory => Path.Combine(root, "ai", "sessions");
    private string IndexPath => Path.Combine(SessionsDirectory, "index.json");
    private string ConversationPath(string id) => Path.Combine(SessionsDirectory, RequireSessionId(id) + ".json");

    /// <summary>The on-disk JSON file for a conversation, including before it has been saved.</summary>
    public string SessionFilePath(string id) => ConversationPath(id);

    /// <summary>Where one conversation's attachments live: a directory named after the session, beside its JSON.
    /// Images stay out of the session file because that file is rewritten on every message and replayed into
    /// every later request, and a megabyte of PNG re-encoded as JSON escapes each time is not a transcript, it is
    /// a tarball.</summary>
    private string ImageDirectory(string id) => Path.Combine(SessionsDirectory, RequireSessionId(id));

    /// <summary>The directory one session's attachments live in, whether or not it has any yet. Exposed because
    /// "the pictures went away with the session" is a fact about the disk, and a check that reads it has to be
    /// able to name the place.</summary>
    public string SessionImageDirectory(string id) => ImageDirectory(id);

    /// <summary>Stores one image and returns what the turn has to remember: the file name it landed under, the
    /// media type its own header says it is, and how many bytes are on disk. A name rather than a path, for the
    /// same reason the undo pre-images are kept by name — a session file that spells out the data root stops
    /// meaning anything once the root moves. Size and count are not enforced here: those are rules about a
    /// <i>message</i>, and the caller that admits one uses <see cref="ChatImageFormat.Admit"/>.</summary>
    public ChatImage SaveImage(string conversationId, byte[] bytes)
    {
        var kind = ChatImageFormat.Identify(bytes)
                   ?? throw new ArgumentException(
                       "Hub stores an image only if it can recognize the format from its header.", nameof(bytes));
        var directory = ImageDirectory(conversationId);
        Directory.CreateDirectory(directory);
        var name = $"{Directory.EnumerateFiles(directory).Count() + 1}{kind.Extension}";
        File.WriteAllBytes(Path.Combine(directory, name), bytes);
        return new ChatImage(name, kind.MediaType, bytes.LongLength);
    }

    /// <summary>The bytes of a stored image, or <c>null</c> when it is not there. A folder copied by hand can keep
    /// the JSON and lose the pictures, and a missing attachment is a fact the transcript can show — not a reason
    /// to throw while rendering a session that still has everything else.</summary>
    public byte[]? ReadImage(string conversationId, string file)
    {
        var path = ImagePath(conversationId, file);
        return path is null ? null : File.ReadAllBytes(path);
    }

    /// <summary>Where a stored image sits, or <c>null</c> when the name is not a plain file name or nothing is on
    /// disk under it. A view wants the path rather than the bytes: a bitmap given a file name decodes lazily,
    /// while reading the bytes here would put megabytes on the UI thread that renders a transcript row.</summary>
    public string? ImagePath(string conversationId, string file)
    {
        // Only a plain name reaches the disk: the name comes from a session file, which is user-editable data,
        // and "…/../../state.json" is not an image of this conversation.
        var name = Path.GetFileName(file);
        if (name.Length == 0 || !string.Equals(name, file, StringComparison.Ordinal)) return null;
        var path = Path.Combine(ImageDirectory(conversationId), name);
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// Admits and stores one picture in a single step, so a message can never be built out of bytes the request
    /// would refuse to send. Ordering matters: the file is written before the turn is appended, because a turn
    /// that names a missing attachment reads as a lost picture rather than as a refusal that happened first.
    /// A refusal writes nothing.
    /// </summary>
    public ImageAdmission AttachImage(string conversationId, byte[] bytes, int alreadyAttached)
    {
        var verdict = ChatImageFormat.Admit(bytes, alreadyAttached);
        if (verdict != ChatImageVerdict.Accepted) return new ImageAdmission(verdict, null);
        return new ImageAdmission(ChatImageVerdict.Accepted, SaveImage(conversationId, bytes));
    }

    /// <summary>
    /// Reads one picture a person is offering, from a file name, and says whether it could ever be sent — without
    /// storing anything. The composer holds a picture before it belongs to any conversation, and a draft that is
    /// never sent must not leave a file on disk; how many pictures one message may carry is a rule about the
    /// message, so the caller counts its own queue and asks <see cref="ChatImageFormat.Admit"/> about that.
    /// The size is checked <b>before</b> the file is read, so picking something oversized costs a stat rather than
    /// a gigabyte of memory.
    /// </summary>
    public static byte[]? ReadCandidateFile(string path, out ChatImageVerdict verdict)
    {
        var length = new FileInfo(path).Length;
        verdict = length switch
        {
            0 => ChatImageVerdict.Empty,
            > ChatImageFormat.MaxImageBytes => ChatImageVerdict.TooLarge,
            _ => ChatImageVerdict.Accepted,
        };
        if (verdict != ChatImageVerdict.Accepted) return null;

        var bytes = File.ReadAllBytes(path);
        if (ChatImageFormat.Identify(bytes) is null)
        {
            verdict = ChatImageVerdict.Unrecognized;
            return null;
        }

        verdict = ChatImageVerdict.Accepted;
        return bytes;
    }

    /// <summary>Session headers, pinned first then most recently engaged first. Rebuilds the index when it is
    /// absent or unreadable, and serves a shallow copy from memory while <c>index.json</c> is unchanged on disk.</summary>
    public List<ConversationSummary> List()
    {
        lock (_indexGate)
        {
            var info = new FileInfo(IndexPath);
            if (!info.Exists)
            {
                _cachedIndex = null;
                return RebuildIndex();
            }

            var stampBefore = (info.LastWriteTimeUtc, info.Length);
            if (_cachedIndex is not null && _cachedIndexStamp == stampBefore)
            {
                return [.. _cachedIndex];
            }

            try
            {
                // Like the session reader, let another store atomically replace the file on Windows.
                SessionIndexFile? index;
                using (var stream = File.Open(IndexPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                    index = JsonSerializer.Deserialize<SessionIndexFile>(stream, Json);
                var rows = index is { Schema: IndexSchema } ? index.Sessions : null;
                var after = new FileInfo(IndexPath);
                if (rows is null || !HasValidHeaders(rows))
                {
                    _cachedIndex = null;
                    _cachedIndexStamp = default;
                    return RebuildIndex();
                }

                var ordered = Order(rows).ToList();
                // Cache only when the file stamp remained stable across the read so a concurrent external
                // writer cannot pair our snapshot with a newer stamp.
                if (after.Exists && (after.LastWriteTimeUtc, after.Length) == stampBefore)
                {
                    _cachedIndex = ordered;
                    _cachedIndexStamp = stampBefore;
                }
                else
                {
                    _cachedIndex = null;
                    _cachedIndexStamp = default;
                }
                return [.. ordered];
            }
            // An index this build cannot read is rebuilt rather than trusted, and that is also the whole
            // migration story for the workspace and archive columns: the file written before them is a bare
            // array, which does not bind to <see cref="SessionIndexFile"/> at all. Reading it as "no workspace
            // anywhere" would fold every project into the plain-chat bucket forever, while the session files
            // beside it already know where each session works.
            catch (JsonException)
            {
                _cachedIndex = null;
                _cachedIndexStamp = default;
                return RebuildIndex();
            }
        }
    }

    /// <summary>
    /// The guards a grant is filed by: the data root this store already knows, and the engine installations it
    /// cannot know — engines are an app fact that lives above it, so the shell hands that list down through
    /// <see cref="GuardsProvider"/> once at startup. With the list, a protected location is demoted into the
    /// read-only half here and stays there: <see cref="WorkspacePaths.SplitRoots"/> files an entry by the guards it
    /// is given, so an engine root left out of them came back from the next save in the <i>writable</i> half — a
    /// session file contradicting the refusal the assistant had just been handed, and a chip offering the revoke
    /// button of a writing for a reading.
    ///
    /// <para>A store nobody wired — a headless check — keeps the old answer: its own data root and no engines. Every
    /// path is graded against the full guards again when a tool uses it, which is the floor under both.</para>
    /// </summary>
    public Func<WorkspaceGuards>? GuardsProvider { get; set; }

    /// <summary>
    /// Both grant lists through their shape rules, at the one door both the load and the save go through — see
    /// <see cref="WorkspacePaths.SplitRoots"/>. A protected location found in the writable half is moved to the
    /// read-only half rather than dropped: the card that put it there opened the reading, and a demotion keeps
    /// exactly that. The workspace root gets the same treatment, for the same reason and one more: every door that
    /// sets a workspace refuses a protected location, so a session file still holding one was never going to be
    /// written through — it reads as the grant it really was, and the session moves to where its work can happen.
    /// A legacy file name has only its old ceiling, never a new affirmative text-edit grant.
    /// </summary>
    private void NormalizeGrants(Conversation conversation)
    {
        conversation.GoalProgressFingerprints = (conversation.GoalProgressFingerprints ?? [])
            .TakeLast(GoalProgress.WindowSize).ToList();
        conversation.GoalWaitingFor ??= [];
        conversation.GoalReportedTokens = Math.Max(0, conversation.GoalReportedTokens);
        conversation.GoalEstimatedTokens = Math.Max(0, conversation.GoalEstimatedTokens);
        if (conversation.GoalState == ChatGoalStates.Paused && conversation.GoalStopReason == "blocked")
            conversation.GoalState = ChatGoalStates.Blocked;
        var guards = GuardsProvider?.Invoke() ?? new(root, []);
        var (write, read) = WorkspacePaths.SplitRoots(conversation.GrantedRoots, conversation.ReadOnlyRoots, guards);
        conversation.GrantedRoots = write;
        conversation.ReadOnlyRoots = read;
        if (conversation.WorkspaceRoot is { Length: > 0 } workspace
            && WorkspacePaths.IsProtected(workspace, guards))
        {
            conversation.ReadOnlyRoots.Add(workspace);
            conversation.WorkspaceRoot = null;
        }
        conversation.FileGrants = WorkspacePaths.NormalizeFiles((conversation.FileGrants ?? [])
            .Concat((conversation.GrantedFiles ?? []).Select(WorkspacePaths.LegacyFileGrant)), guards);
        conversation.GrantedFiles = null;
    }

    /// <summary>Loads one conversation; <c>null</c> when the id is unknown.
    ///
    /// <para>The granted directories go through their shape rules on the way out — see
    /// <see cref="NormalizeGrants"/>. A session file is user-editable data: one that grew past the cap, named a
    /// directory twice in two spellings, kept a folder that has since been deleted, or wrote a protected location
    /// into the writable half must arrive at the guard as a list it can trust, or every later reader would have to
    /// re-check it and one of them would eventually forget.</para></summary>
    public Conversation? Load(string id)
    {
        if (!IsSessionId(id)) return null;
        Conversation conversation;
        try { conversation = Read(ConversationPath(id)); }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        NormalizeGrants(conversation);
        if (conversation.MigrateRetiredFsTools() > 0) Save(conversation);
        return conversation;
    }

    /// <summary>
    /// One session file, parsed straight from the file's own bytes.
    ///
    /// <para>Parse the UTF-8 stream directly and allow an atomic save to replace the file while a reader
    /// is scanning the old version, including on Windows.</para>
    /// </summary>
    private static Conversation Read(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var conversation = JsonSerializer.Deserialize<Conversation>(stream, Json)
            ?? throw new JsonException("Conversation file deserialized to null.");
        var fileId = Path.GetFileNameWithoutExtension(path);
        if (!IsSessionId(conversation.Id) || !string.Equals(conversation.Id, fileId, StringComparison.Ordinal))
            throw new JsonException($"Conversation file id '{fileId}' does not match a valid body id.");
        if (conversation.Messages is null)
            throw new JsonException("Conversation file is missing its Messages list.");
        for (var i = 0; i < conversation.Messages.Count; i++)
        {
            if (conversation.Messages[i] is not { Role: not null, Text: not null })
                throw new JsonException($"Conversation file contains an invalid turn at index {i}.");
        }
        conversation.Title ??= "";
        conversation.ContextSummary ??= "";
        conversation.ChangeHistoryIds ??= [];
        return conversation;
    }

    /// <summary>
    /// The session file's own text, before anything is deserialized. For the self-check only, and it exists
    /// because "the plan body left the session file" is a claim about these bytes: read back through
    /// <see cref="Load"/> it would be answered by the hydrated object, which holds the body again the moment the
    /// reference is resolved.
    /// </summary>
    public string? ReadStoredText(string id)
    {
        var path = ConversationPath(id);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    /// <summary>Writes a conversation and refreshes its index entry, atomically. The granted directories are put
    /// through their shape rules first: this is the one door every writer goes through, so a list that grew past
    /// the cap or kept a spelling that no longer resolves cannot reach the disk from any caller.</summary>
    public void Save(Conversation conversation)
    {
        var path = ConversationPath(conversation.Id);
        NormalizeGrants(conversation);
        StateStore.WriteJson(path, conversation);
        lock (_indexGate)
        {
            var index = List();
            index.RemoveAll(summary => summary.Id == conversation.Id);
            index.Add(ConversationSummary.From(conversation));
            WriteIndex(index);
        }
    }

    /// <summary>Permanent deletion for internal cleanup. User actions use the confirmed policy below.</summary>
    public void Delete(string id)
    {
        var result = DeleteAsync(id, useRecycleBin: false).GetAwaiter().GetResult();
        if (result.Kind != FileOperationResultKind.Succeeded) throw new IOException(result.Error ?? "Conversation deletion failed.");
    }

    /// <summary>Recycles one restorable bundle, or permanently deletes attachments before the transcript.
    /// A rejected recycle restores the original paths and leaves the index untouched.</summary>
    public async Task<FileOperationResult> DeleteAsync(string id, bool useRecycleBin, CancellationToken cancellation = default)
    {
        using var lease = await LockSessionDeletionAsync(cancellation).ConfigureAwait(false);
        var path = ConversationPath(id);
        var images = ImageDirectory(id);
        var undo = ChatUndoStore.DirectoryFor(root, id)!;
        var sources = new[] { images, undo, path };
        FileOperationResult result;
        if (useRecycleBin)
        {
            var bundle = Path.Combine(DeletedSessionsDirectory, id + "-" + Guid.NewGuid().ToString("N"));
            var staged = new List<(string Source, string Destination)>();
            Directory.CreateDirectory(bundle);
            try
            {
                foreach (var source in sources)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!File.Exists(source) && !Directory.Exists(source)) continue;
                    var destination = Path.Combine(bundle, source == undo ? "undo" : source == images ? "attachments" : "conversation.json");
                    if (Directory.Exists(source)) Directory.Move(source, destination);
                    else File.Move(source, destination);
                    staged.Add((source, destination));
                }
                StateStore.WriteJson(Path.Combine(bundle, "restore.json"), staged.Select(item => new
                {
                    OriginalPath = Path.GetRelativePath(root, item.Source),
                    BundlePath = Path.GetFileName(item.Destination),
                }).ToArray());
                result = await FileOperation.DeleteAsync(bundle, true, cancellation).ConfigureAwait(false);
                if (result.Kind != FileOperationResultKind.Succeeded) Restore();
            }
            catch
            {
                Restore();
                throw;
            }

            void Restore()
            {
                foreach (var item in staged.AsEnumerable().Reverse())
                {
                    if (Directory.Exists(item.Destination)) Directory.Move(item.Destination, item.Source);
                    else if (File.Exists(item.Destination)) File.Move(item.Destination, item.Source);
                }
                // Delete only our manifest and the now-empty staging directory, never a failed restore's data.
                var manifest = Path.Combine(bundle, "restore.json");
                if (File.Exists(manifest)) File.Delete(manifest);
                if (Directory.Exists(bundle)) Directory.Delete(bundle);
            }
        }
        else
        {
            result = new(FileOperationResultKind.Succeeded);
            foreach (var source in sources)
            {
                result = await FileOperation.DeleteAsync(source, false, cancellation).ConfigureAwait(false);
                if (result.Kind != FileOperationResultKind.Succeeded) return result;
            }
        }
        if (result.Kind != FileOperationResultKind.Succeeded) return result;
        lock (_indexGate)
        {
            var index = List();
            index.RemoveAll(summary => summary.Id == id);
            WriteIndex(index);
        }
        return result;
    }

    private IEnumerable<string> EnumerateSessionFiles() => Directory.EnumerateFiles(SessionsDirectory, "*.json")
        .Where(file => !Path.GetFileName(file).Equals("index.json", StringComparison.OrdinalIgnoreCase));

    // Rebuilding intentionally omits unreadable sessions from the picker. That omission must never
    // authorize deleting revisions they may still reference, including revisions owned by another session.
    internal bool AllSessionFilesAccountedFor(IReadOnlySet<string> readIds)
    {
        try { return EnumerateSessionFiles().All(file => readIds.Contains(Path.GetFileNameWithoutExtension(file))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // A staged transcript can still be restored. The lease is shared by every store using the same
    // data directory, and the file stays in place so waiters never lock different filesystem objects.
    private async Task<FileStream> LockSessionDeletionAsync(CancellationToken cancellation)
    {
        var path = Path.Combine(root, "ai", "session-deletion.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var deadline = Environment.TickCount64 + 10_000;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (Environment.TickCount64 < deadline)
            { await Task.Delay(25, cancellation).ConfigureAwait(false); }
        }
    }

    internal async Task PruneUnreferencedChangesAsync()
    {
        if (!Directory.Exists(ChatChangeStore.DirectoryFor(root))) return;
        using var lease = await LockSessionDeletionAsync(CancellationToken.None).ConfigureAwait(false);
        // A crash or failed rollback can leave a recoverable transcript outside the live directory.
        if (Directory.Exists(DeletedSessionsDirectory)
            && Directory.EnumerateDirectories(DeletedSessionsDirectory).Any()) return;
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        var live = new HashSet<string>(StringComparer.Ordinal);
        // Read durable transcripts without populating the live registry or running migrations on the worker.
        foreach (var file in EnumerateSessionFiles())
        {
            var conversation = Read(file);
            live.Add(conversation.Id);
            foreach (var turn in conversation.Messages)
            {
                if (turn.ChangeId is { Length: > 0 } changeId) referenced.Add(changeId);
                if (turn.UndoRevisionId is { Length: > 0 } undoId) referenced.Add(undoId);
                if (turn.ManagementBatchId is { Length: > 0 } batchId) referenced.Add(batchId);
                if (turn.ChangeRefs is null) return;
                foreach (var reference in turn.ChangeRefs)
                {
                    if (reference?.RevisionId is not { Length: > 0 } revisionId) return;
                    referenced.Add(revisionId);
                }
            }
            foreach (var id in conversation.ChangeHistoryIds)
                if (id is { Length: > 0 }) referenced.Add(id);
        }
        if (AllSessionFilesAccountedFor(live))
            ChatChangeStore.PruneSession(root, id => live.Contains(id) || SessionMayExist(id), referenced);
    }

    private bool SessionMayExist(string id)
    {
        if (!IsSessionId(id)) return true;
        try { _ = File.GetAttributes(ConversationPath(id)); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private List<ConversationSummary> RebuildIndex()
    {
        lock (_indexGate)
        {
            var summaries = new List<ConversationSummary>();
            if (Directory.Exists(SessionsDirectory))
            {
                foreach (var file in EnumerateSessionFiles())
                {
                    try
                    {
                        summaries.Add(ConversationSummary.From(Read(file)));
                    }
                    catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException or UnauthorizedAccessException)
                    {
                        /* A corrupt or unreadable session file is skipped, not fatal — the rest still load. */
                    }
                }
            }

            summaries = [.. Order(summaries)];
            WriteIndex(summaries);
            return [.. summaries];
        }
    }

    /// <summary>Writes the index in the one ordering every reader expects. Ordering the write rather than
    /// leaving it to the caller is the point: a delete that reshuffled the list would reorder rows the user
    /// never touched.</summary>
    private void WriteIndex(IEnumerable<ConversationSummary> rows)
    {
        var ordered = Order(rows).ToList();
        StateStore.WriteJson(IndexPath, new SessionIndexFile { Schema = IndexSchema, Sessions = ordered });
        // Invalidate rather than stamping our in-memory snapshot with a post-write FileInfo: another instance
        // sharing the data root could replace index.json in between, causing a stale false cache hit.
        _cachedIndex = null;
        _cachedIndexStamp = default;
    }

    /// <summary>The single ordering rule for the session list: pinned first, then most recently engaged.
    /// Engagement is a person acting or a run ending — not mid-run transcript writes — so several parallel
    /// conversations answering at once do not reshuffle the list with every tool round. Rows from before the
    /// key existed fall back to their last update time.</summary>
    private static IEnumerable<ConversationSummary> Order(IEnumerable<ConversationSummary> summaries)
        => summaries.OrderByDescending(summary => summary.Pinned)
            .ThenByDescending(summary => summary.EngagedAt ?? summary.UpdatedAt);

    /// <summary>
    /// What <c>index.json</c> holds: the headers, wrapped in an object that can carry a shape marker. The envelope
    /// is not ceremony — a bare array has nowhere to put a schema, and this is the second time the row shape has
    /// changed (branch source, then workspace and archive). With the array written directly, a reader cannot tell
    /// "rows from before the column existed" from "rows that say the column is empty", and the first of those
    /// would silently file every project's sessions under plain chats. Under the envelope the old file simply does
    /// not bind, and <see cref="List"/>'s existing repair — rebuild from the session files, which do know — runs.
    /// </summary>
    private sealed class SessionIndexFile
    {
        public int Schema { get; set; }
        public List<ConversationSummary>? Sessions { get; set; }
    }

    private static bool HasValidHeaders(List<ConversationSummary> rows)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return rows.All(row => row is not null && IsSessionId(row.Id) && row.Title is not null && seen.Add(row.Id));
    }

    // Keep legacy filename-safe IDs, but never strip characters to turn one ID into another session's name.
    private static bool IsSessionId(string? id) => !string.IsNullOrEmpty(id)
        && !id.Equals("index", StringComparison.OrdinalIgnoreCase)
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static string RequireSessionId(string id) => IsSessionId(id) ? id
        : throw new ArgumentException("Invalid conversation id.", nameof(id));
}
