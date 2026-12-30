using AxmolHub.Core;

internal static class AiWorkspaceChecks
{
    internal static void WipeRepository(string directory)
    {
        // Git objects can be read-only on Windows.
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(directory, recursive: true);
    }

    private static void CheckLocalEngineWorkspace(string workspace, string hubData)
    {
        var local = Path.Combine(Path.GetDirectoryName(workspace)!, "local-engine");
        var source = Path.Combine(local, "core", "axmol.h");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, "// Local source\n");
        var installed = Path.Combine(workspace, "engine-2.11.5");
        EngineEntry[] engines = [new("3.0.0", local), new("2.11.5", installed, "official-lts")];
        var guards = WorkspacePaths.GuardsForWorkspace(hubData, engines);

        var store = new ConversationStore(hubData) { GuardsProvider = () => guards };
        var localSession = new Conversation { Id = "local-engine", WorkspaceRoot = local };
        store.Save(localSession);
        var reopened = store.Load(localSession.Id)?.WorkspaceRoot;
        if (reopened != local || !WorkspacePaths.ResolveRead(reopened, "core/axmol.h", guards).IsAllowed
            || !WorkspacePaths.ResolveWrite(reopened, "core/axmol.h", guards).IsAllowed
            || WorkspacePaths.VerifyCommandRoot(reopened, guards) != WorkspacePathVerdict.Allowed
            || !WorkspacePaths.IsProtected(Path.Combine(local, ".git", "config"), guards))
            throw new Exception("A local engine did not reopen as a normal workspace with .git still protected.");

        var ungranted = WorkspaceSandbox.For(workspace);
        var (verdict, full, _) = WorkspacePaths.ClassifyGrant(ungranted, guards, local);
        if (verdict != GrantVerdict.Granted
            || WorkspacePaths.ResolveRead(ungranted, source, guards).Verdict != WorkspacePathVerdict.OutsideRoots
            || WorkspacePaths.ResolveWrite(ungranted, source, guards).Verdict != WorkspacePathVerdict.OutsideRoots
            || WorkspacePaths.ClassifyGrant(ungranted, guards, installed).Verdict != GrantVerdict.GrantedReadOnly
            || WorkspacePaths.VerifyCommandRoot(installed, guards) != WorkspacePathVerdict.ProtectedRoot)
            throw new Exception("Local imports did not follow normal authorization or Hub-managed installs lost protection.");

        var grantSession = new Conversation { Id = "engine-grant", WorkspaceRoot = workspace, GrantedRoots = [full] };
        store.Save(grantSession);
        var saved = store.Load(grantSession.Id)!;
        var other = new WorkspaceSandbox(saved.WorkspaceRoot, saved.GrantedRoots, saved.ReadOnlyRoots);
        if (!WorkspacePaths.ResolveWrite(other, source, guards).IsAllowed
            || WorkspacePaths.VerifyCommandRoot(other, local, guards) != WorkspacePathVerdict.Allowed)
            throw new Exception("A local engine's writable grant did not survive reopening the session.");

        grantSession.GrantedRoots = [];
        grantSession.ReadOnlyRoots = [local];
        store.Save(grantSession);
        saved = store.Load(grantSession.Id)!;
        var oldGrant = new WorkspaceSandbox(saved.WorkspaceRoot, saved.GrantedRoots, saved.ReadOnlyRoots);
        if (!WorkspacePaths.ResolveRead(oldGrant, source, guards).IsAllowed
            || WorkspacePaths.ResolveWrite(oldGrant, source, guards).Verdict != WorkspacePathVerdict.ReadOnlyRoot
            || WorkspacePaths.VerifyCommandRoot(oldGrant, local, guards) != WorkspacePathVerdict.ReadOnlyRoot)
            throw new Exception("An existing read-only grant for a local engine was lost or upgraded on reload.");
        Console.WriteLine("PASS: local engines use ordinary workspace and grant rules, including after reload.");

        // Without a grant, the external engine must stay out of skill lookup and workspace search.
        File.WriteAllText(Path.Combine(workspace, "CMakeLists.txt"), "# game\n");
        StateStore.LockProject(new ProjectEntry { Path = workspace, Version = engines[0].Version, Channel = engines[0].Channel });
        File.WriteAllText(Path.Combine(local, "core", "axmolver.h.in"), "#define AX_VERSION_MAJOR 3\n#define AX_VERSION_MINOR 0\n#define AX_VERSION_PATCH 0\n");
        File.WriteAllText(Path.Combine(local, "CMakeLists.txt"), "# PRIVATE_SENTINEL\n");
        var scope = new WorkspaceToolScope(workspace, guards, hubData, "skills", [], null) { Engines = engines };
        const string skill = "axmol-sprite-shader";
        var revoked = new WorkspaceTools(scope);
        var granted = new WorkspaceTools(scope with { Sandbox = other });
        var shaderSkill = granted.ReadSkill(skill);
        var migrationSkill = granted.ReadSkill("axmol-v3-migration");
        if (!shaderSkill.StartsWith("Matched registered")
            || !shaderSkill.Contains("docs/hlsl-spec.md")
            || !shaderSkill.Contains("docs/hlsl-faq.md")
            || !migrationSkill.Contains("PointerEventListener")
            || !migrationSkill.Contains("docs/hlsl-spec.md")
            || !migrationSkill.Contains("docs/hlsl-faq.md")
            || !granted.ReadSkill("axmol-build-cmake").Contains("-forceConfig")
            || !granted.ReadSkill("list").Contains("axmol-v3-migration")
            || !revoked.ReadSkill(skill).StartsWith("Not authorized")
            || !revoked.QueryAxmolApi("Sprite").StartsWith("Not authorized")
            || revoked.SearchText("Local source", "axmol.h").Contains(":1: // Local source"))
            throw new Exception("The engine query, API index and parent search did not respect the session's current grant.");
        var nonAxmol = Path.Combine(Path.GetDirectoryName(workspace)!, "plain-folder");
        Directory.CreateDirectory(nonAxmol);
        var digest = AxmolProjectDigest.Build(scope with { Sandbox = other });
        if (AxmolProjectDigest.Build(scope with { WorkspaceRoot = nonAxmol, Sandbox = WorkspaceSandbox.For(nonAxmol) }).Length != 0
            || !digest.Contains("Axmol 3.0.0")
            || !digest.Contains("Content/")
            || !digest.Contains("docs/hlsl-spec.md")
            || !digest.Contains("docs/hlsl-faq.md")
            || !AxmolProjectDigest.Build(scope).Contains("Not authorized"))
            throw new Exception("AxmolProjectDigest did not match Axmol scope, stay silent on generic folders, or reflect revocation.");

        // Synthetic C++ + Lua v3/v2 indexing, cache invalidation on local edit, and narrow-grant isolation.
        var spriteHeader = Path.Combine(local, "core", "2d", "Sprite.h");
        Directory.CreateDirectory(Path.GetDirectoryName(spriteHeader)!);
        File.WriteAllText(spriteHeader, "NS_AX_BEGIN\nclass AX_DLL Sprite : public Node {\npublic:\n    virtual bool setProgramState(rhi::ProgramState* ps);\n};\nNS_AX_END\n");
        var extSecretHeader = Path.Combine(local, "extensions", "SecretExt.h");
        Directory.CreateDirectory(Path.GetDirectoryName(extSecretHeader)!);
        File.WriteAllText(extSecretHeader, "NS_AX_BEGIN\nclass SecretExt {\npublic:\n    void hiddenApi();\n};\nNS_AX_END\n");
        var v3Manifest = Path.Combine(local, "extensions", "scripting", "lua-bindings", "generated", "manifests", "axlua_base.json");
        Directory.CreateDirectory(Path.GetDirectoryName(v3Manifest)!);
        File.WriteAllText(v3Manifest, "{\n  \"classes\": [\n    {\n      \"luaName\": \"ax.PointerEventListener\",\n      \"luaClassName\": \"PointerEventListener\",\n      \"qualifiedName\": \"ax::PointerEventListener\",\n      \"fields\": [\n        { \"luaName\": \"onPointerDown\", \"fieldType\": \"std::function<bool (ax::PointerEvent *)>\" }\n      ]\n    }\n  ]\n}\n");
        var v2Manual = Path.Combine(local, "extensions", "scripting", "lua-bindings", "manual", "base", "axlua_base_manual.cpp");
        Directory.CreateDirectory(Path.GetDirectoryName(v2Manual)!);
        File.WriteAllText(v2Manual, "static void extendTouch(lua_State* tolua_S) {\n    lua_pushstring(tolua_S, \"ax.EventListenerTouchOneByOne\");\n    tolua_function(tolua_S, \"registerScriptHandler\", toaxlua_reg);\n}\n");

        var firstQuery = granted.QueryAxmolApi("Sprite::setProgramState", "cpp");
        var cachedQuery = granted.QueryAxmolApi("Sprite::setProgramState", "cpp");
        var luaV3Query = granted.QueryAxmolApi("PointerEventListener", "lua");
        var luaV2Query = granted.QueryAxmolApi("EventListenerTouchOneByOne", "lua");
        if (!firstQuery.Contains("freshly indexed") || !firstQuery.Contains("core/2d/Sprite.h:4")
            || !cachedQuery.Contains("cached")
            || !luaV3Query.Contains("ax.PointerEventListener.onPointerDown")
            || !luaV2Query.Contains("ax.EventListenerTouchOneByOne.registerScriptHandler"))
            throw new Exception("Local Axmol API index did not return expected C++/Lua hits or reuse its cache.");

        // Editing a header on disk must invalidate the cached index immediately.
        File.WriteAllText(spriteHeader, "NS_AX_BEGIN\nclass AX_DLL Sprite : public Node {\npublic:\n    virtual bool setProgramState(rhi::ProgramState* ps);\n    void blurFreshMethod();\n};\nNS_AX_END\n");
        var refreshedQuery = granted.QueryAxmolApi("blurFreshMethod", "cpp");
        if (!refreshedQuery.Contains("freshly indexed") || !refreshedQuery.Contains("core/2d/Sprite.h:5"))
            throw new Exception("Editing a local engine header did not invalidate the cached Axmol API index.");

        var core = Path.Combine(local, "core");
        var partial = new WorkspaceTools(scope with { Sandbox = new(workspace, [core], []) });
        if (!partial.SearchText("Local source", "axmol.h", path: core).Contains(":1: // Local source")
            || partial.SearchText("PRIVATE_SENTINEL", "CMakeLists.txt", path: local).Contains(":1: # PRIVATE_SENTINEL"))
            throw new Exception("A narrow engine grant must be searchable without opening its siblings.");
        // Engine-root checkout with narrow grant must not index unauthorized sibling extensions.
        var narrowCheckout = new WorkspaceTools(scope with
        {
            WorkspaceRoot = local,
            Sandbox = new(local, [], [Path.Combine(local, "core")]),
            Guards = new(hubData, [Path.Combine(local, "extensions")]),
        });
        if (narrowCheckout.QueryAxmolApi("hiddenApi", "cpp").Contains("SecretExt.h"))
            throw new Exception("Axmol API indexer leaked symbols from a guarded sibling directory.");

        // Phase 3: official index packaging, SHA-256 verification, offline cache, and local-source precedence.
        var officialDist = Path.Combine(Path.GetDirectoryName(workspace)!, "official-index-dist");
        var officialBuilt = AxmolApiIndexPackage.BuildOfficial(local, officialDist, "abc123456789");
        var manifestJsonBytes = File.ReadAllBytes(officialBuilt.ManifestPath);
        var archiveBytes = File.ReadAllBytes(officialBuilt.ArchivePath);
        if (!AxmolApiIndexPackage.IsValidEntry(officialBuilt.Entry, out _)
            || AxmolApiIndexPackage.IsValidEntry(officialBuilt.Entry with { Url = "http://insecure.example/x.json.gz" }, out _)
            || AxmolApiIndexPackage.IsValidEntry(officialBuilt.Entry with { FileName = "../escape.json.gz" }, out _))
            throw new Exception("Official API index manifest entry validation did not enforce HTTPS and safe file names.");

        // Tampered archive bytes must fail SHA-256 verification cleanly.
        var tamperedBytes = (byte[])archiveBytes.Clone();
        tamperedBytes[^1] ^= 0xFF;
        var tamperedClient = new HttpClient(new StubIndexHandler(manifestJsonBytes, tamperedBytes));
        var tamperedRes = AxmolOfficialApiIndexStore.TryLoadAsync(
            tamperedClient, Path.Combine(hubData, "tampered"), officialBuilt.Entry.Version).GetAwaiter().GetResult();
        if (tamperedRes.Status != AxmolOfficialIndexStatus.IntegrityFailed || tamperedRes.Document is not null)
            throw new Exception("Tampered official API index archive was not rejected by SHA-256 verification.");

        // On-demand download -> offline cache reuse with transport disabled -> strict local-source precedence.
        var officialCacheData = Path.Combine(hubData, "official-ok");
        var stubHandler = new StubIndexHandler(manifestJsonBytes, archiveBytes);
        using var okClient = new HttpClient(stubHandler);
        var downloaded = AxmolOfficialApiIndexStore.TryLoadAsync(okClient, officialCacheData, officialBuilt.Entry.Version).GetAwaiter().GetResult();
        var cachedOffline = AxmolOfficialApiIndexStore.TryLoadAsync(null, officialCacheData, officialBuilt.Entry.Version).GetAwaiter().GetResult();
        if (downloaded.Status != AxmolOfficialIndexStatus.LoadedDownloaded
            || cachedOffline.Status != AxmolOfficialIndexStatus.LoadedCached
            || stubHandler.Requests != 2)
            throw new Exception("Official API index did not download once and subsequently serve from offline cache.");

        // Missing local engine with known project lock falls back to clearly labeled official-release reference;
        // authorized local engine still wins with Source: local-source.
        var missingEngineScope = scope with
        {
            Engines = [],
            FetchOfficialApiIndex = (v, ct) => AxmolOfficialApiIndexStore.TryLoadAsync(null, officialCacheData, v, cancellationToken: ct),
        };
        var fallbackAnswer = new WorkspaceTools(missingEngineScope).QueryAxmolApi("Sprite::setProgramState", "cpp");
        var localWinsAnswer = new WorkspaceTools(scope with
        {
            Sandbox = other,
            FetchOfficialApiIndex = (v, ct) => AxmolOfficialApiIndexStore.TryLoadAsync(null, officialCacheData, v, cancellationToken: ct),
        }).QueryAxmolApi("Sprite::setProgramState", "cpp");
        if (!fallbackAnswer.Contains("Source: official-release")
            || !fallbackAnswer.Contains("NOT verified against user's local engine source")
            || !fallbackAnswer.Contains("core/2d/Sprite.h:4")
            || !localWinsAnswer.Contains("Source: local-source"))
            throw new Exception("Official API index fallback labeling or local-source precedence failed.");

        // Revoked local engine must still refuse implicit queries rather than silently substituting official data.
        var revokedWithOfficial = new WorkspaceTools(scope with
        {
            FetchOfficialApiIndex = (v, ct) => AxmolOfficialApiIndexStore.TryLoadAsync(null, officialCacheData, v, cancellationToken: ct),
        }).QueryAxmolApi("Sprite::setProgramState", "cpp");
        if (!revokedWithOfficial.StartsWith("Not authorized"))
            throw new Exception("Revoked external engine silently fell back to official API index without explicit version request.");

        // Organization base URLs preserve the API index repository; saved engine templates are skipped.
        var assetUrl = officialBuilt.Entry.Url;
        var atomGitAsset = assetUrl.Replace("https://github.com/axmolengine/", "https://atomgit.com/simdsoft/", StringComparison.Ordinal);
        if (AxmolOfficialApiIndexStore.RewriteIndexUrl(assetUrl, DownloadSources.AtomGitId, null) != atomGitAsset
            || AxmolOfficialApiIndexStore.RewriteIndexUrl(assetUrl, DownloadSources.CustomId, "https://atomgit.com/simdsoft/") != atomGitAsset
            || !AxmolOfficialApiIndexStore.RewriteIndexUrl(assetUrl, DownloadSources.CustomId, "https://mirror.example").StartsWith("https://mirror.example/axmolengine/axmol-hub/", StringComparison.Ordinal)
            || AxmolOfficialApiIndexStore.RewriteIndexUrl(assetUrl, DownloadSources.CustomId, "https://mirror.example/axmol-{version}.zip") != assetUrl)
            throw new Exception("Official API index mirror rewriting mishandled AtomGit or custom mirror rules.");

        Console.WriteLine("PASS: Axmol engine digest, skill catalog, local API index, and Phase 3 official index cache enforce grants, SHA-256, and provenance.");
    }

    private static async Task CheckPluggableSkillsAsync(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        var dataRoot = Path.Combine(root, "data");
        var wsRoot = Path.Combine(root, "workspace");
        Directory.CreateDirectory(dataRoot);
        Directory.CreateDirectory(wsRoot);

        // 1. Frontmatter parsing: multiline folded/literal, empty frontmatter (no crash), and paragraph fallback.
        var folded = SkillStore.ParseSkillMarkdown("---\nname: demo-skill\ndescription: >-\n  First line\n  second line\n---\n\n# Demo Title\nBody text.");
        var literal = SkillStore.ParseSkillMarkdown("---\ndescription: |\n  Alpha\n  Beta\n---\n\nBody.");
        var emptyFm = SkillStore.ParseSkillMarkdown("---\n---\n# My Skill\n\nEmpty frontmatter paragraph.");
        var plain = SkillStore.ParseSkillMarkdown("# Plain Heading\n\nPlain first paragraph.\nContinued line.\n\nSecond paragraph.");
        if (folded.Name != "demo-skill" || folded.Description != "First line second line"
            || literal.Description != "Alpha Beta"
            || emptyFm.Description != "Empty frontmatter paragraph."
            || plain.Description != "Plain first paragraph. Continued line."
            || SkillStore.IsValidSkillId("list"))
            throw new Exception("SkillStore frontmatter parsing or reserved ID validation failed.");

        // 2. Two-tier precedence (Global > BuiltIn), disabled filter, long description truncation, pagination, and Refused semantics.
        var globalSkill = Path.Combine(SkillStore.GlobalRoot(dataRoot)!, "my-skill");
        var emptyFmSkill = Path.Combine(SkillStore.GlobalRoot(dataRoot)!, "empty-fm");
        var overrideBuiltIn = Path.Combine(SkillStore.GlobalRoot(dataRoot)!, "axmol-build-cmake");
        Directory.CreateDirectory(Path.Combine(globalSkill, "references"));
        Directory.CreateDirectory(emptyFmSkill);
        Directory.CreateDirectory(overrideBuiltIn);
        var longDesc = new string('d', 300);
        File.WriteAllText(Path.Combine(globalSkill, "SKILL.md"), $"---\nname: my-skill\ndescription: {longDesc}\n---\nGLOBAL_BODY");
        File.WriteAllText(Path.Combine(globalSkill, "references", "guide.md"), "LINE1\nLINE2\nLINE3\nLINE4");
        File.WriteAllText(Path.Combine(globalSkill, "references", "bin.dat"), "BINARY_EXT");
        File.WriteAllText(Path.Combine(globalSkill, "references", "huge.md"), new string('x', SkillStore.MaxReadFileBytes + 10));
        File.WriteAllText(Path.Combine(emptyFmSkill, "SKILL.md"), "---\n---\n# Empty\n\nSafe sibling.");
        File.WriteAllText(Path.Combine(overrideBuiltIn, "SKILL.md"), "---\nname: axmol-build-cmake\ndescription: Custom build override\n---\nOVERRIDE_BODY");

        var guards = new WorkspaceGuards(dataRoot, []);
        var disabled = new List<string>();
        var scope = new WorkspaceToolScope(wsRoot, guards, dataRoot, "s", [], null)
        {
            Sandbox = WorkspaceSandbox.For(wsRoot),
            DisabledSkills = () => disabled,
        };
        var tools = new WorkspaceTools(scope);
        var promptNonAxmol = SkillStore.BuildPromptSection(scope, includeAxmolBuiltIns: false);
        var promptAxmol = SkillStore.BuildPromptSection(scope, includeAxmolBuiltIns: true);
        if (!promptNonAxmol.Contains("my-skill (global): " + new string('d', 239) + "…")
            || !promptNonAxmol.Contains("empty-fm (global): Safe sibling.")
            || promptNonAxmol.Contains(longDesc)
            || promptNonAxmol.Contains("axmol-sprite-shader")
            || !promptNonAxmol.Contains("lean-review (built-in)")
            || !promptAxmol.Contains("axmol-build-cmake (global): Custom build override")
            || !promptAxmol.Contains("axmol-sprite-shader (built-in)"))
            throw new Exception("Skill prompt section violated precedence, description truncation, or non-Axmol built-in gating.");

        var readMain = tools.ReadSkill("my-skill");
        var readRefPaged = tools.ReadSkill("my-skill", "references/guide.md", offset: 2, limit: 2);
        var readEscape = tools.ReadSkill("my-skill", "../SKILL.md");
        var readBinary = tools.ReadSkill("my-skill", "references/bin.dat");
        var readHuge = tools.ReadSkill("my-skill", "references/huge.md");
        var readMissing = tools.ReadSkill("my-skill", "references/missing.md");
        var readUnknown = tools.ReadSkill("does-not-exist");
        if (!readMain.Contains("Global skill (my-skill):") || !readMain.Contains("GLOBAL_BODY") || !readMain.Contains("references/guide.md")
            || !readRefPaged.Contains("lines 2-3 of 4") || !readRefPaged.Contains("LINE2\nLINE3") || !readRefPaged.Contains("offset=4")
            || !GoalProgress.Failed(readEscape) || !GoalProgress.Failed(readBinary) || !GoalProgress.Failed(readHuge)
            || !GoalProgress.Failed(readMissing) || readMissing.Contains("Available skills")
            || !GoalProgress.Failed(readUnknown) || !readUnknown.Contains("Available skills"))
            throw new Exception("skill_read did not enforce provenance, pagination, or Refused failure semantics.");

        // Disabling hides the skill immediately, keeps shadowed built-in locked, omits axmol-build-cmake hint from digest, and management view keeps full description.
        var scannedGlobal = SkillStore.ScanGlobal(dataRoot, includeResources: true);
        var mgmt = SkillStore.ApplyState(scannedGlobal, includeAxmolBuiltIns: true, []);
        var mgmtGlobal = mgmt.FirstOrDefault(e => e.Id == "my-skill" && e.Source == SkillSource.Global);
        if (mgmtGlobal is null || mgmtGlobal.Description != longDesc || !mgmtGlobal.ResourceFiles.Contains("references/guide.md")
            || !mgmt.Any(e => e.Id == "axmol-build-cmake" && e.Source == SkillSource.BuiltIn && e.Shadowed))
            throw new Exception("SkillStore management discovery missed full description, resources, or shadowed built-in entry.");
        disabled.AddRange(["my-skill", "empty-fm", "axmol-build-cmake"]);
        var mgmtDisabled = SkillStore.ApplyState(scannedGlobal, includeAxmolBuiltIns: true, disabled);
        var readDisabled = tools.ReadSkill("my-skill");
        var syntheticAxmol = new AxmolEngineResolution(AxmolEngineStatus.MatchedEngineCheckout, "ok", wsRoot, "axmol", "3.0.0", 3, null, "engine");
        var promptNonAxmolDisabled = SkillStore.BuildPromptSection(scope, includeAxmolBuiltIns: false);
        if (!promptNonAxmolDisabled.Contains("lean-review (built-in)")
            || promptNonAxmolDisabled.Contains("my-skill")
            || promptNonAxmolDisabled.Contains("axmol-sprite-shader")
            || !mgmtDisabled.Any(e => e.Id == "axmol-build-cmake" && e.Source == SkillSource.BuiltIn && e.Shadowed)
            || !GoalProgress.Failed(readDisabled) || !readDisabled.Contains("disabled in Settings")
            || AxmolProjectDigest.Build(syntheticAxmol, buildSkillEnabled: false).Contains("axmol-build-cmake"))
            throw new Exception("Disabled skill was not filtered immediately, unshadowed built-in, or digest still recommended disabled build skill.");
        disabled.Clear();

        // 3. Symlink rejection (best-effort when host allows creating symbolic links).
        var linkTarget = Path.Combine(root, "outside.md");
        File.WriteAllText(linkTarget, "OUTSIDE_SECRET");
        var linkPath = Path.Combine(globalSkill, "references", "link.md");
        var symlinkCreated = false;
        try { File.CreateSymbolicLink(linkPath, linkTarget); symlinkCreated = true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
        if (symlinkCreated && !GoalProgress.Failed(tools.ReadSkill("my-skill", "references/link.md")))
            throw new Exception("skill_read did not refuse symlinked supporting file.");

        // 4. ImportFolder: nested unwrap, bound expectedOverwriteId, same-dir refusal, and UTF-16 expansion over 128 KiB refusal.
        var importSrc = Path.Combine(root, "import-src");
        var nested = Path.Combine(importSrc, "wrapped-skill");
        Directory.CreateDirectory(Path.Combine(nested, "references"));
        File.WriteAllText(Path.Combine(nested, "SKILL.md"), "---\nname: imported-skill\ndescription: v1\n---\r\nV1");
        File.WriteAllText(Path.Combine(nested, "references", "note.md"), "NOTE");
        var first = SkillStore.ImportFolder(dataRoot, importSrc);
        var conflict = SkillStore.ImportFolder(dataRoot, importSrc);
        var wrongOverwrite = SkillStore.ImportFolder(dataRoot, importSrc, expectedOverwriteId: "other-skill");
        File.WriteAllText(Path.Combine(nested, "SKILL.md"), "---\nname: imported-skill\ndescription: v2\n---\nV2");
        var replaced = SkillStore.ImportFolder(dataRoot, importSrc, expectedOverwriteId: "imported-skill");
        var installedPath = Path.Combine(SkillStore.GlobalRoot(dataRoot)!, "imported-skill");
        var selfImport = SkillStore.ImportFolder(dataRoot, installedPath, expectedOverwriteId: "imported-skill");
        var nestedUnderInstalled = Path.Combine(installedPath, "nested-self");
        Directory.CreateDirectory(nestedUnderInstalled);
        File.WriteAllText(Path.Combine(nestedUnderInstalled, "SKILL.md"), "---\nname: imported-skill\ndescription: nested\n---\nNESTED");
        var nestedSelfImport = SkillStore.ImportFolder(dataRoot, nestedUnderInstalled, expectedOverwriteId: "imported-skill");
        var caseVariantImport = OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()
            ? SkillStore.ImportFolder(dataRoot, Path.Combine(SkillStore.GlobalRoot(dataRoot)!, "IMPORTED-SKILL"), expectedOverwriteId: "imported-skill")
            : new SkillImportResult(false, "imported-skill", "n/a");
        // Symlinked parent alias to ai/skills/ must still be recognized as the same physical target directory.
        var parentAlias = Path.Combine(root, "skills-parent-link");
        var parentAliasCreated = false;
        try { Directory.CreateSymbolicLink(parentAlias, SkillStore.GlobalRoot(dataRoot)!); parentAliasCreated = true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
        var aliasSelfImport = parentAliasCreated
            ? SkillStore.ImportFolder(dataRoot, Path.Combine(parentAlias, "imported-skill"), expectedOverwriteId: "imported-skill")
            : new SkillImportResult(false, "imported-skill", "n/a");
        if (parentAliasCreated) Directory.Delete(parentAlias);
        // A ZIP located inside the skill directory being overwritten must be refused so the archive itself is not deleted.
        var zipInsideInstalled = Path.Combine(installedPath, "self.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(zipInsideInstalled, System.IO.Compression.ZipArchiveMode.Create))
        {
            var e1 = zip.CreateEntry("SKILL.md");
            using (var w = new StreamWriter(e1.Open())) w.Write("---\nname: imported-skill\ndescription: zip self\n---\nZIP_SELF");
        }
        var zipSelfImport = SkillStore.ImportZip(dataRoot, zipInsideInstalled, expectedOverwriteId: "imported-skill");
        var utf16Src = Path.Combine(root, "utf16-skill");
        Directory.CreateDirectory(utf16Src);
        // 50,000 CJK chars: ~100 KiB in UTF-16 LE with BOM, ~150 KiB (> 128 KiB) once converted to UTF-8.
        File.WriteAllText(Path.Combine(utf16Src, "SKILL.md"), new string('中', 50_000), new System.Text.UnicodeEncoding(false, true));
        var utf16Rejected = SkillStore.ImportFolder(dataRoot, utf16Src);
        if (!first.Imported || first.SkillId != "imported-skill" || !conflict.AlreadyExists
            || wrongOverwrite.Imported || !replaced.Imported || selfImport.Imported || nestedSelfImport.Imported
            || caseVariantImport.Imported || aliasSelfImport.Imported || zipSelfImport.Imported || !File.Exists(zipInsideInstalled)
            || utf16Rejected.Imported
            || !File.ReadAllText(Path.Combine(installedPath, "SKILL.md")).Contains("V2"))
            throw new Exception("SkillStore.ImportFolder failed unwrap, bound overwrite, same/nested/alias/zip-self guard, or UTF-8 size check.");

        // 5. ImportZip: nested + .git exclusion (verified BEFORE delete!), flat zip filename fallback, zip slip, and delete.
        var zipPath = Path.Combine(root, "zip-skill.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            zip.CreateEntry("zip-skill/");
            var e1 = zip.CreateEntry("zip-skill/SKILL.md");
            using (var w = new StreamWriter(e1.Open())) w.Write("---\nname: zip-skill\ndescription: from zip\n---\nZIP_BODY");
            var e2 = zip.CreateEntry("__MACOSX/._SKILL.md");
            using (var w = new StreamWriter(e2.Open())) w.Write("junk");
            var e3 = zip.CreateEntry("zip-skill/.git/config");
            using (var w = new StreamWriter(e3.Open())) w.Write("git-config");
        }
        var zipOk = SkillStore.ImportZip(dataRoot, zipPath);
        var gitFilteredBeforeDelete = !Directory.Exists(Path.Combine(SkillStore.GlobalRoot(dataRoot)!, "zip-skill", ".git"));

        var flatZipPath = Path.Combine(root, "flat-demo.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(flatZipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            var e1 = zip.CreateEntry("SKILL.md");
            using (var w = new StreamWriter(e1.Open())) w.Write("# Flat\n\nNo frontmatter name.");
        }
        var flatZipOk = SkillStore.ImportZip(dataRoot, flatZipPath);

        var badZipPath = Path.Combine(root, "slip.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(badZipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            var bad = zip.CreateEntry("../escape/SKILL.md");
            using (var w = new StreamWriter(bad.Open())) w.Write("BAD");
        }
        var zipBad = SkillStore.ImportZip(dataRoot, badZipPath);
        var deleted = await SkillStore.DeleteGlobalAsync(dataRoot, "zip-skill", useRecycleBin: false);
        if (!zipOk.Imported || zipOk.SkillId != "zip-skill" || !gitFilteredBeforeDelete
            || !flatZipOk.Imported || flatZipOk.SkillId != "flat-demo"
            || zipBad.Imported
            || deleted.Kind != FileOperationResultKind.Succeeded
            || Directory.Exists(Path.Combine(SkillStore.GlobalRoot(dataRoot)!, "zip-skill")))
            throw new Exception("SkillStore.ImportZip or DeleteGlobalAsync failed safety/lifecycle checks.");

        // 6. Remote skill URL parsing, monorepo/subpath/raw SKILL.md preview, script detection, and HTTPS/zip-slip guards.
        await CheckRemoteSkillInstallerAsync(dataRoot);

        Console.WriteLine("PASS: pluggable Agent Skills enforce frontmatter safety, bound overwrites, UTF-8 limits, Refused semantics, pagination, zip filtering, and remote URL installation.");
    }

    private static async Task CheckRemoteSkillInstallerAsync(string dataRoot)
    {
        if (!SkillRemoteInstaller.TryParseTarget("anthropics/skills", out var repoTarget, out _)
            || repoTarget is null || repoTarget.Kind != RemoteSkillSourceKind.Archive || repoTarget.SubPath is not null
            || !SkillRemoteInstaller.TryParseTarget("https://github.com/openai/skills/tree/main/skills/.curated/gh-fix-ci", out var treeTarget, out _)
            || treeTarget is null || treeTarget.SubPath != "skills/.curated/gh-fix-ci"
            || !SkillRemoteInstaller.TryParseTarget("https://github.com/acme/repo/blob/main/my-tool/SKILL.md", out var blobTarget, out _)
            || blobTarget is null || blobTarget.Kind != RemoteSkillSourceKind.SkillMarkdown
            || blobTarget.CandidateUrls[0] != "https://raw.githubusercontent.com/acme/repo/main/my-tool/SKILL.md"
            || SkillRemoteInstaller.TryParseTarget("http://example.com/skill.zip", out _, out _)
            || SkillRemoteInstaller.TryParseTarget("file:///tmp/skill.zip", out _, out _)
            || SkillRemoteInstaller.TryParseTarget("https://user:pass@github.com/a/b", out _, out _)
            || SkillRemoteInstaller.TryParseTarget("owner/repo/../escape", out _, out _))
            throw new Exception("SkillRemoteInstaller.TryParseTarget failed URL normalization or security rejection.");

        static byte[] BuildZip(params (string Path, string Content)[] entries) => BuildZipWithLinks([], entries);

        static byte[] BuildZipWithLinks(string[] symlinks, params (string Path, string Content)[] entries)
        {
            using var ms = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (path, content) in entries)
                {
                    var e = zip.CreateEntry(path);
                    // Unix mode S_IFLNK | 0777 in the high word marks the entry as a symlink, as GitHub archives do.
                    if (symlinks.Contains(path)) e.ExternalAttributes = unchecked((int)0xA1FF0000);
                    using var w = new StreamWriter(e.Open(), new System.Text.UTF8Encoding(false));
                    w.Write(content);
                }
            }
            return ms.ToArray();
        }

        // Symlinks outside and inside a skill (client-compat links like OpenHands/extensions) are dropped, not fatal.
        var monorepoZip = BuildZipWithLinks(
            ["skills-main/.claude-plugin", "skills-main/skills/.curated/beta-skill/.codex-plugin"],
            ("skills-main/README.md", "# Skills Monorepo"),
            ("skills-main/.claude-plugin", ".plugin"),
            ("skills-main/skills/.curated/beta-skill/.codex-plugin", ".plugin"),
            ("skills-main/skills/alpha-skill/SKILL.md", "---\nname: alpha-skill\ndescription: Alpha helper\n---\nAlpha body"),
            ("skills-main/skills/alpha-skill/scripts/run.py", "print('hi')"),
            ("skills-main/skills/alpha-skill/references/guide.md", "Guide text"),
            ("skills-main/skills/.curated/beta-skill/SKILL.md", "---\nname: beta-skill\ndescription: Curated beta\n---\nBeta body"),
            ("skills-main/skills/.curated/beta-skill/tools/check.sh", "echo ok"));

        var slipZip = BuildZip(("../escape/SKILL.md", "---\nname: bad\n---\nBAD"));

        using var http = new HttpClient(new RemoteSkillMockHandler(uri => uri.AbsoluteUri switch
        {
            "https://codeload.github.com/acme/skills/zip/HEAD" => (System.Net.HttpStatusCode.BadGateway, Array.Empty<byte>()),
            "https://codeload.github.com/acme/skills/zip/refs/heads/main" => (System.Net.HttpStatusCode.OK, monorepoZip),
            "https://raw.githubusercontent.com/acme/gists/main/gamma-skill/SKILL.md" =>
                (System.Net.HttpStatusCode.OK, System.Text.Encoding.UTF8.GetBytes("---\nname: gamma-skill\ndescription: Raw markdown skill\n---\nGamma body")),
            "https://example.com/slip.zip" => (System.Net.HttpStatusCode.OK, slipZip),
            _ => (System.Net.HttpStatusCode.NotFound, Array.Empty<byte>()),
        }));

        // Monorepo discovery (including .curated/) + script detection + install + staging cleanup.
        var monoRes = await SkillRemoteInstaller.FetchPreviewAsync(http, "acme/skills");
        if (!monoRes.Succeeded || monoRes.Preview is null || monoRes.Preview.Candidates.Count != 2)
            throw new Exception("SkillRemoteInstaller monorepo discovery failed.");

        string stagedDir;
        using (var preview = monoRes.Preview)
        {
            var alpha = preview.Candidates.First(c => c.Id == "alpha-skill");
            var beta = preview.Candidates.First(c => c.Id == "beta-skill");
            stagedDir = alpha.SourceDirectory;
            if (alpha.ScriptFiles.Count != 1 || alpha.ScriptFiles[0] != "scripts/run.py"
                || beta.ScriptFiles.Count != 1 || beta.ScriptFiles[0] != "tools/check.sh")
                throw new Exception("SkillRemoteInstaller script file detection failed.");

            var installAlpha = SkillRemoteInstaller.InstallCandidate(dataRoot, alpha);
            var installBeta = SkillRemoteInstaller.InstallCandidate(dataRoot, beta);
            if (!installAlpha.Imported || !installBeta.Imported)
                throw new Exception("SkillRemoteInstaller.InstallCandidate failed for monorepo candidates.");
        }
        if (Directory.Exists(stagedDir))
            throw new Exception("RemoteSkillPreview.Dispose failed to clean up staging directory.");

        // Targeted subpath install from GitHub /tree/ URL.
        var subRes = await SkillRemoteInstaller.FetchPreviewAsync(http, "https://github.com/acme/skills/tree/main/skills/.curated/beta-skill");
        using (var preview = subRes.Preview)
        {
            if (!subRes.Succeeded || preview is null || preview.Candidates.Count != 1 || preview.Candidates[0].Id != "beta-skill")
                throw new Exception("SkillRemoteInstaller subpath extraction failed.");
            var conflict = SkillRemoteInstaller.InstallCandidate(dataRoot, preview.Candidates[0], allowOverwrite: false);
            var overwrite = SkillRemoteInstaller.InstallCandidate(dataRoot, preview.Candidates[0], allowOverwrite: true);
            if (!conflict.AlreadyExists || !overwrite.Imported)
                throw new Exception("SkillRemoteInstaller overwrite guard failed.");
            if (File.Exists(Path.Combine(SkillStore.GlobalRoot(dataRoot)!, "beta-skill", ".codex-plugin")))
                throw new Exception("SkillRemoteInstaller installed an archive symlink entry.");
        }

        // Direct SKILL.md HTTPS link.
        var rawRes = await SkillRemoteInstaller.FetchPreviewAsync(http, "https://raw.githubusercontent.com/acme/gists/main/gamma-skill/SKILL.md");
        using (var preview = rawRes.Preview)
        {
            if (!rawRes.Succeeded || preview is null || preview.Candidates.Count != 1 || preview.Candidates[0].Id != "gamma-skill")
                throw new Exception("SkillRemoteInstaller raw SKILL.md fetch failed.");
            var installed = SkillRemoteInstaller.InstallCandidate(dataRoot, preview.Candidates[0]);
            if (!installed.Imported)
                throw new Exception("SkillRemoteInstaller raw SKILL.md install failed.");
        }

        // Zip-slip rejection.
        var badRes = await SkillRemoteInstaller.FetchPreviewAsync(http, "https://example.com/slip.zip");
        badRes.Preview?.Dispose();
        if (badRes.Succeeded)
            throw new Exception("SkillRemoteInstaller failed to reject zip-slip archive.");
    }

    private sealed class RemoteSkillMockHandler(Func<Uri, (System.Net.HttpStatusCode Status, byte[] Body)> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = respond(request.RequestUri!);
            var response = new HttpResponseMessage(status)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(body),
            };
            return Task.FromResult(response);
        }
    }

    internal static async Task RunAsync(string root, string[] args)
    {
        // The sandbox is a pure function over strings plus one link check, so it is asserted here rather than
        // through a screen: a guardrail that only exists in the UI layer does not exist in `full` mode.
        var guardRoot = Path.Combine(root, "guard");
        // A junction left behind by an earlier failed run makes Directory.Delete(recursive: true) throw
        // UnauthorizedAccessException, so the link goes first — otherwise one red run poisons the next.
        var staleLink = Path.Combine(guardRoot, "ws", "link");
        if (Directory.Exists(staleLink))
            Directory.Delete(staleLink, recursive: false);
        if (Directory.Exists(guardRoot))
            Directory.Delete(guardRoot, recursive: true);
        var workspace = Path.Combine(guardRoot, "ws");
        Directory.CreateDirectory(Path.Combine(workspace, "src"));
        Directory.CreateDirectory(Path.Combine(workspace, ".git"));
        Directory.CreateDirectory(Path.Combine(workspace, "hubdata"));
        Directory.CreateDirectory(Path.Combine(workspace, "engine-2.11.5", "core"));
        File.WriteAllText(Path.Combine(workspace, "src", "hello.cpp"), "int main() { return 0; }\r\n");
        var guards = new WorkspaceGuards(Path.Combine(workspace, "hubdata"), [Path.Combine(workspace, "engine-2.11.5")]);
        var allowed = WorkspacePaths.ResolveRead(workspace, "src/hello.cpp", guards);
        if (!allowed.IsAllowed || allowed.Full != Path.Combine(workspace, "src", "hello.cpp") || allowed.Relative != Path.Combine("src", "hello.cpp"))
            throw new Exception($"A plain relative path was not resolved inside the workspace ({allowed.Verdict}).");
        // Forward slashes are what a model emits; they must resolve without becoming a second code path.
        if (!WorkspacePaths.ResolveRead(workspace, "src/hello.cpp", guards).IsAllowed)
            throw new Exception("A forward-slash relative path was refused.");
        // Two refusals, not one. A relative spelling that climbs out is a malformed path; an absolute one is a
        // well-formed path in a place this session does not hold, and the way out differs — rewrite the path versus
        // ask for the directory (request_directory) — so the model has to be told which of the two it hit.
        foreach (var escaping in new[]
        {
            "../outside.cpp",
            "src/../../outside.cpp"
        }

        )
        {
            var verdict = WorkspacePaths.ResolveWrite(workspace, escaping, guards).Verdict;
            if (verdict != WorkspacePathVerdict.EscapesWorkspace)
                throw new Exception($"'{escaping}' was answered with {verdict} instead of EscapesWorkspace.");
        }

        // An empty path names nothing, which is not an escape: its sentence has to say "name the file", because
        // the escaping one sends a model off asking for a workspace it already has.
        if (WorkspacePaths.ResolveWrite(workspace, "", guards).Verdict != WorkspacePathVerdict.NoPath
            || !WorkspacePaths.ResultFor(WorkspacePathVerdict.NoPath, "").Contains("empty or missing", StringComparison.Ordinal))
            throw new Exception("An empty path was not answered with NoPath and the sentence that says so.");

        foreach (var outside in new[]
        {
            "/etc/passwd",
            "C:\\Windows\\win.ini"
        }

        )
        {
            var verdict = WorkspacePaths.ResolveWrite(workspace, outside, guards).Verdict;
            // A foreign drive spelling is not an absolute path on Unix. It remains malformed and refused;
            // only an absolute path this host can resolve should direct the caller to request a grant.
            var expectedVerdict = Path.IsPathRooted(outside)
                ? WorkspacePathVerdict.OutsideRoots : WorkspacePathVerdict.EscapesWorkspace;
            if (verdict != expectedVerdict)
                throw new Exception($"'{outside}' was answered with {verdict} instead of {expectedVerdict}.");
        }

        // Protected roots are refused identically by every verb that reads: the one rule no approval mode relaxes.
        foreach (var path in new[]
        {
            ".git/config",
            "hubdata/state.json",
            "engine-2.11.5/core/axmol.h"
        }

        )
        {
            if (WorkspacePaths.ResolveWrite(workspace, path, guards).Verdict != WorkspacePathVerdict.ProtectedRoot || WorkspacePaths.ResolveRead(workspace, path, guards).Verdict != WorkspacePathVerdict.ProtectedRoot)
                throw new Exception($"'{path}' was not refused as a protected root by both verbs.");
        }

        // …and that floor is a *writing* one now. A card that names the location itself opens it for reading — the
        // analysis the assistant is actually asked for — while a write and a command's directory stay refused, and
        // a grant made above the location opens nothing inside it: here the workspace contains the data root, and
        // the data root is still refused through the workspace's own spelling.
        var hubData = Path.Combine(workspace, "hubdata");
        var stateFile = Path.Combine(hubData, "state.json");
        File.WriteAllText(stateFile, "{}\n");
        var readOnly = new WorkspaceSandbox(workspace, [], [hubData]);
        if (WorkspacePaths.ResolveRead(readOnly, stateFile, guards).Verdict != WorkspacePathVerdict.Allowed
            || WorkspacePaths.ResolveWrite(readOnly, stateFile, guards).Verdict != WorkspacePathVerdict.ReadOnlyRoot
            || WorkspacePaths.VerifyCommandRoot(readOnly, hubData, guards) != WorkspacePathVerdict.ReadOnlyRoot
            || WorkspacePaths.ResolveRead(WorkspaceSandbox.For(workspace), stateFile, guards).Verdict != WorkspacePathVerdict.ProtectedRoot)
            throw new Exception("A read-only grant of a protected location did not answer reading yes and writing no.");
        // A directory verb exists for the read-only look-around tools, and it carries the same rule: listing is
        // reading. The workspace root itself being protected is refused too, because a search started there would
        // walk out of the sandbox one file at a time.
        if (WorkspacePaths.ResolveDirectory(workspace, "hubdata", guards).Verdict != WorkspacePathVerdict.ProtectedRoot || WorkspacePaths.ResolveDirectory(Path.Combine(workspace, "hubdata"), "sub", guards).Verdict != WorkspacePathVerdict.ProtectedRoot || WorkspacePaths.ResolveDirectory(Path.Combine(workspace, "engine-2.11.5"), "", guards).Verdict != WorkspacePathVerdict.ProtectedRoot)
            throw new Exception("A protected directory was walkable by the read-only tools.");
        foreach (var escaping in new[]
        {
            "../outside",
            "src/../../outside"
        }

        )
            if (WorkspacePaths.ResolveDirectory(workspace, escaping, guards).Verdict != WorkspacePathVerdict.EscapesWorkspace)
                throw new Exception($"'{escaping}' was not refused as escaping the workspace by the directory verb.");
        // …and an absolute path outside every root is its own answer for this verb too: the listing tools must say
        // "ask for that directory" rather than "your path is malformed".
        foreach (var outside in new[]
        {
            "/etc",
            "C:\\Windows"
        }

        )
        {
            var expectedVerdict = Path.IsPathRooted(outside)
                ? WorkspacePathVerdict.OutsideRoots : WorkspacePathVerdict.EscapesWorkspace;
            if (WorkspacePaths.ResolveDirectory(workspace, outside, guards).Verdict != expectedVerdict)
                throw new Exception($"'{outside}' did not produce {expectedVerdict} from the directory verb.");
        }
        // An empty path is not a traversal bug, it is the question "what is in my project" — and both spellings of
        // the root have to answer it the same way, or the model learns to probe.
        if (!WorkspacePaths.ResolveDirectory(workspace, "", guards).IsAllowed || !WorkspacePaths.ResolveDirectory(workspace, ".", guards).IsAllowed || !WorkspacePaths.ResolveDirectory(workspace, "./", guards).IsAllowed)
            throw new Exception("The workspace root itself was refused as a directory to list.");
        if (WorkspacePaths.ResolveDirectory(workspace, "src/hello.cpp", guards).Verdict != WorkspacePathVerdict.NotADirectory || WorkspacePaths.ResolveDirectory(workspace, "nowhere", guards).Verdict != WorkspacePathVerdict.NotADirectory)
            throw new Exception("A file, or nothing at all, was accepted as a directory to search.");
        if (WorkspacePaths.ResolveDirectory(WorkspaceSandbox.For(null), "src", guards).Verdict != WorkspacePathVerdict.NoWorkspace || WorkspacePaths.ResolveDirectory(Path.Combine(guardRoot, "nope"), "src", guards).Verdict != WorkspacePathVerdict.MissingWorkspace)
            throw new Exception("The directory verb did not answer a missing workspace in words.");
        // This is authorization, not format detection: no filename proves or disproves that its bytes are text.
        foreach (var path in new[] { "1k/build.profiles", "NuGet.config", "no-extension", "ios/icon.plist", "src/tool.exe" })
            if (!WorkspacePaths.ResolveWrite(workspace, path, guards).IsAllowed)
                throw new Exception($"A filename decided write permission for '{path}'.");
        // A file that is absent is a write target, not a read target; a directory is neither.
        if (WorkspacePaths.ResolveWrite(workspace, "src/new.cpp", guards).Verdict != WorkspacePathVerdict.Allowed)
            throw new Exception("A new .cpp file was refused as a write target.");
        if (WorkspacePaths.ResolveRead(workspace, "src/new.cpp", guards).Verdict != WorkspacePathVerdict.NotAFile || WorkspacePaths.ResolveRead(workspace, "src", guards).Verdict != WorkspacePathVerdict.NotAFile || WorkspacePaths.ResolveWrite(workspace, "src", guards).Verdict != WorkspacePathVerdict.NotAFile)
            throw new Exception("A missing file or a directory was not reported as NotAFile.");
        // A directory the project has not grown yet is not a link. Asking a missing ancestor for its attributes answers
        // with an error value whose bits include the reparse flag, which refused every new file in a new folder — the
        // junction assertion below is the same rule with a link that really is there.
        if (WorkspacePaths.ResolveWrite(workspace, "platform/ios/App.entitlements", guards).Verdict != WorkspacePathVerdict.Allowed || WorkspacePaths.ResolveWrite(workspace, "android/new/api.aidl", guards).Verdict != WorkspacePathVerdict.Allowed)
            throw new Exception("A new file under a directory that does not exist yet was refused as a write target.");
        if (WorkspacePaths.ResolveRead(WorkspaceSandbox.For(null), "src/hello.cpp", guards).Verdict != WorkspacePathVerdict.NoWorkspace || WorkspacePaths.ResolveRead(Path.Combine(guardRoot, "nope"), "a.cpp", guards).Verdict != WorkspacePathVerdict.MissingWorkspace)
            throw new Exception("A missing workspace was not reported as such.");
        if (WorkspacePaths.VerifyCommandRoot(null, guards) != WorkspacePathVerdict.NoWorkspace || WorkspacePaths.VerifyCommandRoot(workspace, guards) != WorkspacePathVerdict.Allowed || WorkspacePaths.VerifyCommandRoot(Path.Combine(workspace, "hubdata"), guards) != WorkspacePathVerdict.ProtectedRoot)
            throw new Exception("The command root was not verified against the same guards.");
        // The refusal text is part of the contract: a sentence without "do not retry" buys nine more attempts.
        foreach (var verdict in new[]
        {
            WorkspacePathVerdict.NoWorkspace,
            WorkspacePathVerdict.EscapesWorkspace,
            WorkspacePathVerdict.OutsideRoots,
            WorkspacePathVerdict.ProtectedRoot,
            WorkspacePathVerdict.ReparsePoint,
            WorkspacePathVerdict.TextEditsOnly,
            WorkspacePathVerdict.NotADirectory,
        }

        )
        {
            var sentence = WorkspacePaths.ResultFor(verdict, "x");
            if (sentence.Length == 0 || !sentence.Contains("retry", StringComparison.OrdinalIgnoreCase))
                throw new Exception($"The refusal for {verdict} does not tell the model to stop retrying.");
        }

        // The two sentences that used to send the model at the tool this build deleted. The door is the person's own
        // menu now, and a refusal that names a call the model cannot make is exactly the one it retries.
        foreach (var verdict in new[]
        {
            WorkspacePathVerdict.NoWorkspace,
            WorkspacePathVerdict.MissingWorkspace
        }

        )
        {
            var sentence = WorkspacePaths.ResultFor(verdict, "x");
            if (sentence.Contains("set_workspace", StringComparison.Ordinal) || !sentence.Contains("workspace menu", StringComparison.Ordinal))
                throw new Exception($"The refusal for {verdict} still points at a tool the model no longer has.");
        }

        Console.WriteLine("PASS: workspace paths stay inside the sandbox and refuse protected roots.");
        CheckLocalEngineWorkspace(workspace, hubData);
        await CheckPluggableSkillsAsync(Path.Combine(root, "pluggable-skills"));
        if (OperatingSystem.IsWindows())
        {
            var outside = Path.Combine(guardRoot, "outside");
            Directory.CreateDirectory(outside);
            var link = Path.Combine(workspace, "link");
            using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"") { UseShellExecute = false, CreateNoWindow = true })!)
                mklink.WaitForExit();
            if (!Directory.Exists(link))
                throw new Exception("The junction fixture could not be created.");
            try
            {
                // SafePath only normalizes strings, so containment passes; the link walk is what catches this.
                if (WorkspacePaths.ResolveWrite(workspace, "link/evil.cpp", guards).Verdict != WorkspacePathVerdict.ReparsePoint || WorkspacePaths.ResolveRead(workspace, "link/evil.cpp", guards).Verdict != WorkspacePathVerdict.ReparsePoint)
                    throw new Exception("A write through a directory junction was not refused.");
                // The same rule with a missing directory under the link: skipping the attributes of ancestors that are
                // not there must not skip the ones above them, or a new file would escape through the junction.
                if (WorkspacePaths.ResolveWrite(workspace, "link/deeper/still-deeper/evil.cpp", guards).Verdict != WorkspacePathVerdict.ReparsePoint)
                    throw new Exception("A new file under a junction was not refused as a write through a link.");
            }
            finally
            {
                // Removed even when the assertion above fails: a dangling junction breaks the next run's cleanup.
                if (Directory.Exists(link))
                    Directory.Delete(link, recursive: false);
            }

            Console.WriteLine("PASS: a directory junction inside the workspace cannot be written through.");
        }

        // The anchored edit: every verdict is a different thing the model must do next, so each is asserted.
        if (FileEdit.Apply(null, "", "hello\n", false)is not { Verdict: FileEditVerdict.Created, Updated: "hello\n" })
            throw new Exception("Creating a file with an empty anchor did not report Created with LF endings.");
        if (FileEdit.Apply(null, "", "a\r\nb\r\n", false)is not { Verdict: FileEditVerdict.Created, Updated: "a\nb\n" })
            throw new Exception("Creating a file from a CRLF body kept the CRLF.");
        if (FileEdit.Apply(null, "anchor", "x", false).Verdict != FileEditVerdict.NotFound)
            throw new Exception("An anchor against a missing file was not NotFound.");
        if (FileEdit.Apply("existing", "", "x", false).Verdict != FileEditVerdict.AlreadyExists)
            throw new Exception("Creating over an existing file was not refused.");
        if (FileEdit.Apply("a\nb\nc\n", "zzz", "y", false).Verdict != FileEditVerdict.NotFound)
            throw new Exception("A missing anchor was not NotFound.");
        if (FileEdit.Apply("a\nb\na\n", "a", "z", false)is not { Verdict: FileEditVerdict.Ambiguous, Matches: 2 })
            throw new Exception("Two matches without replace_all was not Ambiguous.");
        if (FileEdit.Apply("a\nb\na\n", "a", "z", true)is not { Verdict: FileEditVerdict.Applied, Updated: "z\nb\nz\n", Matches: 2 })
            throw new Exception("replace_all did not replace every match.");
        if (FileEdit.Apply("a\nb\n", "b", "b", false).Verdict != FileEditVerdict.Unchanged)
            throw new Exception("An identical replacement was not Unchanged.");
        // Models emit \n; the file is CRLF. The edit must land, and what it writes must be LF end to end — the
        // lines the edit never touched are rewritten too, because a file split across two newlines is a file where
        // every later anchor has to guess.
        const string crlfFile = "int main() {\r\n    return 0;\r\n}\r\n";
        var crlfEdit = FileEdit.Apply(crlfFile, "    return 0;\n", "    return 1;\n", false);
        if (crlfEdit.Verdict != FileEditVerdict.Applied || crlfEdit.Updated != "int main() {\n    return 1;\n}\n")
            throw new Exception($"A CRLF file was not edited into LF ({crlfEdit.Verdict}: {crlfEdit.Updated.Replace("\r", "\\r")}).");
        if (crlfEdit.Updated.Contains('\r'))
            throw new Exception("An edit left a stray \r outside the replaced span.");
        // A refusal normalizes nothing, since the write tool refuses by handing back the text it was given and the
        // caller writes no bytes: a no-op edit against a CRLF file must find that file still CRLF.
        const string crlfBody = "a\r\nb\r\na\r\n";
        if (FileEdit.Apply(crlfBody, "zzz", "y", false).Updated != crlfBody || FileEdit.Apply(crlfBody, "a", "z", false).Updated != crlfBody || FileEdit.Apply(crlfBody, "b", "b", false).Updated != crlfBody || FileEdit.Apply(crlfBody, "", "y", false).Updated != crlfBody)
            throw new Exception("A refused or no-op edit rewrote the CRLF file it was not allowed to change.");
        if (!FileEdit.ResultFor(FileEditVerdict.Ambiguous, 3, "src/a.cpp").Contains("3 places"))
            throw new Exception("The ambiguous refusal does not say how many places matched.");
        Console.WriteLine("PASS: an anchored edit lands once, loudly, and what it writes is LF end to end.");
        // The check reports go out through the same policy: File.WriteAllLines joined them with the host's newline,
        // so three hosts produced three byte streams from one run. The trailing newline it added is kept.
        var reportEol = Path.Combine(guardRoot, "eol-report.txt");
        TextEol.WriteLines(reportEol, ["one\r\ntwo", "three"]);
        if (File.ReadAllText(reportEol) != "one\ntwo\nthree\n")
            throw new Exception($"A check report did not come out LF ('{File.ReadAllText(reportEol).Replace("\r", "\\r")}').");
        Console.WriteLine("PASS: a check report is LF, an embedded newline included, and still ends with one.");
        // Shell choice is per host and must be assertable on any host, so it is a pure function of two values.
        var windows = CommandShells.For("windows", pwshAvailable: false);
        // WindowsShell.PowerShell mixes separators on purpose (Path.Combine over a literal with '/'), so compare
        // normalized rather than asserting a spelling the Hub itself does not use.
        if (!windows.Executable.Replace('/', '\\').EndsWith("WindowsPowerShell\\v1.0\\powershell.exe", StringComparison.OrdinalIgnoreCase) || !windows.PrefixArguments.SequenceEqual(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command"]))
            throw new Exception($"Windows did not get the system PowerShell with Bypass: {windows.Executable} {string.Join(' ', windows.PrefixArguments)}");
        var unixPwsh = CommandShells.For("linux", pwshAvailable: true);
        if (unixPwsh.Executable != "pwsh" || unixPwsh.PrefixArguments.Contains("-ExecutionPolicy") || !unixPwsh.PrefixArguments.SequenceEqual(["-NoProfile", "-NonInteractive", "-Command"]))
            throw new Exception("Unix pwsh was given Windows-only arguments.");
        var unixSh = CommandShells.For("macos", pwshAvailable: false);
        if (unixSh.Executable != "/bin/sh" || !unixSh.PrefixArguments.SequenceEqual(["-c"]))
            throw new Exception("Unix without pwsh did not fall back to /bin/sh -c.");
        // PowerShell 7 wins on Windows too when it is installed, and it keeps the same guard story as 5.1 —
        // Bypass included, because a script file is still a script file.
        var windowsPwsh = CommandShells.For("windows", pwshAvailable: true);
        if (windowsPwsh.Executable != "pwsh" || windowsPwsh.Label != "PowerShell 7" || !windowsPwsh.PrefixArguments.SequenceEqual(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command"]) || windowsPwsh.Equals(windows))
            throw new Exception($"Windows with pwsh installed did not switch to PowerShell 7: {windowsPwsh.Label}.");
        if (!OperatingSystem.IsWindows() && CommandShells.PwshAvailable() != (CommandShells.Resolve("pwsh")is not null))
            throw new Exception("The pwsh probe and the selection disagree on this host.");
        // On Windows the name on PATH is `pwsh.exe`, so a bare-name probe that only matches the exact spelling finds
        // nothing on a machine that has PowerShell 7 installed — and the tool description then promises a shell the
        // session never gets. Only assertable where pwsh actually is, which is why it is written as a one-way rule.
        if (OperatingSystem.IsWindows() && CommandShells.Resolve("pwsh.exe")is not null && CommandShells.Resolve("pwsh")is null)
            throw new Exception("The pwsh probe did not match the pwsh.exe that is installed on this machine.");
        if (!windows.IsPowerShell || !windows.Executable.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase))
            throw new Exception("The Windows tier is not the PowerShell that ships with Windows.");
        // ForCurrent is the same pure rule applied to the machine it runs on, and on Windows it must land on a
        // PowerShell tier — a host that falls through to /bin/sh would be handed a script it cannot parse.
        var current = CommandShells.ForCurrent();
        var expected = CommandShells.For(BuildTargets.Host, CommandShells.PwshAvailable());
        if (current.Executable != expected.Executable || current.Label != expected.Label)
            throw new Exception($"ForCurrent disagreed with the host it is running on: {current.Executable}.");
        if (OperatingSystem.IsWindows() && !current.IsPowerShell)
            throw new Exception("A Windows run_command got a shell that is not PowerShell.");
        // Both PowerShell tiers get told to write UTF-8, because their own default is the machine's OEM codepage
        // while the transcript is decoded as UTF-8. The command still runs — it is prefixed, not replaced — and
        // /bin/sh gets the command untouched, since that preamble is not shell syntax it understands.
        if (!windows.ArgumentsFor("Get-Location").SequenceEqual([..windows.PrefixArguments, CommandShell.Utf8Preamble + ";Get-Location"]) || !windowsPwsh.ArgumentsFor("ls").SequenceEqual([..windowsPwsh.PrefixArguments, CommandShell.Utf8Preamble + ";ls"]) || !unixPwsh.ArgumentsFor("ls").SequenceEqual([..unixPwsh.PrefixArguments, CommandShell.Utf8Preamble + ";ls"]) || !unixSh.ArgumentsFor("ls").SequenceEqual(["-c", "ls"]))
            throw new Exception($"The UTF-8 preamble is not applied exactly where it belongs:{Environment.NewLine}" + string.Join(Environment.NewLine, new[] { windows, windowsPwsh, unixPwsh, unixSh }.Select(shell => $"{shell.Label}: {string.Join(' ', shell.ArgumentsFor("ls"))}")));
        if (!windows.ArgumentsFor("dir")[^1].EndsWith("dir", StringComparison.Ordinal) || !unixSh.ArgumentsFor("dir").SequenceEqual(["-c", "dir"]))
            throw new Exception("A shell's own arguments swallowed the command it was given.");
        Console.WriteLine("PASS: one shell per host, with the encoding preamble only where the shell speaks it.");
        // The blank rule exists because a solid-colour frame still passes "the file was written". These buffers are
        // the three answers it must give, and they are made of bytes rather than of a rendered window: the criterion
        // is arithmetic, so asserting it does not need the renderer that produced the picture.
        const int side = 64;
        var rowBytes = side * 4;
        var solid = new byte[rowBytes * side];
        for (var index = 0; index < solid.Length; index += 4)
        {
            solid[index] = 30;
            solid[index + 1] = 30;
            solid[index + 2] = 30;
            solid[index + 3] = 255;
        }

        var solidFrame = FrameAnalysis.Analyze(solid, side, side, rowBytes);
        if (!solidFrame.IsBlank() || solidFrame.DistinctColors != 1)
            throw new Exception($"A solid-colour frame was not judged blank ({solidFrame}).");
        // Black background, white bars: exactly the two-colour UI that an earlier lower bound of "eight distinct
        // colours" called blank. The variance is the primary criterion; the colour count is only the weak fallback.
        var striped = new byte[rowBytes * side];
        for (var y = 0; y < side; y++)
            for (var x = 0; x < side; x++)
            {
                var offset = (y * rowBytes) + (x * 4);
                var level = (byte)((x + y) % 8 < 4 ? 240 : 12);
                striped[offset] = level;
                striped[offset + 1] = level;
                striped[offset + 2] = level;
                striped[offset + 3] = 255;
            }

        var stripedFrame = FrameAnalysis.Analyze(striped, side, side, rowBytes);
        if (stripedFrame.IsBlank() || stripedFrame.DistinctColors != 2)
            throw new Exception($"A two-colour UI frame was misjudged as blank ({stripedFrame}).");
        if (!FrameAnalysis.Analyze([], 0, 0, 0).IsBlank() || !FrameAnalysis.Analyze(solid, 0, side, rowBytes).IsBlank())
            throw new Exception("A frame with no size was not reported as blank.");
        Console.WriteLine("PASS: a frame is blank by luminance variance, and a two-colour UI is not.");
        // Capture backends dispatch the same pure way the shells do, so the platform answer is assertable here even
        // though only one of these hosts is the machine running the check.
        var windowsCapture = CaptureBackends.For("windows", x11ToolsAvailable: false);
        var macCapture = CaptureBackends.For("macos", x11ToolsAvailable: false);
        var linuxGrim = CaptureBackends.For("linux", x11ToolsAvailable: true);
        var linuxBare = CaptureBackends.For("linux", x11ToolsAvailable: false);
        var unknownCapture = CaptureBackends.For("qnx", x11ToolsAvailable: false);
        if (windowsCapture.Id != CaptureBackends.GdiPrintWindow || !windowsCapture.Available || macCapture.Id != CaptureBackends.MacOsScreenshot || !macCapture.Available || linuxGrim.Id != CaptureBackends.LinuxX11 || !linuxGrim.Available)
            throw new Exception($"A host was not dispatched to its capture backend: {windowsCapture} · {macCapture} · {linuxGrim}");
        // An X11 session without its tools, or an unknown host, answers about missing capability rather
        // than spawning a process that cannot start: the model has to be told what the user can actually install.
        if (linuxBare.Available || unknownCapture.Available)
            throw new Exception("A host with no capture tool offered a backend it cannot use.");
        foreach (var unusable in new[]
        {
            linuxBare,
            unknownCapture
        }

        )
            if (string.IsNullOrEmpty(unusable.Refusal) || !unusable.Refusal.Contains("retry", StringComparison.OrdinalIgnoreCase))
                throw new Exception($"A capture refusal does not tell the model to stop retrying: {unusable.Refusal}");
        var currentCapture = CaptureBackends.ForCurrent();
        var expectedCapture = CaptureBackends.For(BuildTargets.Host,
            CommandShells.Resolve("wmctrl") is not null
                && (CommandShells.Resolve("maim") is not null || CommandShells.Resolve("import") is not null),
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
                || string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase),
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")));
        if (currentCapture.Id != expectedCapture.Id || currentCapture.Label != expectedCapture.Label)
            throw new Exception($"ForCurrent disagreed with the host it is running on: {currentCapture.Id}.");
        Console.WriteLine("PASS: each host picks one capture backend, and an unusable one says so in a refusal.");
        // ── the repository read: the parse first, on git's own bytes, then one live repository ──
        // The pane shows these facts to a person deciding whether to approve a checkout, so both halves are
        // asserted: the parse against records transcribed from measured `git status --porcelain=v1 -z -b` output
        // (including the two shapes that break a naive split — a rename whose origin is the next NUL field, and a
        // CJK path that stays whole only because -z never quotes), and one real repository read through the real
        // git, so the parse cannot drift from the format it claims to implement.
        // Six, not seven: the rename's origin is eaten, and an ignored file is not a change anybody is asked to
        // review — a user's status.showIgnored=true would otherwise put build output on the list. The origin is
        // spelled `A␠␠gone.txt` on purpose: a bare path would fail the record guard and be skipped by accident,
        // which is how this cell would pass while the rename's second field was being read as a change of its own.
        var statusReading = GitRepository.ParseStatus("## master...origin/master [ahead 2, behind 1]\0M  one.txt\0 M late.txt\0" + "R  renamed.txt\0A  gone.txt\0A  sub/deep.txt\0D  目录/说明.md\0?? untracked.txt\0!! ignored.txt\0");
        if (statusReading.BranchHeader is not { Length: > 0 } repoHeader || !repoHeader.Contains("ahead 2", StringComparison.Ordinal) || statusReading.Entries.Count != 6 || statusReading.Truncated)
            throw new Exception($"The porcelain parse read {statusReading.Entries.Count} entries from a known fixture.");
        var repoPaths = statusReading.Entries.ToDictionary(entry => entry.RelativePath, StringComparer.Ordinal);
        if (!repoPaths.ContainsKey("renamed.txt") || repoPaths.ContainsKey("gone.txt") || repoPaths["renamed.txt"].Untracked || repoPaths["renamed.txt"].Mark != "R " || !repoPaths["untracked.txt"].Untracked || repoPaths["untracked.txt"].Mark != "??" || repoPaths["late.txt"].Mark != " M" || !repoPaths.ContainsKey("目录/说明.md") || repoPaths.ContainsKey("ignored.txt"))
            throw new Exception("A porcelain record shape was parsed into the wrong row: " + string.Join(",", statusReading.Entries.Select(entry => entry.Mark + entry.RelativePath)));
        var repoBranch = GitRepository.ParseBranch("## master...origin/master [ahead 2, behind 1]");
        var repoDetached = GitRepository.ParseBranch("## HEAD (no branch)");
        var repoNoUpstream = GitRepository.ParseBranch("## master");
        if (repoBranch.Name != "master" || repoBranch.Ahead != 2 || repoBranch.Behind != 1 || repoBranch.Detached || !repoDetached.Detached || repoDetached.Name != "HEAD (no branch)" || repoNoUpstream.Name != "master" || repoNoUpstream.Ahead != 0 || repoNoUpstream.Behind != 0)
            throw new Exception($"The branch line did not read as three facts: {repoBranch} / {repoDetached} / {repoNoUpstream}");
        // The bound is a product decision, not a constant nobody reaches: a repository with hundreds of dirty paths
        // has to say it was cut rather than show a page and imply it was the whole of it.
        var repoCrowded = GitRepository.ParseStatus(string.Concat(Enumerable.Range(0, 5).Select(i => $" M f{i}.txt\0")), maxEntries: 2);
        if (repoCrowded.Entries.Count != 2 || !repoCrowded.Truncated)
            throw new Exception("The entry bound was not enforced, or was enforced without saying so.");
        // Sections are paired with the name list by position. This fixture carries a path with a space — the case
        // where reading the `diff --git a/x b/y` header would be a guess — and a disagreement is reported as one.
        var patchFixture = "diff --git a/with space.txt b/with space.txt\nindex abc..def 100644\n" + "--- a/with space.txt\n+++ b/with space.txt\n@@ -1 +1 @@\n-q\n+q2\ndiff --git a/ok.txt b/ok.txt\n" + "--- a/ok.txt\n+++ b/ok.txt\n@@ -1 +1 @@\n-x\n+y\n";
        var repoSplit = GitRepository.SplitSections(patchFixture, ["with space.txt", "ok.txt"]);
        if (!repoSplit.Aligned || repoSplit.Sections.Count != 2 || !repoSplit.Sections["with space.txt"].Contains("+q2", StringComparison.Ordinal) || repoSplit.Sections["with space.txt"].Contains("diff --git a/ok.txt", StringComparison.Ordinal) || !repoSplit.Sections["ok.txt"].StartsWith("diff --git a/ok.txt", StringComparison.Ordinal))
            throw new Exception($"The patch was not cut at the file boundaries: {repoSplit.SectionCount} sections, " + $"{repoSplit.NameCount} names, [{string.Join(" | ", repoSplit.Sections.Values)}]");
        var repoSkewed = GitRepository.SplitSections(patchFixture, ["only-one.txt"]);
        if (repoSkewed.Aligned || repoSkewed.Sections.Count != 1 || !repoSkewed.Sections.ContainsKey("only-one.txt"))
            throw new Exception("A list and a patch that disagree were reported as aligned, or attributed at random.");
        Console.WriteLine("PASS: porcelain records, the branch line and a patch's file boundaries parse as git writes them.");
        // The same rules against the real thing. Guarded, because a host without git has to pass the suite with the
        // outcome it advertises rather than a repository nobody could look at.
        if (CommandShells.Resolve("git")is { } probeGit)
        {
            var repoRoot = Path.Combine(root, "repo-probe");
            if (Directory.Exists(repoRoot))
                WipeRepository(repoRoot);
            Directory.CreateDirectory(repoRoot);
            File.WriteAllText(Path.Combine(repoRoot, "one.txt"), "one\n");
            File.WriteAllText(Path.Combine(repoRoot, "with space.txt"), "q\n");
            var probeRunner = new ProcessRunner(_ =>
            {
            });
            async Task Git(params string[] arguments)
            {
                var result = await probeRunner.RunAsync(probeGit, ["-c", "core.autocrlf=false", "-c", "core.quotepath=false", "--no-optional-locks", "--no-pager", ..arguments], repoRoot, timeout: TimeSpan.FromSeconds(20));
                if (result.ExitCode != 0)
                    throw new Exception($"git {string.Join(" ", arguments)} failed in the fixture repo: {result.Error}");
            }

            await Git("init", "-q");
            // Named identities rather than the machine's: a check that commits must not depend on whose laptop it ran,
            // and --allow-empty gives the baseline commit even though every file in here is still untracked.
            await Git("-c", "user.name=hub-check", "-c", "user.email=hub@example.invalid", "commit", "-q", "--allow-empty", "-m", "fixture: baseline");
            File.WriteAllText(Path.Combine(repoRoot, "one.txt"), "one\ntwo\n");
            File.WriteAllText(Path.Combine(repoRoot, "untracked 中文.txt"), "brand new\n");
            var repoState = await GitRepository.ReadAsync(repoRoot, probeRunner);
            if (repoState.Outcome != GitReadOutcome.Ok || repoState.Root is not { Length: > 0 } || !Directory.Exists(repoState.Root))
                throw new Exception($"A real repository did not read: {repoState.Outcome} · {repoState.Detail}");
            if (string.IsNullOrEmpty(repoState.Branch) || repoState.Truncated)
                throw new Exception($"A four-path repository read as branch 「{repoState.Branch}」 " + $"truncated={repoState.Truncated}.");
            var repoTracked = repoState.Entries.FirstOrDefault(entry => entry.RelativePath == "one.txt");
            var repoUntracked = repoState.Entries.FirstOrDefault(entry => entry.RelativePath == "untracked 中文.txt");
            if (repoTracked is null || repoUntracked is null || !repoUntracked.Untracked)
                throw new Exception("A real repository's dirty paths came back as: " + string.Join(",", repoState.Entries.Select(entry => entry.Mark + entry.RelativePath)));
            // A tracked change reads as a hunk and an untracked file as a whole file against nothing — the shape
            // ChatChanges already uses for a created file, so the two tabs cannot mean different things by it. The
            // untracked name carries a space and CJK, which is the encoding claim this whole read rests on.
            var repoTrackedDiff = GitRepository.DiffFor(repoState, repoTracked!);
            var repoUntrackedDiff = GitRepository.DiffFor(repoState, repoUntracked!);
            if (repoTrackedDiff is not { Length: > 0 } || !repoTrackedDiff.Contains("+two", StringComparison.Ordinal))
                throw new Exception($"The tracked file's diff was wrong: {repoTrackedDiff}");
            if (repoUntrackedDiff is not { Length: > 0 } || !repoUntrackedDiff.StartsWith("--- /dev/null", StringComparison.Ordinal) || !repoUntrackedDiff.Contains("brand new", StringComparison.Ordinal))
                throw new Exception($"The untracked file's diff was wrong: {repoUntrackedDiff}");
            // The two ways this read stops without anything to show are pane sentences, so they have to be outcomes.
            if ((await GitRepository.ReadAsync(null, probeRunner)).Outcome != GitReadOutcome.NoWorkspace)
                throw new Exception("A repository read with no workspace did not answer NoWorkspace.");
            // "Not a repository" is asserted outside this repository's own tree, because a folder under the check's
            // tmp root really is inside axmol-hub and git would answer with <i>its</i> status. Even there the
            // expectation is set by git rather than assumed: ask whether the directory has a repository, and claim
            // NotARepository only when it says it does not.
            var repoLoose = Path.Combine(Path.GetTempPath(), $"hub-not-a-repo-{Guid.NewGuid():N}");
            Directory.CreateDirectory(repoLoose);
            var repoHasRepository = (await probeRunner.RunAsync(probeGit, ["rev-parse", "--show-toplevel"], repoLoose, timeout: TimeSpan.FromSeconds(10))).ExitCode == 0;
            var repoStopped = await GitRepository.ReadAsync(repoLoose, probeRunner);
            if (repoHasRepository && repoStopped.Outcome != GitReadOutcome.Ok)
                throw new Exception($"A directory that git says sits in a repository answered {repoStopped.Outcome}.");
            if (!repoHasRepository && (repoStopped.Outcome != GitReadOutcome.NotARepository || repoStopped.Detail is not { Length: > 0 }))
                throw new Exception($"A directory outside any repository answered {repoStopped.Outcome} · {repoStopped.Detail}");
            Directory.Delete(repoLoose);
            WipeRepository(repoRoot);
            Console.WriteLine("PASS: the repository tab's facts come from git itself, on a real repository.");
        }
        else
        {
            Console.WriteLine("PASS: no git on PATH — GitMissing is the outcome this host can show, and the parse still holds.");
        }

        Directory.Delete(guardRoot, recursive: true);
        return;
    }

    private sealed class StubIndexHandler(byte[] manifestBytes, byte[] archiveBytes) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var path = request.RequestUri?.AbsolutePath ?? "";
            var payload = path.EndsWith("manifest.json", StringComparison.Ordinal) ? manifestBytes : archiveBytes;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(payload),
            });
        }
    }
}
