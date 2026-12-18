using AxmolHub.Core;
using AxmolHub.Agent;
using Microsoft.Extensions.AI;

internal static class AiWebSearchChecks
{
    internal static async Task RunAsync(string root, string[] args)
    {
        // ── Server-side search of its own: the verdict table, the bytes on both wires, kept in the transcript but not
        //    on the wire ──
        // Not one real network request: both bridges are answered on 127.0.0.1 by a recording handler. The assertions
        // here read the **bytes that were serialised out**, not what Hub intended to send — a hosted tool's declaration
        // is exactly the thing nobody notices when it sends the wrong field, and the field names Core's table predicts
        // must share one source with the names the bridge actually writes, otherwise "what we declared" and "what the
        // gateway received" would become two assertions that can each lie.
        var declared = new List<string>
        {
            ProviderServerTools.WebSearch
        };
        var chatOn = WebSearchHosted.Decide(declared, ModelProtocols.Chat, true);
        var responsesOn = WebSearchHosted.Decide(declared, ModelProtocols.Responses, true);
        var geminiOn = WebSearchHosted.Decide(declared, ModelProtocols.Gemini, true);
        var switched = WebSearchHosted.Decide(declared, ModelProtocols.Chat, false);
        var ask = WebSearchHosted.Decide(declared, ModelProtocols.Chat, true);
        var plan = WebSearchHosted.Decide(declared, ModelProtocols.Chat, true);
        var silent = WebSearchHosted.Decide([], ModelProtocols.Chat, true);
        var openAiOAuth = new ModelProvider
        {
            Id = "openai",
            Credential = new ProviderCredential
            {
                AuthKind = "openaiOAuth",
                Secret = "fixture"
            },
        };
        var openAiApiKey = new ModelProvider
        {
            Id = "openai",
            Credential = new ProviderCredential
            {
                AuthKind = "apiKey",
                Secret = "fixture"
            },
        };
        var oauthSearch = WebSearchHosted.DecideForProvider(openAiOAuth, ModelProtocols.Responses, true);
        var oauthOff = WebSearchHosted.DecideForProvider(openAiOAuth, ModelProtocols.Responses, false);
        var oauthWrongWire = WebSearchHosted.DecideForProvider(openAiOAuth, ModelProtocols.Chat, true);
        var apiKeySearch = WebSearchHosted.DecideForProvider(openAiApiKey, ModelProtocols.Responses, true);
        if (chatOn.Verdict != WebSearchHostedVerdict.On || chatOn.WireField != WebSearchHosted.ChatWireField || responsesOn.Verdict != WebSearchHostedVerdict.On || responsesOn.WireField != WebSearchHosted.ResponsesWireField || geminiOn.Verdict != WebSearchHostedVerdict.On || geminiOn.WireField != WebSearchHosted.GoogleSearchWireField || switched.Verdict != WebSearchHostedVerdict.SwitchedOff || ask.Verdict != WebSearchHostedVerdict.On || plan.Verdict != WebSearchHostedVerdict.On || silent.Verdict != WebSearchHostedVerdict.NotDeclared || oauthSearch.Verdict != WebSearchHostedVerdict.On || oauthSearch.WireField != WebSearchHosted.ResponsesWireField || oauthOff.Verdict != WebSearchHostedVerdict.SwitchedOff || oauthWrongWire.Verdict != WebSearchHostedVerdict.NotDeclared || apiKeySearch.Verdict != WebSearchHostedVerdict.NotDeclared)
            throw new Exception("The hosted-search decision table answered one of its three questions wrong.");
        Console.WriteLine("PASS: hosted search requires opt-in; OpenAI OAuth gets Responses search while API keys and other routes stay explicit.");
        // Each refusal has to say what would change it, because the ordinary failure of this feature is silence: the
        // person sees no search and nothing on screen ever claimed one was possible.
        if (!WebSearchHosted.Explain(silent).Contains("serverTools", StringComparison.Ordinal) || !WebSearchHosted.Explain(switched).Contains("设置", StringComparison.Ordinal))
            throw new Exception("A hosted-search refusal did not name the thing that would have to change.");
        Console.WriteLine("PASS: each refusal points at the provider capability or the separate search switch.");
        // Ordinal, because the kind string is what the service looks up: a case-folded match would let a manifest
        // claim Web_Search, send it, and get nothing back — a bug with no error message anywhere.
        if (ProviderServerTools.DeclaresWebSearch(["Web_Search"]) || ProviderServerTools.DeclaresWebSearch(null) || !ProviderServerTools.DeclaresWebSearch([ProviderServerTools.WebSearch]))
            throw new Exception("The server-tool kind matched by something other than an ordinal string.");
        Console.WriteLine("PASS: the server-tool kind matches by ordinal, since it goes on the wire verbatim.");
        // Only presets whose native search grounding has been wired (currently google-gemini) may declare
        // serverTools in the shipped catalog; every other preset stays explicit opt-in.
        var sawGeminiHostedSearch = false;
        foreach (var preset in AiProviderManifest.Load())
        {
            if (preset.Id == "google-gemini")
            {
                if (!preset.ServerTools.SequenceEqual([ProviderServerTools.WebSearch]))
                    throw new Exception($"The google-gemini preset must declare only web_search, saw ({string.Join(", ", preset.ServerTools)}).");
                sawGeminiHostedSearch = true;
            }
            else if (preset.ServerTools.Count > 0)
            {
                throw new Exception($"The preset '{preset.Id}' declares serverTools ({string.Join(", ", preset.ServerTools)}) " + "while no gateway has been measured honouring them.");
            }
        }
        if (!sawGeminiHostedSearch)
            throw new Exception("The google-gemini preset was missing from the shipped catalog.");

        Console.WriteLine("PASS: only google-gemini declares hosted web_search by default; all other shipped presets declare none.");
        static ModelProvider WireLine(string protocol, bool declares) => new()
        {
            IsCustom = true,
            Name = "Wire fixture",
            BaseUrl = protocol switch
            {
                ModelProtocols.Responses => "http://127.0.0.1:9/responses",
                ModelProtocols.Gemini => "http://127.0.0.1:9/v1beta",
                _ => "http://127.0.0.1:9/v1",
            },
            Protocol = protocol == ModelProtocols.Gemini ? ModelProtocols.Gemini : null,
            Model = "m",
            ServerTools = declares ? [ProviderServerTools.WebSearch] : [],
            ModelCapabilities = new Dictionary<string, ModelCapabilities>(StringComparer.Ordinal)
            {
                ["m"] = new ModelCapabilities
                {
                    EndpointTypes = [protocol],
                },
            },
        };
        async Task<string> BodyFor(ModelProvider provider, ChatOptions options, IEnumerable<ChatMessage> messages)
        {
            var recorder = new WireRecorder();
            // The production factory, with the transport seam a real caller never passes: what is asserted below is
            // the JSON the shipped bridge wrote, not a description of it.
            var client = ChatClientFactory.Create(provider, "m", null, null, recorder);
            try
            {
                await client.GetResponseAsync(messages.ToList(), options);
            }
            catch (Exception ex)
            {
                throw new Exception($"The fixture call to the {provider.BaseUrl} bridge threw " + $"{ex.GetType().Name}: {ex.Message}");
            }

            return recorder.Body;
        }

        ChatOptions WithDeclaration(bool functionToo) => new()
        {
            Tools = functionToo ? [..new AITool[]
            {
                AIFunctionFactory.Create(() => Task.FromResult("page"), new AIFunctionFactoryOptions { Name = "web_fetch", Description = "read one page" }),
                new HostedWebSearchTool(),
            }

            ] : [new HostedWebSearchTool()],
        };
        var question = new List<ChatMessage>
        {
            new(ChatRole.User, "3.1 出了什么")
        };
        // The needles below come from the decision table's own prediction, not from a second copy of the literal.
        // That is what makes "we declared it" and "the bridge sent it" one statement: renaming
        // `WebSearchHosted.ResponsesWireField` to a field no bridge writes used to leave all eleven cells green,
        // because the table compared the claim against itself and the byte cell had its own string to look for.
        static string PredictedNeedle(string field)
        {
            var split = field.IndexOf('=', StringComparison.Ordinal);
            if (split < 0)
                return $"\"{field}\":{{";
            var key = field[(field.IndexOf(".", StringComparison.Ordinal) + 1)..split];
            return $"{{\"{key}\":\"{field[(split + 1)..]}\"}}";
        }

        var chatBody = await BodyFor(WireLine(ModelProtocols.Chat, true), WithDeclaration(true), question);
        if (!chatBody.Contains(PredictedNeedle(chatOn.WireField), StringComparison.Ordinal) || !chatBody.Contains("\"name\":\"web_fetch\"", StringComparison.Ordinal))
            throw new Exception($"The chat bridge did not put the declaration where the table says it goes " + $"(predicted {chatOn.WireField}, looking for {PredictedNeedle(chatOn.WireField)}). Body: {chatBody}");
        Console.WriteLine("PASS: on the chat line the declaration lands in web_search_options, beside the function tools.");
        var responsesBody = await BodyFor(WireLine(ModelProtocols.Responses, true), WithDeclaration(true), question);
        if (responsesBody.Contains("\"prompt_cache_key\"", StringComparison.Ordinal))
            throw new Exception("A standalone Responses call generated a cache key without a session.");
        if (!responsesBody.Contains(PredictedNeedle(responsesOn.WireField), StringComparison.Ordinal) || !responsesBody.Contains("\"name\":\"web_fetch\"", StringComparison.Ordinal))
            throw new Exception($"The responses bridge did not add the tool entry the table predicts " + $"(predicted {responsesOn.WireField}, looking for {PredictedNeedle(responsesOn.WireField)}). " + $"Body: {responsesBody}");
        Console.WriteLine("PASS: on the responses line it lands as a tools[] entry beside the function definitions.");
        var geminiBody = await BodyFor(WireLine(ModelProtocols.Gemini, true), WithDeclaration(true), question);
        if (!geminiBody.Contains("\"googleSearch\":{", StringComparison.Ordinal)
            || !geminiBody.Contains("\"functionDeclarations\"", StringComparison.Ordinal)
            || !geminiBody.Contains("\"name\":\"web_fetch\"", StringComparison.Ordinal)
            || !geminiBody.Contains("\"includeServerSideToolInvocations\":true", StringComparison.Ordinal))
            throw new Exception($"The Gemini native bridge did not combine googleSearch, functionDeclarations, and includeServerSideToolInvocations. Body: {geminiBody}");
        Console.WriteLine("PASS: on the Gemini native line it lands in tools[].googleSearch beside functionDeclarations with includeServerSideToolInvocations.");
        var quietBody = await BodyFor(WireLine(ModelProtocols.Chat, false), new ChatOptions { Tools = [AIFunctionFactory.Create(() => Task.FromResult("page"), new AIFunctionFactoryOptions { Name = "web_fetch", Description = "read one page" })], }, question);
        if (quietBody.Contains("web_search", StringComparison.OrdinalIgnoreCase))
            throw new Exception($"An undeclared provider still sent a search field: {quietBody}");
        Console.WriteLine("PASS: a provider that declares nothing sends neither field on either wire.");
        // The half that decides the transcript design. Feeding the item back is what "preserve it verbatim for replay"
        // would mean, and it was measured on both bridges: the chat line serializes the assistant message as an empty
        // content string — losing the item *and* the text of that turn — and the responses line drops the message from
        // input altogether. Neither throws, which is the reason Hub records the fact instead of replaying it.
        var replay = new List<ChatMessage>
        {
            new(ChatRole.User, "3.1 出了什么"),
            new(ChatRole.Assistant, [new WebSearchToolCallContent("ws-1") { Queries = ["axmol 3.1"] }]),
            new(ChatRole.Assistant, [new WebSearchToolResultContent("ws-1") { Outputs = [new UriContent("https://axmol.dev/blog")], }]),
            new(ChatRole.Assistant, "答案是 3.1.2"),
        };
        var replayChat = await BodyFor(WireLine(ModelProtocols.Chat, true), WithDeclaration(false), replay);
        var replayResponses = await BodyFor(WireLine(ModelProtocols.Responses, true), WithDeclaration(false), replay);
        if (replayChat.Contains("axmol.dev/blog", StringComparison.Ordinal) || replayResponses.Contains("axmol.dev/blog", StringComparison.Ordinal))
            throw new Exception("A replayed search item reached the body after all; the record-only design needs rethinking.");
        if (!replayChat.Contains("{\"role\":\"assistant\",\"content\":\"\"}", StringComparison.Ordinal))
            throw new Exception("The measured chat-line corruption (an emptied assistant message) is the premise of the " + "record-only design; if the bridge changed, the premise and this cell both have to be re-read.");
        Console.WriteLine("PASS: a search item replayed in history reaches neither wire, and the emptied assistant " + "message that made it record-only is still what the chat bridge does.");
        // Hub's own boundary: the stored field is read by the view, never by the request builder. Asserted next to the
        // bridge measurement so the two halves of "record, do not replay" cannot drift apart.
        var storedTurn = new ChatTurn(ChatRoles.Assistant, "答案是 3.1.2", DateTimeOffset.Now)
        {
            WebSearch = new ServerSearchLog([new ServerSearchNotice("ws-1", ["axmol 3.1"], ["https://axmol.dev/blog"], false)]).ToStored()!,
        };
        var boundary = ChatPipeline.ToChatMessage(storedTurn);
        if (boundary.Contents.Count != 1 || boundary.Text.Contains("axmol.dev/blog", StringComparison.Ordinal))
            throw new Exception("The request boundary leaked the search record into the message.");
        Console.WriteLine("PASS: the request boundary carries the reply and none of the search record beside it.");
        var log = new ServerSearchLog([new ServerSearchNotice("ws-1", ["第一个查询"], ["https://a.test/one", "https://b.test"], false), new ServerSearchNotice("ws-2", ["第一个查询", "第二个查询"], ["https://a.test/one"], false), ]);
        var round = ServerSearchLog.Read(log.ToStored()!);
        if (round.Entries.Count != 2 || round.Queries().Count != 2 || round.Sources().Count != 2 || round.Sources()[0] != "https://a.test/one" || round.Queries()[1] != "第二个查询")
            throw new Exception("The search record did not round-trip, or lost the order the endpoint reported.");
        if (new ServerSearchLog([]).ToStored()is not null || ServerSearchLog.Read(null).IsEmpty != true || ServerSearchLog.Read("{ not json").IsEmpty != true)
            throw new Exception("An empty or unreadable search record was stored, or read back as something to show.");
        Console.WriteLine("PASS: two searches in one reply keep both queries and de-duplicate sources in order; " + "nothing worth showing stores nothing and unreadable JSON reads as no searches.");
        // An older conversation file has no such key at all, and has to keep loading — the field is nullable precisely
        // so a session written before server-side tools existed is not a migration.
        var legacyRoot = Path.Combine(root, "web-search-legacy");
        var legacySessions = Path.Combine(legacyRoot, "ai", "sessions");
        Directory.CreateDirectory(legacySessions);
        File.WriteAllText(Path.Combine(legacySessions, "old.json"), """{"Id":"old","Title":"旧会话","Messages":[{"Role":"user","Text":"看过的一问","At":"2026-01-01T00:00:00+08:00"},""" + """{"Role":"assistant","Text":"一答","At":"2026-01-01T00:00:05+08:00"}]}""");
        var legacy = new ConversationStore(legacyRoot).Load("old");
        if (legacy is null || legacy.Messages.Count != 2 || legacy.Messages[1].WebSearch is not null)
            throw new Exception("A conversation written before the search field existed did not load, or invented a record.");
        new ConversationStore(legacyRoot).Save(legacy);
        if (new ConversationStore(legacyRoot).Load("old")?.Messages[1].WebSearch is not null)
            throw new Exception("Saving an old conversation gave it an empty search record.");
        Directory.Delete(legacyRoot, recursive: true);
        Console.WriteLine("PASS: a session file written before this field existed still loads, and saving it back " + "adds no search record.");
        // The recorder that exists to answer "what actually went out" is only worth keeping if a later launch cannot
        // overwrite it. Pair numbers restart at one in every process, so a shared directory quietly replaced the
        // evidence of a failure with another launch's request — measured on 2026-10-21, when a failure was recorded and
        // gone by the time it was read (83 index lines against 36 pairs on disk). One folder per launch, plus a time on
        // every index line so a log line can be matched to the pair it belongs to.
        var wireRoot = Path.Combine(root, "wire-launch");
        WireLog.Directory = wireRoot;
        try
        {
            WireLog.TryWrite("0001.request.json", "{}");
            WireLog.TryAppendIndex("0001 completions tools=0");
            var launches = Directory.GetDirectories(wireRoot);
            if (launches.Length != 1 || !File.Exists(Path.Combine(launches[0], "0001.request.json")))
                throw new Exception("The wire recording did not get a folder of its own per launch: " + $"{(launches.Length == 0 ? "nothing was written" : string.Join(", ", launches))}.");
            var indexLine = File.ReadAllLines(Path.Combine(launches[0], "index.log")).Single();
            var space = indexLine.IndexOf(' ', StringComparison.Ordinal);
            if (space <= 0 || !DateTimeOffset.TryParse(indexLine[..space], out _))
                throw new Exception($"A wire index line carries no timestamp to match a failure against: 「{indexLine}」");
        }
        finally
        {
            WireLog.Directory = null;
            if (Directory.Exists(wireRoot))
                Directory.Delete(wireRoot, recursive: true);
        }

        Console.WriteLine("PASS: the wire recording lands in one folder per launch, and every index line is timestamped.");
        await RunLocalMultiProviderChecksAsync(root);
        return;
    }

    private static async Task RunLocalMultiProviderChecksAsync(string root)
    {
        // Preference normalization and persistence round-trip (unknown / retired values fall back to auto).
        if (WebSearchProviders.Normalize(null) != WebSearchProviders.Auto
            || WebSearchProviders.Normalize("unknown-provider") != WebSearchProviders.Auto
            || WebSearchProviders.Normalize("  TAVILY ") != WebSearchProviders.Tavily
            || WebSearchProviders.Normalize("Exa") != WebSearchProviders.Exa
            || WebSearchProviders.Normalize("tinyfish") != WebSearchProviders.TinyFish
            || WebSearchProviders.Normalize("PARALLEL") != WebSearchProviders.Parallel)
            throw new Exception("WebSearchProviders.Normalize did not normalize provider ids as expected.");

        var prefsPath = Path.Combine(root, "web-search-provider-prefs.json");
        try
        {
            File.WriteAllText(prefsPath, """{"WebSearchProvider":"unknown-provider"}""");
            if (new PreferencesStore(prefsPath).Load().WebSearchProvider != WebSearchProviders.Auto)
                throw new Exception("An unknown/retired WebSearchProvider did not normalize back to auto.");
            File.WriteAllText(prefsPath, """{"WebSearchProvider":"exa"}""");
            if (new PreferencesStore(prefsPath).Load().WebSearchProvider != WebSearchProviders.Exa)
                throw new Exception("A valid WebSearchProvider did not round-trip through PreferencesStore.");
        }
        finally
        {
            if (File.Exists(prefsPath)) File.Delete(prefsPath);
        }
        Console.WriteLine("PASS: local web search provider preference normalizes unknown values to auto and round-trips valid ids.");

        // BYOK credentials stay in ISecretStore and surface into SensitiveValues for redaction.
        var secretStore = new MemorySecretStore();
        var creds = new WebSearchCredentials(secretStore);
        creds.SaveApiKey(WebSearchProviders.Tavily, "tvly-SECRET-KEY-123");
        if (!creds.HasApiKey(WebSearchProviders.Tavily)
            || creds.ReadApiKey(WebSearchProviders.Tavily) != "tvly-SECRET-KEY-123"
            || !creds.SensitiveValues().Contains("tvly-SECRET-KEY-123", StringComparer.Ordinal))
            throw new Exception("WebSearchCredentials did not persist or expose saved BYOK API key.");
        creds.DeleteApiKey(WebSearchProviders.Tavily);
        if (creds.HasApiKey(WebSearchProviders.Tavily) || creds.SensitiveValues().Count != 0)
            throw new Exception("WebSearchCredentials did not remove deleted BYOK API key.");
        Console.WriteLine("PASS: local web search BYOK keys store through ISecretStore and feed SecretRedaction.");

        // Format prints standalone Relevance (Tavily) while keeping Authority+Relevance (DeepSeek) intact.
        var formatted = LocalWebSearch.Format([
            new LocalSearchHit("Axmol Docs", "https://axmol.dev/docs", "Engine guide", Site: "axmol.dev", Date: "2026-06-01", Relevance: 0.94),
            new LocalSearchHit("DeepSeek Hit", "https://example.com/a", "Summary", Authority: 5, Relevance: 0.88),
        ]);
        if (!formatted.Contains("Site: axmol.dev", StringComparison.Ordinal)
            || !formatted.Contains("Date: 2026-06-01", StringComparison.Ordinal)
            || !formatted.Contains("Relevance: 0.94", StringComparison.Ordinal)
            || !formatted.Contains("Authority: 5; relevance: 0.88", StringComparison.Ordinal))
            throw new Exception($"LocalWebSearch.Format did not render expected metadata:\n{formatted}");

        // Scripted zero-network WebBridge.Post for Tavily & Exa protocol + failover + cooldown checks.
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var router = new LocalWebSearchRouter(clock: () => now);
        var requests = new List<PostRequest>();
        var queue = new Queue<Func<PostRequest, FetchResponse>>();
        var selectedMode = WebSearchProviders.Auto;

        var web = new WebBridge(
            () => true,
            (_, _) => throw new InvalidOperationException("Local web search must use POST, not GET."),
            (post, _) =>
            {
                requests.Add(post);
                if (queue.Count == 0)
                    throw new InvalidOperationException("Scripted POST queue ran out of responses.");
                return Task.FromResult(queue.Dequeue()(post));
            });

        FetchResponse JsonResponse(int status, string json, TimeSpan? retryAfter = null)
            => new(status, "application/json", null, new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)), retryAfter);
        FetchResponse SseResponse(int status, string sse)
            => new(status, "text/event-stream", null, new MemoryStream(System.Text.Encoding.UTF8.GetBytes(sse)));

        var tavilyOk = """
            {"results":[{"title":"Axmol 3","url":"https://axmol.dev/","content":"Modern C++ game engine","score":0.91,"published_date":"2026-10-01"}]}
            """;
        var exaSseOk = "event: message\n"
            + "data: {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"content\":[{\"type\":\"text\",\"text\":"
            + "\"Title: axmolengine/axmol\\nURL: https://github.com/axmolengine/axmol\\nPublished: 2026-11-01\\nAuthor: N/A\\n"
            + "Highlights:\\nC++23 cross-platform engine.\\nTitle: Not a split because no URL follows\\nStill same hit.\"}]}}\n\n";
        var exaJsonOk = """
            {"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"Title: Exa JSON Hit\nURL: https://example.org/exa\nPublished: N/A\nHighlights:\nClean JSON MCP response."}]}}
            """;

        WorkspaceTools MakeTools(IReadOnlyList<string>? extraSecrets = null)
            => new(new WorkspaceToolScope(null, new WorkspaceGuards(null, []), null, "search-check",
                extraSecrets ?? creds.SensitiveValues(), null, Web: web)
            {
                LocalSearchAllowed = () => true,
                LocalSearch = new LocalWebSearchHost(() => selectedMode, creds.ReadApiKey, router),
            });

        // 1) Tavily keyless happy path
        queue.Enqueue(_ => JsonResponse(200, tavilyOk));
        var r1 = await MakeTools().SearchWeb("axmol engine");
        if (requests.Count != 1
            || requests[0].Target != TavilySearchProvider.Endpoint
            || requests[0].Headers?.GetValueOrDefault("X-Tavily-Access-Mode") != "keyless"
            || !r1.Contains("https://axmol.dev/", StringComparison.Ordinal)
            || !r1.Contains("Relevance: 0.91", StringComparison.Ordinal))
            throw new Exception($"Tavily keyless search failed:\n{r1}");

        // 2) Tavily HTTP 432 (quota exhausted) -> immediate failover to Exa SSE + cooldown skips Tavily on next call
        requests.Clear();
        queue.Enqueue(_ => JsonResponse(432, """{"detail":"plan limit exceeded"}"""));
        queue.Enqueue(_ => SseResponse(200, exaSseOk));
        var r2 = await MakeTools().SearchWeb("axmol cmake");
        if (requests.Count != 2
            || requests[0].Target != TavilySearchProvider.Endpoint
            || requests[1].Target != ExaSearchProvider.Endpoint
            || !requests[1].Body.Contains("web_search_exa", StringComparison.Ordinal)
            || !r2.Contains("https://github.com/axmolengine/axmol", StringComparison.Ordinal)
            || !r2.Contains("Date: 2026-11-01", StringComparison.Ordinal)
            || !r2.Contains("Still same hit.", StringComparison.Ordinal)
            || !router.IsInCooldown(WebSearchProviders.Tavily))
            throw new Exception($"Tavily 432 -> Exa SSE failover failed:\n{r2}");

        // Next call while Tavily is cooled down goes straight to Exa (and validates plain application/json MCP response).
        requests.Clear();
        queue.Enqueue(_ => JsonResponse(200, exaJsonOk));
        var r3 = await MakeTools().SearchWeb("axmol lua");
        if (requests.Count != 1 || requests[0].Target != ExaSearchProvider.Endpoint
            || !r3.Contains("https://example.org/exa", StringComparison.Ordinal))
            throw new Exception($"Cooldown did not bypass cooled-down Tavily:\n{r3}");

        // 3) Advance clock past 30m quota cooldown -> Tavily is eligible again; test 429 Retry-After, 402, 403, 500, MCP isError
        now = now.AddMinutes(31);
        if (router.IsInCooldown(WebSearchProviders.Tavily))
            throw new Exception("Tavily cooldown did not expire after 31 minutes.");

        foreach (var status in new[] { 429, 402, 403, 500 })
        {
            router.ResetCooldown();
            requests.Clear();
            queue.Enqueue(_ => JsonResponse(status, """{"detail":"failed"}""", status == 429 ? TimeSpan.FromMinutes(4) : null));
            queue.Enqueue(_ => JsonResponse(200, exaJsonOk));
            var failover = await MakeTools().SearchWeb($"query-{status}");
            if (requests.Count != 2 || !failover.Contains("https://example.org/exa", StringComparison.Ordinal)
                || !router.IsInCooldown(WebSearchProviders.Tavily))
                throw new Exception($"HTTP {status} did not cool down Tavily and fail over to Exa:\n{failover}");
        }

        // 3b) Full 4-provider chain: Tavily (cooled down) -> Exa MCP isError -> TinyFish keyless -> Parallel keyless
        var tinyFishOk = """
            {"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"{\"results\":[{\"title\":\"TinyFish Hit\",\"url\":\"https://docs.axmol.dev/tf\",\"snippet\":\"Fast agent search\",\"site_name\":\"docs.axmol.dev\"}]}"}]}}
            """;
        var parallelOk = """
            {"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"{\"results\":[{\"title\":\"Parallel Hit\",\"url\":\"https://axmol.dev/parallel\",\"publish_date\":\"2026-11-15\",\"excerpts\":[\"First excerpt.\",\"Second excerpt.\"]}]}"}]}}
            """;

        string? recordedProvider = null;
        WorkspaceTools MakeTrackedTools() => new(new WorkspaceToolScope(null, new WorkspaceGuards(null, []), null,
            "search-check", creds.SensitiveValues(), null, Web: web)
        {
            LocalSearchAllowed = () => true,
            LocalSearch = new LocalWebSearchHost(() => selectedMode, creds.ReadApiKey, router),
            RecordSearchProvider = name => recordedProvider = name,
        });

        // Tavily is still in cooldown from 500 above -> Exa fails via MCP isError -> TinyFish succeeds keyless.
        requests.Clear();
        queue.Enqueue(_ => JsonResponse(200, """{"jsonrpc":"2.0","id":1,"result":{"isError":true,"content":[{"type":"text","text":"Rate limit exceeded (429)"}]}}"""));
        queue.Enqueue(_ => JsonResponse(200, tinyFishOk));
        var tinyFishResult = await MakeTrackedTools().SearchWeb("axmol tinyfish", "Find Axmol docs");
        if (requests.Count != 2
            || requests[0].Target != ExaSearchProvider.Endpoint
            || requests[1].Target != TinyFishSearchProvider.Endpoint
            || requests[1].Headers?.GetValueOrDefault("X-TinyFish-Access-Mode") != "keyless"
            || !requests[1].Body.Contains("Find Axmol docs", StringComparison.Ordinal)
            || !tinyFishResult.Contains("https://docs.axmol.dev/tf", StringComparison.Ordinal)
            || recordedProvider != "TinyFish"
            || !router.IsInCooldown(WebSearchProviders.Exa))
            throw new Exception($"Exa isError -> TinyFish failover failed:\n{tinyFishResult}");

        // TinyFish hits 403 -> Parallel succeeds keyless and joins excerpts[].
        requests.Clear();
        queue.Enqueue(_ => JsonResponse(403, """{"error":"proxy blocked"}"""));
        queue.Enqueue(_ => JsonResponse(200, parallelOk));
        var parallelResult = await MakeTrackedTools().SearchWeb("axmol parallel", "Check Axmol releases");
        if (requests.Count != 2
            || requests[0].Target != TinyFishSearchProvider.Endpoint
            || requests[1].Target != ParallelSearchProvider.Endpoint
            || !requests[1].Body.Contains("Check Axmol releases", StringComparison.Ordinal)
            || !parallelResult.Contains("https://axmol.dev/parallel", StringComparison.Ordinal)
            || !parallelResult.Contains("First excerpt.", StringComparison.Ordinal)
            || !parallelResult.Contains("Date: 2026-11-15", StringComparison.Ordinal)
            || recordedProvider != "Parallel"
            || !router.IsInCooldown(WebSearchProviders.TinyFish))
            throw new Exception($"TinyFish 403 -> Parallel failover failed:\n{parallelResult}");

        // Parallel fails too -> all 4 providers are now in cooldown; next call refuses with zero requests.
        requests.Clear();
        queue.Enqueue(_ => JsonResponse(429, """{"error":"rate limited"}"""));
        var allFailed = await MakeTrackedTools().SearchWeb("all-down");
        if (!allFailed.StartsWith("Refused:", StringComparison.Ordinal) || !router.IsInCooldown(WebSearchProviders.Parallel))
            throw new Exception($"All-provider failure did not refuse and cool down Parallel:\n{allFailed}");
        requests.Clear();
        var allCooling = await MakeTrackedTools().SearchWeb("still-cooling");
        if (requests.Count != 0 || !allCooling.StartsWith("Refused:", StringComparison.Ordinal))
            throw new Exception($"All-cooldown state still sent a request or failed to refuse:\n{allCooling}");

        // Explicit TinyFish BYOK sends X-API-Key; explicit Parallel BYOK sends x-api-key.
        router.ResetCooldown();
        selectedMode = WebSearchProviders.TinyFish;
        creds.SaveApiKey(WebSearchProviders.TinyFish, "tf-BYOK-SECRET-111");
        requests.Clear();
        queue.Enqueue(_ => JsonResponse(200, tinyFishOk));
        _ = await MakeTrackedTools().SearchWeb("tf byok");
        if (requests.Count != 1 || requests[0].Headers?.GetValueOrDefault("X-API-Key") != "tf-BYOK-SECRET-111")
            throw new Exception("TinyFish BYOK did not send X-API-Key header.");
        creds.DeleteApiKey(WebSearchProviders.TinyFish);

        selectedMode = WebSearchProviders.Parallel;
        creds.SaveApiKey(WebSearchProviders.Parallel, "par-BYOK-SECRET-222");
        requests.Clear();
        queue.Enqueue(_ => JsonResponse(200, parallelOk));
        _ = await MakeTrackedTools().SearchWeb("parallel byok");
        if (requests.Count != 1 || requests[0].Headers?.GetValueOrDefault("x-api-key") != "par-BYOK-SECRET-222")
            throw new Exception("Parallel BYOK did not send x-api-key header.");
        creds.DeleteApiKey(WebSearchProviders.Parallel);
        selectedMode = WebSearchProviders.Auto;

        // 4) BYOK priority in Auto mode + header verification + secret redaction on error
        router.ResetCooldown();
        creds.SaveApiKey(WebSearchProviders.Exa, "exa-BYOK-SECRET-999");
        requests.Clear();
        queue.Enqueue(_ => JsonResponse(200, exaJsonOk));
        var byokFirst = await MakeTools().SearchWeb("byok priority");
        if (requests.Count != 1
            || requests[0].Target != ExaSearchProvider.Endpoint
            || requests[0].Headers?.GetValueOrDefault("x-api-key") != "exa-BYOK-SECRET-999"
            || !byokFirst.Contains("https://example.org/exa", StringComparison.Ordinal))
            throw new Exception($"Auto mode did not prioritize BYOK Exa or pass x-api-key:\n{byokFirst}");

        // Explicit Tavily mode with BYOK key sends Bearer header and does NOT fail over to Exa on error; redacts key.
        selectedMode = WebSearchProviders.Tavily;
        creds.SaveApiKey(WebSearchProviders.Tavily, "tvly-BYOK-SECRET-777");
        requests.Clear();
        queue.Enqueue(_ => throw new HttpRequestException("rejected token tvly-BYOK-SECRET-777"));
        var explicitFail = await MakeTools().SearchWeb("explicit tavily");
        if (requests.Count != 1
            || requests[0].Target != TavilySearchProvider.Endpoint
            || requests[0].Headers?.GetValueOrDefault("Authorization") != "Bearer tvly-BYOK-SECRET-777"
            || !explicitFail.StartsWith("Refused:", StringComparison.Ordinal)
            || explicitFail.Contains("tvly-BYOK-SECRET-777", StringComparison.Ordinal)
            || !explicitFail.Contains(SecretRedaction.Marker, StringComparison.Ordinal))
            throw new Exception($"Explicit Tavily mode failed header, isolation, or redaction check:\n{explicitFail}");

        // Tool preview redacts sensitive query tokens and names the selected route.
        var preview = ToolPreviews.PreviewFor(ToolNames.WebSearch,
            """{"query":"check tvly-BYOK-SECRET-777"}""",
            new WorkspaceToolScope(null, new WorkspaceGuards(null, []), null, "preview",
                creds.SensitiveValues(), null, Web: web)
            {
                LocalSearchAllowed = () => true,
                LocalSearch = new LocalWebSearchHost(() => WebSearchProviders.Auto, creds.ReadApiKey, router),
            });
        if (!preview.Contains("Auto (Tavily → Exa → TinyFish → Parallel)", StringComparison.Ordinal)
            || preview.Contains("tvly-BYOK-SECRET-777", StringComparison.Ordinal)
            || !preview.Contains(SecretRedaction.Marker, StringComparison.Ordinal))
            throw new Exception($"web_search preview did not show route or redact secrets:\n{preview}");

        Console.WriteLine("PASS: Tavily + Exa + TinyFish + Parallel keyless/BYOK protocols, SSE/JSON MCP parsing, 4-provider cooldown failover, and redaction all verified.");

        var allowlist = WebDomainAllowlist.Parse("*.axmol.dev, https://docs.github.com/en, invalid, 127.0.0.1");
        if (!allowlist.SequenceEqual(["axmol.dev", "docs.github.com"], StringComparer.Ordinal)
            || !WebDomainAllowlist.IsAllowedUrl("https://docs.axmol.dev/manual", allowlist)
            || WebDomainAllowlist.IsAllowedUrl("https://secret@axmol.dev/hub", allowlist)
            || WebDomainAllowlist.IsAllowedUrl("https://evilaxmol.dev/hub", allowlist)
            || WebDomainAllowlist.IsAllowedUrl("http://axmol.dev/hub", allowlist)
            || !WebDomainAllowlist.IsAllowedFetchJson("""{"url":"https://docs.axmol.dev/api"}""", allowlist)
            || WebDomainAllowlist.IsAllowedFetchJson("""{"url":"https://docs.axmol.dev/api","target":"https://example.com"}""", allowlist)
            || WebDomainAllowlist.IsAllowedFetchJson("""{"urls":["https://docs.axmol.dev/api"]}""", allowlist))
            throw new Exception("WebDomainAllowlist did not enforce exact/subdomain public-HTTPS matching.");

        var hops = 0;
        var redirectBridge = new WebBridge(() => true, (req, _) =>
        {
            hops++;
            return Task.FromResult(req.Target.Host == "axmol.dev"
                ? new FetchResponse(302, "text/plain", new Uri("https://untrusted.example.com/x"), Stream.Null)
                : new FetchResponse(200, "text/plain", null, new MemoryStream("ok"u8.ToArray())));
        });
        var autoScope = new WorkspaceToolScope(null, new WorkspaceGuards(null, []), null, "rg", [], null, Web: redirectBridge)
            { RequireNetworkApproval = () => true, WebAllowedDomains = () => allowlist };
        var blocked = await new WorkspaceTools(autoScope).FetchWebPage("https://axmol.dev/start");
        var followed = await new WorkspaceTools(autoScope with { ApprovedNetworkCall = true }).FetchWebPage("https://axmol.dev/start");
        if (!blocked.StartsWith("Refused:", StringComparison.Ordinal) || !followed.Contains("ok", StringComparison.Ordinal) || hops != 3)
            throw new Exception("web_fetch redirect allowlist guard failed.");
    }

    private sealed class MemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public string? Read(string providerId) => _values.TryGetValue(providerId, out var value) ? value : null;
        public void Write(string providerId, string key) => _values[providerId] = key;
        public void Delete(string providerId) => _values.Remove(providerId);
    }
}
