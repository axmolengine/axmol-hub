using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace AxmolHub.Core;

/// <summary>Highlight range inside a search snippet or filename.</summary>
public readonly record struct TextMatchSpan(int Start, int Length);

/// <summary>One conversation matched by its message text rather than only its title.</summary>
public sealed record ConversationContentMatch(
    string ConversationId,
    int TurnSourceIndex,
    byte TurnRole,
    string Snippet,
    IReadOnlyList<TextMatchSpan> Highlights,
    int Score);

/// <summary>
/// High-performance incremental full-text search index for conversation user/assistant messages.
///
/// <para>Uses streaming <see cref="Utf8JsonReader"/> extraction so indexing never instantiates full
/// <see cref="Conversation"/> object graphs or allocates strings for large tool payloads/thinking blocks.
/// Each conversation is stored as one contiguous <c>JoinedText</c> buffer plus compact <c>TurnSpan</c>
/// offsets, cached in <c>&lt;data-root&gt;/ai/search-index.bin</c> (outside <c>ai/sessions/</c> so
/// <see cref="ConversationStore"/> index rebuilds never see it) and synced incrementally by file stamp.</para>
/// </summary>
public sealed class ConversationSearchIndex
{
    public const byte RoleUser = 1;
    public const byte RoleAssistant = 2;

    private const uint CacheMagic = 0x49534841; // "AHSI"
    // V1 indexed the oldest turns; unchanged session files must rebuild using the recent-turn window.
    private const int CacheVersion = 2;
    private const int MaxIndexedTurnChars = 64_000;
    private const int MaxIndexedConversationChars = 1_024_000;
    private const int SnippetWindowChars = 110;
    private const int SnippetLeadChars = 34;

    private readonly string _cachePath;
    private readonly ConversationStore _store;
    private readonly object _entriesGate = new();
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly Dictionary<string, IndexedConversation> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _deletedGenerations = new(StringComparer.Ordinal);
    private long _generation;
    private bool _cacheLoaded;
    private bool _purgePending; // Guarded by _entriesGate; cleared only after removing the on-disk copy.

    private readonly record struct TurnSpan(int SourceIndex, byte Role, int Start, int Length);

    private sealed record IndexedConversation(
        string Id,
        long LastWriteUtcTicks,
        long FileLength,
        string JoinedText,
        TurnSpan[] Spans);

    public ConversationSearchIndex(string dataRoot, ConversationStore store)
    {
        _cachePath = Path.GetFullPath(Path.Combine(dataRoot, "ai", "search-index.bin"));
        _store = store;
    }

    /// <summary>
    /// Whether a query is specific enough to trigger message-body search.
    /// Single ASCII characters match nearly every conversation and create noise, whereas a single
    /// non-ASCII character (for example a CJK ideograph) is already meaningful.
    /// </summary>
    public static bool ShouldSearchContent(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery)) return false;
        var trimmed = rawQuery.Trim();
        if (trimmed.Length >= 2) return true;
        return trimmed.Length == 1 && trimmed[0] > 0x7F;
    }

    /// <summary>
    /// Loads the binary cache and synchronizes changed session files on a background thread.
    /// Safe to invoke when opening the search palette so the index is warm before the user finishes typing.
    /// </summary>
    public Task WarmAsync(IReadOnlyList<ConversationSummary> summaries, CancellationToken cancellationToken = default)
        => Task.Run(() => EnsureSynced(summaries, cancellationToken), cancellationToken);

    /// <summary>
    /// Synchronizes any changed/new session files and searches user/assistant message text across all
    /// provided summaries (active and archived). Runs off the UI thread and honors cancellation promptly.
    /// </summary>
    public Task<IReadOnlyList<ConversationContentMatch>> SearchAsync(
        string rawQuery,
        IReadOnlyList<ConversationSummary> summaries,
        IReadOnlySet<string>? excludeIds = null,
        int maxResults = 24,
        CancellationToken cancellationToken = default)
    {
        if (!ShouldSearchContent(rawQuery) || maxResults <= 0)
            return Task.FromResult<IReadOnlyList<ConversationContentMatch>>([]);

        return Task.Run<IReadOnlyList<ConversationContentMatch>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureSynced(summaries, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return SearchInMemory(rawQuery, summaries, excludeIds, maxResults, cancellationToken);
        }, cancellationToken);
    }

    /// <summary>
    /// Drops one deleted session from memory, records a deletion tombstone so any in-flight background sync
    /// cannot re-insert or persist its text, and immediately purges the on-disk binary cache.
    /// </summary>
    /// <returns>False if the session is gone but the cached copy still needs cleanup.</returns>
    public bool Remove(string conversationId)
    {
        if (string.IsNullOrEmpty(conversationId)) return true;
        lock (_entriesGate)
        {
            _deletedGenerations[conversationId] = ++_generation;
            _entries.Remove(conversationId);
            _purgePending = true;
        }
        return TryPurgeCache();
    }

    private bool TryPurgeCache()
    {
        try
        {
            using var lease = StateStore.LockFile(_cachePath);
            lock (_entriesGate)
            {
                if (_purgePending)
                {
                    DeleteCacheFile();
                    _purgePending = false;
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            return false; // The next sync retries, even with no sessions or changed files.
        }
    }

    private void DeleteCacheFile()
    {
        // File.Delete already tolerates a missing file. File.Exists would also hide access failures.
        try { File.Delete(_cachePath); }
        catch (DirectoryNotFoundException) { }
    }

    private void EnsureSynced(IReadOnlyList<ConversationSummary> summaries, CancellationToken cancellationToken)
    {
        _syncGate.Wait(cancellationToken);
        try
        {
            if (!_cacheLoaded)
            {
                if (!TryLoadCache())
                {
                    // Also retire an incompatible cache when there are no sessions to rebuild it from.
                    lock (_entriesGate) _purgePending = true;
                }
                _cacheLoaded = true;
            }

            var aliveIds = new HashSet<string>(summaries.Count, StringComparer.Ordinal);
            var stale = new List<(string Id, string Path, long LastWriteUtcTicks, long FileLength)>();

            long syncStartGeneration;
            bool needsPurge;
            lock (_entriesGate)
            {
                syncStartGeneration = _generation;

                foreach (var summary in summaries)
                {
                    if (summary.SpawnedBy is not null || string.IsNullOrEmpty(summary.Id)) continue;
                    var path = _store.SessionFilePath(summary.Id);
                    var info = new FileInfo(path);
                    if (!info.Exists) continue;
                    aliveIds.Add(summary.Id);

                    var ticks = info.LastWriteTimeUtc.Ticks;
                    var length = info.Length;
                    if (_entries.TryGetValue(summary.Id, out var existing)
                        && existing.LastWriteUtcTicks == ticks
                        && existing.FileLength == length)
                    {
                        continue;
                    }

                    stale.Add((summary.Id, path, ticks, length));
                }

                // A deleted session and its replacement can leave the count unchanged.
                foreach (var id in _entries.Keys.Where(id => !aliveIds.Contains(id)).ToArray())
                {
                    _entries.Remove(id);
                    _purgePending = true;
                }
                needsPurge = _purgePending;
            }

            if (needsPurge) TryPurgeCache();
            if (stale.Count == 0) return;

            // Parse stale files outside the entries lock. Keep already-parsed work even if cancelled midway
            // so the next keystroke resumes where indexing left off instead of repeating disk I/O.
            var parsed = new ConcurrentBag<IndexedConversation>();
            var cancelled = false;

            if (stale.Count >= 8)
            {
                try
                {
                    var options = new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 4),
                        CancellationToken = cancellationToken,
                    };
                    Parallel.ForEach(stale, options, item =>
                    {
                        if (TryIndexFile(item.Id, item.Path, item.LastWriteUtcTicks, item.FileLength) is { } indexed)
                            parsed.Add(indexed);
                    });
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
            }
            else
            {
                foreach (var item in stale)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        cancelled = true;
                        break;
                    }

                    if (TryIndexFile(item.Id, item.Path, item.LastWriteUtcTicks, item.FileLength) is { } indexed)
                        parsed.Add(indexed);
                }
            }

            if (!parsed.IsEmpty)
            {
                IndexedConversation[]? toPersist = null;
                long persistGeneration = 0;
                lock (_entriesGate)
                {
                    foreach (var entry in parsed)
                    {
                        // Never resurrect a session deleted while this background parse was in flight.
                        if (_deletedGenerations.TryGetValue(entry.Id, out var deletedGen)
                            && deletedGen > syncStartGeneration)
                        {
                            continue;
                        }
                        _entries[entry.Id] = entry;
                    }

                    // Persist when a full pass finished (or whenever a substantial batch completed).
                    if (!_purgePending && (!cancelled || parsed.Count >= 16))
                    {
                        toPersist = [.. _entries.Values];
                        persistGeneration = _generation;
                    }
                }

                if (toPersist is not null)
                {
                    TrySaveCacheSnapshot(toPersist, persistGeneration);
                }
            }

            if (cancelled) cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private IReadOnlyList<ConversationContentMatch> SearchInMemory(
        string rawQuery,
        IReadOnlyList<ConversationSummary> summaries,
        IReadOnlySet<string>? excludeIds,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var trimmed = rawQuery.Trim();
        var tokens = trimmed
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (tokens.Length == 0) return [];

        var snapshot = new List<(ConversationSummary Summary, IndexedConversation Entry, int Rank)>(summaries.Count);
        lock (_entriesGate)
        {
            for (var i = 0; i < summaries.Count; i++)
            {
                var summary = summaries[i];
                if (summary.SpawnedBy is not null) continue;
                if (excludeIds is not null && excludeIds.Contains(summary.Id)) continue;
                if (_entries.TryGetValue(summary.Id, out var entry) && entry.JoinedText.Length > 0)
                {
                    snapshot.Add((summary, entry, i));
                }
            }
        }

        var hits = new List<(ConversationContentMatch Match, int Rank)>();
        for (var i = 0; i < snapshot.Count; i++)
        {
            if ((i & 31) == 0) cancellationToken.ThrowIfCancellationRequested();

            var (summary, entry, rank) = snapshot[i];
            if (!MatchesAllTokens(entry.JoinedText, tokens)) continue;

            var match = EvaluateConversation(summary.Id, entry, trimmed, tokens);
            if (match is not null) hits.Add((match, rank));
        }

        if (hits.Count == 0) return [];

        return hits
            .OrderByDescending(item => item.Match.Score)
            .ThenBy(item => item.Rank)
            .Take(maxResults)
            .Select(item => item.Match)
            .ToList();
    }

    private static bool MatchesAllTokens(string joinedText, string[] tokens)
    {
        var span = joinedText.AsSpan();
        foreach (var token in tokens)
        {
            if (span.IndexOf(token.AsSpan(), StringComparison.OrdinalIgnoreCase) < 0) return false;
        }
        return true;
    }

    private static ConversationContentMatch? EvaluateConversation(
        string conversationId,
        IndexedConversation entry,
        string fullPhrase,
        string[] tokens)
    {
        if (entry.Spans.Length == 0) return null;

        var bestScore = -1;
        var bestSpanIndex = -1;
        var bestAnchorOffset = 0;

        var fullSpan = entry.JoinedText.AsSpan();
        var checkPhrase = tokens.Length > 1;

        for (var i = 0; i < entry.Spans.Length; i++)
        {
            var turn = entry.Spans[i];
            var text = fullSpan.Slice(turn.Start, turn.Length);

            var matchedCount = 0;
            var firstHit = int.MaxValue;
            foreach (var token in tokens)
            {
                var at = text.IndexOf(token.AsSpan(), StringComparison.OrdinalIgnoreCase);
                if (at >= 0)
                {
                    matchedCount++;
                    if (at < firstHit) firstHit = at;
                }
            }

            if (matchedCount == 0) continue;

            var score = matchedCount == tokens.Length
                ? 80
                : 25 + matchedCount * 10;

            var phraseOffset = checkPhrase
                ? text.IndexOf(fullPhrase.AsSpan(), StringComparison.OrdinalIgnoreCase)
                : -1;
            if (phraseOffset >= 0)
            {
                score += 40;
                firstHit = phraseOffset;
            }

            if (turn.Role == RoleUser) score += 10;

            // Prefer higher score; on ties prefer the more recent turn in the conversation.
            if (score > bestScore || (score == bestScore && i > bestSpanIndex))
            {
                bestScore = score;
                bestSpanIndex = i;
                bestAnchorOffset = firstHit == int.MaxValue ? 0 : firstHit;
            }
        }

        if (bestSpanIndex < 0) return null;

        var winning = entry.Spans[bestSpanIndex];
        var winningText = entry.JoinedText.AsSpan(winning.Start, winning.Length);
        var (snippet, highlights) = BuildSnippet(winningText, bestAnchorOffset, tokens);

        return new ConversationContentMatch(
            ConversationId: conversationId,
            TurnSourceIndex: winning.SourceIndex,
            TurnRole: winning.Role,
            Snippet: snippet,
            Highlights: highlights,
            Score: bestScore);
    }

    private static (string Snippet, TextMatchSpan[] Highlights) BuildSnippet(
        ReadOnlySpan<char> turnText,
        int anchorOffset,
        string[] tokens)
    {
        var windowStart = Math.Max(0, anchorOffset - SnippetLeadChars);
        if (windowStart > 0)
        {
            // Try to start on a clean whitespace boundary when nearby so words aren't chopped mid-letter.
            var searchLimit = Math.Min(turnText.Length, windowStart + 14);
            for (var i = windowStart; i < searchLimit; i++)
            {
                if (char.IsWhiteSpace(turnText[i]))
                {
                    windowStart = i + 1;
                    break;
                }
            }
        }

        var windowEnd = Math.Min(turnText.Length, windowStart + SnippetWindowChars);
        var hasPrefix = windowStart > 0;
        var hasSuffix = windowEnd < turnText.Length;

        var sb = new StringBuilder(SnippetWindowChars + 4);
        if (hasPrefix) sb.Append('…');

        var lastWasSpace = false;
        for (var i = windowStart; i < windowEnd; i++)
        {
            var ch = turnText[i];
            if (ch is '\r' or '\n' or '\t' || char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace && sb.Length > (hasPrefix ? 1 : 0))
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                lastWasSpace = false;
            }
        }

        while (sb.Length > (hasPrefix ? 1 : 0) && sb[^1] == ' ') sb.Length--;
        if (hasSuffix) sb.Append('…');

        var snippet = sb.ToString();
        var highlights = CollectHighlights(snippet, tokens);
        return (snippet, highlights);
    }

    private static TextMatchSpan[] CollectHighlights(string snippet, string[] tokens)
    {
        var raw = new List<TextMatchSpan>();
        var span = snippet.AsSpan();

        foreach (var token in tokens)
        {
            if (token.Length == 0) continue;
            var offset = 0;
            while (offset < span.Length)
            {
                var found = span[offset..].IndexOf(token.AsSpan(), StringComparison.OrdinalIgnoreCase);
                if (found < 0) break;
                var start = offset + found;
                raw.Add(new TextMatchSpan(start, token.Length));
                offset = start + token.Length;
            }
        }

        if (raw.Count <= 1) return [.. raw];

        raw.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.Length.CompareTo(a.Length));
        var merged = new List<TextMatchSpan>(raw.Count) { raw[0] };
        for (var i = 1; i < raw.Count; i++)
        {
            var prev = merged[^1];
            var curr = raw[i];
            var prevEnd = prev.Start + prev.Length;
            if (curr.Start <= prevEnd)
            {
                var newEnd = Math.Max(prevEnd, curr.Start + curr.Length);
                merged[^1] = new TextMatchSpan(prev.Start, newEnd - prev.Start);
            }
            else
            {
                merged.Add(curr);
            }
        }

        return [.. merged];
    }

    private static byte[] ReadAllBytesShared(string path)
    {
        // Share read, write, and delete so atomic File.Move(..., overwrite: true) saves on Windows
        // never fail with a sharing violation while background indexing reads the session file.
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var length = stream.Length;
        if (length > Array.MaxLength) throw new IOException("Session is too large to index.");
        var bytes = GC.AllocateUninitializedArray<byte>((int)length);
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static IndexedConversation? TryIndexFile(string id, string path, long lastWriteUtcTicks, long fileLength)
    {
        try
        {
            var bytes = ReadAllBytesShared(path);
            var after = new FileInfo(path);
            var stable = after.Exists
                && after.LastWriteTimeUtc.Ticks == lastWriteUtcTicks
                && after.Length == fileLength;
            var (joined, spans) = ExtractTurnsFromUtf8(bytes);
            // If the file changed mid-read, stamp with 0 so the next sync re-indexes the settled bytes.
            return new IndexedConversation(id, stable ? lastWriteUtcTicks : 0, stable ? fileLength : -1, joined, spans);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (JsonException)
        {
            return new IndexedConversation(id, lastWriteUtcTicks, fileLength, "", []);
        }
    }

    /// <summary>
    /// Streams a raw UTF-8 conversation JSON file and extracts only user/assistant message text and plan titles.
    /// Large tool outputs, arguments, and thinking blocks are skipped without allocating strings.
    /// When a long session exceeds <see cref="MaxIndexedConversationChars"/>, the oldest turns are evicted first
    /// so recent messages remain searchable.
    /// </summary>
    private static (string JoinedText, TurnSpan[] Spans) ExtractTurnsFromUtf8(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });

        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            return ("", []);

        var window = new Queue<(int SourceIndex, byte Role, string Text)>();
        var totalChars = 0;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;

            var isMessages = reader.ValueTextEquals("Messages"u8) || reader.ValueTextEquals("messages"u8);
            if (!reader.Read()) break;

            if (!isMessages || reader.TokenType != JsonTokenType.StartArray)
            {
                reader.Skip();
                continue;
            }

            var turnIndex = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    reader.Skip();
                    turnIndex++;
                    continue;
                }

                var (role, text, planTitle) = ReadTurnSummary(ref reader);
                if (role is RoleUser or RoleAssistant)
                {
                    var combined = CombineTurnText(text, planTitle);
                    if (combined.Length > 0)
                    {
                        if (combined.Length > MaxIndexedTurnChars)
                            combined = combined[..MaxIndexedTurnChars];

                        window.Enqueue((turnIndex, role, combined));
                        totalChars += combined.Length;
                        while (totalChars > MaxIndexedConversationChars && window.Count > 1)
                        {
                            totalChars -= window.Dequeue().Text.Length;
                        }
                    }
                }

                turnIndex++;
            }
        }

        if (window.Count == 0) return ("", []);

        var joined = new StringBuilder(totalChars + window.Count);
        var spans = new TurnSpan[window.Count];
        var i = 0;
        foreach (var (sourceIndex, role, text) in window)
        {
            if (joined.Length > 0) joined.Append('\n');
            var start = joined.Length;
            joined.Append(text);
            spans[i++] = new TurnSpan(sourceIndex, role, start, text.Length);
        }

        return (joined.ToString(), spans);
    }

    private static (byte Role, string? Text, string? PlanTitle) ReadTurnSummary(ref Utf8JsonReader reader)
    {
        byte role = 0;
        // Reader copies bookmark tokens in the same byte buffer. JSON property order is not significant:
        // do not decode text (especially tool output) until the complete turn has supplied its role.
        Utf8JsonReader textToken = default, planToken = default;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;

            var isRole = reader.ValueTextEquals("Role"u8) || reader.ValueTextEquals("role"u8);
            var isText = !isRole && (reader.ValueTextEquals("Text"u8) || reader.ValueTextEquals("text"u8));
            var isPlan = !isRole && !isText && (reader.ValueTextEquals("Plan"u8) || reader.ValueTextEquals("plan"u8));

            if (!reader.Read()) break;

            if (isRole && reader.TokenType == JsonTokenType.String)
            {
                if (reader.ValueTextEquals("user"u8)) role = RoleUser;
                else if (reader.ValueTextEquals("assistant"u8)) role = RoleAssistant;
                else role = 0;
            }
            else if (isText && reader.TokenType == JsonTokenType.String)
            {
                textToken = reader;
            }
            else if (isPlan && reader.TokenType == JsonTokenType.StartObject)
            {
                planToken = reader;
                reader.Skip();
            }
            else
            {
                reader.Skip();
            }
        }

        if (role is not (RoleUser or RoleAssistant)) return default;
        return (role, textToken.TokenType == JsonTokenType.String ? textToken.GetString() : null,
            planToken.TokenType == JsonTokenType.StartObject ? ReadPlanTitle(ref planToken) : null);
    }

    private static string? ReadPlanTitle(ref Utf8JsonReader reader)
    {
        string? title = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            var isTitle = reader.ValueTextEquals("Title"u8) || reader.ValueTextEquals("title"u8);
            if (!reader.Read()) break;
            if (isTitle && reader.TokenType == JsonTokenType.String)
            {
                title = reader.GetString();
            }
            else
            {
                reader.Skip();
            }
        }
        return title;
    }

    private static string CombineTurnText(string? text, string? planTitle)
    {
        var cleanText = text?.Trim() ?? "";
        var cleanPlan = planTitle?.Trim() ?? "";
        if (cleanText.Length == 0) return cleanPlan;
        if (cleanPlan.Length == 0) return cleanText;
        if (cleanText.Contains(cleanPlan, StringComparison.OrdinalIgnoreCase)) return cleanText;
        return cleanPlan + " — " + cleanText;
    }

    private bool TryLoadCache()
    {
        try
        {
            // Writers publish by atomic rename; this handle reads one complete version without blocking purge.
            using var stream = new FileStream(_cachePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            if (reader.ReadUInt32() != CacheMagic || reader.ReadInt32() != CacheVersion) return false;
            var count = reader.ReadInt32();
            if (count < 0 || count > 200_000) return false;

            var loaded = new List<IndexedConversation>(count);
            for (var i = 0; i < count; i++)
            {
                var id = reader.ReadString();
                var ticks = reader.ReadInt64();
                var length = reader.ReadInt64();
                var joined = reader.ReadString();
                var spanCount = reader.ReadInt32();
                if (spanCount < 0 || spanCount > 500_000) return false;

                var spans = new TurnSpan[spanCount];
                for (var j = 0; j < spanCount; j++)
                {
                    var sourceIndex = reader.ReadInt32();
                    var role = reader.ReadByte();
                    var start = reader.ReadInt32();
                    var spanLength = reader.ReadInt32();
                    if (start < 0 || spanLength < 0 || start > joined.Length - spanLength) return false;
                    spans[j] = new TurnSpan(sourceIndex, role, start, spanLength);
                }
                loaded.Add(new IndexedConversation(id, ticks, length, joined, spans));
            }

            lock (_entriesGate)
            {
                foreach (var entry in loaded)
                    if (!_deletedGenerations.ContainsKey(entry.Id)) _entries[entry.Id] = entry;
            }
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { return false; }
    }

    private void TrySaveCacheSnapshot(IndexedConversation[] snapshot, long snapshotGeneration)
    {
        if (snapshot.Length == 0) return;
        try
        {
            // A different Hub can delete a session after we capture this snapshot. Validate the sources
            // under the same per-file lease as purge, so neither the temp nor the published file outlives it.
            using var lease = StateStore.LockFile(_cachePath);
            lock (_entriesGate)
            {
                if (_generation != snapshotGeneration || _purgePending) return;
            }
            if (snapshot.Any(entry => !File.Exists(_store.SessionFilePath(entry.Id)))) return;

            Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
            var tempPath = _cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new BinaryWriter(stream, Encoding.UTF8))
                {
                    writer.Write(CacheMagic);
                    writer.Write(CacheVersion);
                    writer.Write(snapshot.Length);
                    foreach (var entry in snapshot)
                    {
                        writer.Write(entry.Id);
                        writer.Write(entry.LastWriteUtcTicks);
                        writer.Write(entry.FileLength);
                        writer.Write(entry.JoinedText);
                        writer.Write(entry.Spans.Length);
                        foreach (var span in entry.Spans)
                        {
                            writer.Write(span.SourceIndex);
                            writer.Write(span.Role);
                            writer.Write(span.Start);
                            writer.Write(span.Length);
                        }
                    }
                }

                File.Move(tempPath, _cachePath, overwrite: true);
            }
            finally { File.Delete(tempPath); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            // A failed cache write does not affect the searchable in-memory snapshot.
        }
    }
}
