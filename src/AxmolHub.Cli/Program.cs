using AxmolHub.Core;

Console.OutputEncoding = new System.Text.UTF8Encoding(false);

// --json is a **global** flag and may appear anywhere. Strip it before indexing into arguments,
// otherwise `create <root> <name> <parent> --json` would misalign the indices.
// Contract: docs/cli-json-contract.md
var json = Array.Exists(args, argument => argument == "--json");
if (json)
{
    args = Array.FindAll(args, argument => argument != "--json");
}

// Explicit profile overrides keep offline fixtures away from the user's registrations. The data-root
// argument controls content only, just as in the desktop app.
var profileRoot = HubStorageLayout.UserDirectory;
var profileIndex = Array.IndexOf(args, "--profile-root");
if (profileIndex >= 0 && profileIndex + 1 < args.Length)
{
    profileRoot = args[profileIndex + 1];
    args = [.. args.Take(profileIndex), .. args.Skip(profileIndex + 2)];
}
var command = args.Length > 0 ? args[0] : "help";

try
{
    if (args.Contains("--profile-root"))
        throw new ArgumentException("--profile-root requires a directory.");
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    return await RunAsync(args, command, json, stop);
}
catch (OperationCanceledException ex)
{
    return Fail("Cancelled.", 130, ex);
}
catch (Exception ex)
{
    return Fail(ex.ToString(), 1, ex);
}

// Failures must also produce JSON, otherwise consumers would have to parse stderr — exactly what this contract exists to eliminate.
int Fail(string humanMessage, int exitCode, Exception exception)
{
    if (json)
    {
        Console.WriteLine(CliContract.Encode(command, false, exitCode, error: CliContract.Describe(exception)));
    }

    Console.Error.WriteLine(humanMessage);
    return exitCode;
}

async Task<int> RunAsync(string[] arguments, string verb, bool asJson, CancellationTokenSource stop)
{
    // Single exit point: in JSON mode exactly one envelope is written here; in human mode each branch writes its own text.
    int Emit(bool ok, int exitCode, object? data = null)
    {
        if (asJson)
        {
            Console.WriteLine(CliContract.Encode(verb, ok, exitCode, data));
        }

        return exitCode;
    }

    const string help = "Axmol Hub CLI\n  targets\n  verify <data-root> <target>\n  create <data-root> <name> <parent> [cpp|lua] (legacy: <target> [cpp|lua])\n  select <data-root> <project> <target>\n  plan|configure|build <data-root> <project> [Debug|Release]\n  run|serve <data-root> <project>\n  devices <data-root> <android-target>\n  deploy <data-root> <project> <serial>\n  install-tools <data-root> [platform]\n  mirror <data-root> [mirror-id]\nToolchains live inside the Axmol engine tree (its own setup.ps1); Hub uses axmol for builds and axmol run/deploy for launching and deploying.";

    if (arguments.Length == 0 || verb == "help")
    {
        // This must also check asJson: leading help text would make stdout "text + JSON", failing a strict
        // parser immediately — contract §3 rule 1. The first run tripped right here.
        if (!asJson)
        {
            Console.WriteLine(help);
        }

        return Emit(true, 0, new CommandsPayload(
        [
            "targets", "verify", "create", "select", "plan", "configure", "build",
            "run", "serve", "devices", "deploy", "install-tools", "mirror",
        ]));
    }

    if (verb == "targets")
    {
        var descriptors = BuildTargets.All
            .Select(target => new TargetDescriptor(
                target.Id, target.Name, target.Family, target.Architecture,
                target.Hosts, target.Simulator, target.CanBuildOn(BuildTargets.Host), target.MinimumMajorVersion))
            .ToArray();

        if (!asJson)
        {
            foreach (var target in BuildTargets.All)
            {
                Console.WriteLine($"{target.Id,-24} {target.Name,-26} host={string.Join('/', target.Hosts)} current={target.CanBuildOn(BuildTargets.Host)}");
            }
        }

        return Emit(true, 0, new TargetsPayload(descriptors));
    }

    if (verb == "select" && arguments.Length == 4)
    {
        var projectStore = StateStore.ForProfile(arguments[1], profileRoot);
        var project = StateStore.ReadProject(arguments[2]);
        BuildTargets.Select(project, arguments[3]);
        projectStore.SaveProject(project);
        if (!asJson)
        {
            Console.WriteLine($"Selected: {project.Platform}");
        }

        return Emit(true, 0, new ProjectPayload(project));
    }

    // Reads or switches the engine's own dependency/tool mirror. Handled before the arity check
    // below because the query form takes only the data root.
    if (verb == "mirror" && arguments.Length is 2 or 3)
    {
        var mirrorStore = StateStore.ForProfile(arguments[1], profileRoot);
        var mirrorHub = mirrorStore.Load();
        var mirrorEngine = mirrorHub.Engines.FirstOrDefault(candidate => candidate.Path == mirrorHub.DefaultEnginePath)
            ?? mirrorHub.Engines.FirstOrDefault()
            ?? throw new InvalidOperationException("No engine is registered in this data root. Import one first.");

        // An unknown mirror id must throw rather than "write something close": EngineMirror.Apply
        // validates against the mirrors the engine itself declares.
        if (arguments.Length == 3) EngineMirror.Apply(mirrorEngine, arguments[2]);

        var available = EngineMirror.Options(mirrorEngine).Select(option => option.Id).ToArray();
        if (!asJson)
        {
            Console.WriteLine($"{mirrorEngine}: {EngineMirror.Current(mirrorEngine)} (available: {string.Join(", ", available)})");
        }

        return Emit(true, 0, new MirrorPayload(mirrorEngine.Version, mirrorEngine.Path, EngineMirror.Current(mirrorEngine), available));
    }

    if (arguments.Length < 3)
    {
        throw new ArgumentException("Missing arguments. Run help.");
    }

    await HostEnvironment.EnsureAsync(stop.Token);
    var store = StateStore.ForProfile(arguments[1], profileRoot);
    Directory.CreateDirectory(Path.Combine(store.Root, "tools"));
    var log = new HubLog(Path.Combine(store.Root, "logs"));
    void Write(string message) { Console.Error.WriteLine(message); log.Write(message); }
    var runner = new ProcessRunner(Write);
    var tools = Path.Combine(store.Root, "tools");
    var platform = new PlatformBuildService(runner);
    var commandLine = new EngineCommandLine(runner);

    if (verb == "create" && arguments.Length is >= 4 and <= 6)
    {
        // Keep the legacy explicit-target argument; the new flow may specify only the script kind, with the target chosen at build time.
        var target = arguments.Length > 4 && arguments[4] is not ("cpp" or "lua") ? arguments[4] : null;
        if (target != null) BuildTargets.Get(target);
        var projectType = arguments.Length == 6 ? arguments[5] : arguments.Length == 5 && target == null ? arguments[4] : "cpp";
        var hub = store.Load();
        var selected = hub.Engines.FirstOrDefault(e => e.Path == hub.DefaultEnginePath) ?? throw new InvalidOperationException("Set a default engine in this data root first.");
        var creator = new ProjectService(runner, commandLine, new EnginePrebuiltState(store.Root));
        var project = await creator.CreateAsync(arguments[2], arguments[3], selected, stop.Token, projectType);
        if (target != null) BuildTargets.Select(project, target);
        store.SaveProject(project);
        if (!asJson)
        {
            Console.WriteLine("Created: " + project.Path);
        }

        return Emit(true, 0, new ProjectPayload(project));
    }

    if (verb == "install-tools")
    {
        // The semantics changed: no longer "Hub downloads and installs per a manifest", but **runs the engine's own setup.ps1 for you**.
        // The toolchain lands in <engine>/tools/external and its version source of truth is <engine>/1k/build.profiles.
        var hub = store.Load();
        var installEngine = hub.Engines.FirstOrDefault(candidate => candidate.Path == hub.DefaultEnginePath) ?? hub.Engines.FirstOrDefault()
            ?? throw new InvalidOperationException("Import an Axmol engine first (its setup.ps1 prepares the toolchain).");
        var hostTarget = BuildTargets.All.FirstOrDefault(candidate => candidate.CanBuildOn(BuildTargets.Host)) ?? BuildTargets.All[0];
        var platformArg = arguments.Length > 2 ? arguments[2] : AxmolCommandMap.Target(hostTarget).Platform;
        var outcome = await new EngineSetupService(commandLine, store.Root).RunAsync(installEngine, new SetupOptions(platformArg), stop.Token);
        if (!asJson)
        {
            Console.WriteLine($"{installEngine}: {outcome.Describe()}");
        }

        return Emit(outcome.Succeeded, outcome.Succeeded ? 0 : 1,
            new SetupPayload(installEngine.Version, platformArg, outcome.Outcome.ToString(), outcome.ExitCode));
    }

    if (verb == "verify")
    {
        // The toolchain source of truth is the engine tree: expected versions come from <engine>/1k/build.profiles, installed ones land in <engine>/tools/external.
        var hub = store.Load();
        var verifyEngine = hub.Engines.FirstOrDefault(candidate => candidate.Path == hub.DefaultEnginePath) ?? hub.Engines.FirstOrDefault();
        var rows = verifyEngine is null
            ? [new ToolchainComponent("Axmol engine", ComponentStatus.Missing, "No engine is registered in this data root. Import one and run its setup.ps1.")]
            : await new EngineToolchain(runner).InspectAsync(verifyEngine, arguments[2], stop.Token);
        if (!asJson)
        {
            foreach (var row in rows) Console.WriteLine($"{row.Name}: {row.Status}\n{row.Details}");
        }

        // "Some components missing" is **data**, not an exception: ok:false + exitCode:2, but data still carries the list.
        var broken = rows.Any(row => row.Status is ComponentStatus.Missing or ComponentStatus.Broken);
        var payload = new VerifyPayload(
            arguments[2],
            rows.Select(row => new ComponentDescriptor(row.Name, row.Status.ToString(), row.Details, row.Executable)).ToArray());
        return Emit(!broken, broken ? 2 : 0, payload);
    }

    if (verb == "devices")
    {
        var target = BuildTargets.Get(arguments[2]);
        if (target.Family != "android") throw new InvalidOperationException("Device query requires an Android target.");
        // Resolve the SDK like the engine, including android-sdk and the legacy adt/sdk layout.
        var deviceState = store.Load();
        var deviceEngine = deviceState.Engines.FirstOrDefault(candidate => candidate.Path == deviceState.DefaultEnginePath)
            ?? deviceState.Engines.FirstOrDefault()
            ?? throw new InvalidOperationException("Import an Axmol engine first: adb comes from the engine tree.");
        var devices = await new AndroidDeviceService(runner, deviceEngine)
            .DevicesAsync(cancellation: stop.Token);
        if (!asJson)
        {
            foreach (var device in devices) Console.WriteLine($"{device.Serial}\t{device.State}\t{device.Details}");
        }
        return Emit(true, 0, new DevicesPayload(devices.Select(device => new DeviceDescriptor(device.Serial, device.State, device.Details)).ToArray()));
    }

    var entry = StateStore.ReadProject(arguments[2]);
    if (verb is "plan" or "configure" or "build" && arguments.Length > 3)
    {
        BuildConfigurations.Validate(arguments[3]);
        if (verb == "plan") entry.Configuration = arguments[3];
        else BuildTargets.Select(entry, entry.Platform, arguments[3]);
    }

    var state = store.Load();
    var engine = entry.IsPlainCmake
        ? state.Engines.FirstOrDefault(e => e.Path == state.DefaultEnginePath)
            ?? state.Engines.FirstOrDefault()
            ?? throw new InvalidOperationException("Import an Axmol engine first (its axmol CLI builds CMake projects).")
        : state.Engines.FirstOrDefault(e => e.Version == entry.Version && e.Channel == entry.Channel)
            ?? throw new InvalidOperationException("Required engine version/channel is not registered in this data root.");
    var service = new ProjectService(runner, commandLine, new EnginePrebuiltState(store.Root));
    switch (verb)
    {
        case "plan":
            var plan = PlatformBuildService.Plan(entry, engine, false, new EnginePrebuiltState(store.Root));
            // The bare-JSON shape retired with schema 2 (see docs/cli-json-contract.md §6):
            // without --json it prints human-readable text, consistent with the other verbs.
            if (!asJson)
            {
                Console.WriteLine($"{entry.Platform} · {entry.Configuration}");
                Console.WriteLine(plan.ToString());
            }

            return Emit(true, 0, new PlanPayload(plan));

        case "configure":
        case "build":
            entry.BuildStatus = verb == "configure" ? "Configuring" : "Building"; store.SaveProject(entry);
            try
            {
                await service.BuildAsync(entry, engine, verb == "configure", stop.Token,
                    entry.Configuration == "Release" && BuildTargets.Get(entry.Platform).Family == "android" ? AndroidSigningPasswords.FromEnvironment() : null);
                entry.BuildStatus = verb == "configure" ? "Configured" : "Succeeded";
            }
            catch { entry.BuildStatus = "Failed"; throw; }
            finally { store.SaveProject(entry); }

            var executable = verb == "configure" ? null : service.TryFindExecutable(entry);
            if (!asJson)
            {
                Console.WriteLine(verb == "configure" ? "Configured." : executable is null ? "Built." : "Built: " + executable);
            }

            return Emit(true, 0, new BuildPayload(entry, entry.BuildStatus, executable));

        case "run":
            // The exit code is deliberately the launched program's own exit code, so ok:true and exitCode can point in different directions.
            var runExit = (await service.RunAsync(entry, engine, stop.Token)).ExitCode;
            return Emit(true, runExit, new ChildExitPayload(runExit));

        case "serve":
            if (entry.Platform != "wasm32") throw new InvalidOperationException("serve is only available for WebAssembly.");
            var serveExit = (await platform.RunAsync(entry, engine, commandLine, stop.Token, openBrowser: false)).ExitCode;
            return Emit(true, serveExit, new ChildExitPayload(serveExit));

        case "deploy":
            if (arguments.Length != 4 || BuildTargets.Get(entry.Platform).Family != "android") throw new ArgumentException("deploy <data-root> <Android-project> <serial>");
            var deployExit = (await platform.RunAsync(entry, engine, commandLine, stop.Token, deviceSerial: arguments[3], deployOnly: true)).ExitCode;
            return Emit(true, deployExit, new ChildExitPayload(deployExit));

        default:
            throw new ArgumentException("Unknown command. Run help.");
    }
}
