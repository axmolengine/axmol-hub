using System.IO.Compression;
using System.Text.Json;
using AxmolHub.Core;
using static CheckSupport;

internal static class BuildResultChecks
{
    internal static async Task RunAsync(string root)
    {
        var fixture = Path.Combine(root, "build-result-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixture);
        try
        {
            DefaultChecks.RunBuildLayoutChecks(fixture);
            // An isolated command-line engine exercises the real invocation and receipt path without a toolchain.
            var engineRoot = Path.Combine(fixture, "engine");
            var engine = CommandEngine(engineRoot, "fixture");
            var script = Path.Combine(engineRoot, "tools/cmdline/axmol.ps1");
            var project = new ProjectEntry { Name = "HelloAxmol", Path = Path.Combine(fixture, "project"), Version = engine.Version, Channel = engine.Channel, Platform = "android-arm64", Configuration = "Debug" };
            Directory.CreateDirectory(project.Path);
            File.WriteAllText(Path.Combine(project.Path, "CMakeLists.txt"), "# fixture\n");
            File.WriteAllText(Path.Combine(project.Path, ".axproj"), "engine_version=2.11.5\nproject_type=cpp\n");
            StateStore.LockProject(project);
            var apkDirectory = Path.GetFullPath(Path.Combine(project.Path, "proj.android/app/build/outputs/apk/debug"));
            Directory.CreateDirectory(apkDirectory);
            var apk = Path.Combine(apkDirectory, "app-debug.apk");
            using (var archive = ZipFile.Open(apk, ZipArchiveMode.Create)) archive.CreateEntry("lib/arm64-v8a/libHelloAxmol.so");
            var protocol = ProjectBuildResult.Marker + JsonSerializer.Serialize(new
            {
                version = 1, buildDir = (string?)null, config = "Debug", targetOS = "android", targetCPU = "arm64",
                artifacts = new[] { new { target = project.Name, path = apk } }
            });
            void Emit(string line) => File.WriteAllText(script, "[Console]::WriteLine('" + line.Replace("'", "''") + "')\nexit 0\n");
            var runner = new ProcessRunner(_ => { });
            var service = new ProjectService(runner, EngineCli(runner), new EnginePrebuiltState(fixture));
            var receipt = Path.Combine(project.Path, ProjectService.MarkerDirectory, "build.json");
            Emit(protocol);
            await service.BuildAsync(project, engine);
            var reported = ProjectService.ReadBuildResult(project);
            Check(reported.BuildDirectory is null && reported.Source == BuildResultSource.EngineProtocol && service.FindExecutable(project) == apk,
                "Android protocol result with null buildDir survives the real build/receipt/artifact flow on an old version number");
            foreach (var invalid in new[] { "{bad-json", protocol[ProjectBuildResult.Marker.Length..].Replace("\"version\":1", "\"version\":2"), protocol[ProjectBuildResult.Marker.Length..].Replace("\"arm64\"", "\"x64\"") })
            {
                Emit(ProjectBuildResult.Marker + invalid);
                await Reject<InvalidDataException>(() => service.BuildAsync(project, engine), "Invalid engine result cannot fall back to an existing legacy APK");
                Check(!File.Exists(receipt), "Rejected build result leaves no stale success receipt");
            }
            Emit(protocol);
            await service.BuildAsync(project, engine);
            File.WriteAllText(script, "exit 7\n");
            await Reject<InvalidOperationException>(() => service.BuildAsync(project, engine), "Nonzero engine exit is not a successful build");
            Check(!File.Exists(receipt), "Failed process invalidates the preceding artifact receipt");
            Emit(protocol);
            await service.BuildAsync(project, engine);
            await service.BuildAsync(project, engine, configureOnly: true);
            Check(!File.Exists(receipt), "Configure-only does not register runnable artifacts even if output contains a result");

            File.WriteAllText(script, "exit 0\n");
            var otherAbi = Path.Combine(apkDirectory, "app-x64-debug.apk");
            File.WriteAllText(otherAbi, "unselected fixture");
            var metadata = Path.Combine(apkDirectory, "output-metadata.json");
            StateStore.WriteJson(metadata, new { variantName = "debug", elements = new[] {
                new { outputFile = Path.GetFileName(apk), filters = new[] { new { filterType = "ABI", value = "arm64-v8a" } } },
                new { outputFile = Path.GetFileName(otherAbi), filters = new[] { new { filterType = "ABI", value = "x86_64" } } }
            } });
            await service.BuildAsync(project, engine);
            Check(ProjectService.ReadBuildResult(project).Source == BuildResultSource.LegacyDiscovery && service.FindExecutable(project) == apk,
                "Legacy Android build reads Gradle variant/ABI metadata without requiring a native build directory");
            var flavor = Path.Combine(project.Path, "proj.android/app/build/outputs/apk/demo/debug");
            Directory.CreateDirectory(flavor);
            File.Copy(apk, Path.Combine(flavor, "demo.apk"));
            StateStore.WriteJson(Path.Combine(flavor, "output-metadata.json"), new { variantName = "demoDebug", elements = new[] { new { outputFile = "demo.apk", filters = Array.Empty<object>() } } });
            // Both outputs target the same ABI, so neither timestamps nor arbitrary flavor ordering can decide.
            StateStore.WriteJson(metadata, new { variantName = "debug", elements = new[] { new { outputFile = Path.GetFileName(apk), filters = Array.Empty<object>() } } });
            await Reject<InvalidDataException>(() => service.BuildAsync(project, engine), "Ambiguous Gradle variants never pick the newest APK");
            Directory.Delete(Path.GetDirectoryName(flavor)!, true);
            File.Delete(metadata);
            File.Delete(otherAbi);
            await service.BuildAsync(project, engine);
            Check(service.FindExecutable(project) == apk, "Legacy standard-output fallback checks APK ABI when Gradle metadata is absent");
            File.Delete(apk);
            await Reject<InvalidDataException>(() => Task.Run(() => service.FindExecutable(project)), "Recorded artifact lookup never rescans when its file disappears");

            await RunPlainCmakeChecksAsync(fixture, engine, script, service);
        }
        finally { Directory.Delete(fixture, true); }
    }

    private static async Task RunPlainCmakeChecksAsync(string fixture, EngineEntry engine, string script, ProjectService service)
    {
        var cmakeRoot = Path.Combine(fixture, "plain-cmake");
        Directory.CreateDirectory(cmakeRoot);
        File.WriteAllText(Path.Combine(cmakeRoot, "CMakeLists.txt"), "cmake_minimum_required(VERSION 3.20)\nproject(plain_cmake)\nadd_library(plain_cmake STATIC foo.cpp)\n");
        Check(StateStore.IsPlainCmakeDirectory(cmakeRoot), "Plain CMake directory without .axproj or lock is detected");
        await Reject<InvalidDataException>(() => Task.Run(() => StateStore.ReadProject(cmakeRoot)), "Unlocked plain CMake folder still requires explicit import before ReadProject");

        var cmakeProject = StateStore.CreatePlainCmakeProject(cmakeRoot, engine.Version);
        StateStore.LockProject(cmakeProject);
        var loaded = StateStore.ReadProject(cmakeRoot);
        Check(loaded.IsPlainCmake && loaded.ProjectType == ProjectService.PlainCmakeType && loaded.Version.Length == 0 && loaded.Channel.Length == 0,
            "Plain CMake project persists without binding an Axmol engine version or channel");

        // Plain CMake Android NDK builds without proj.android/gradlew skip APK release signing; adding gradlew enables it.
        BuildTargets.Select(cmakeProject, "android-arm64", "Release");
        BuildConfigurations.ValidateTarget(cmakeProject);
        var gradleDir = Path.Combine(cmakeRoot, "proj.android");
        Directory.CreateDirectory(gradleDir);
        File.WriteAllText(Path.Combine(gradleDir, "gradlew"), "#!/bin/sh\n");
        await Reject<InvalidOperationException>(() => Task.Run(() => BuildConfigurations.ValidateTarget(cmakeProject)),
            "Plain CMake Android project with proj.android/gradlew still requires release signing");
        Directory.Delete(gradleDir, true);

        // Empty AXMOL_BUILD_RESULT artifacts succeed for plain CMake builds and return null from TryFindExecutable.
        var emptyProtocol = ProjectBuildResult.Marker + JsonSerializer.Serialize(new
        {
            version = 1, buildDir = (string?)null, config = "Release", targetOS = "android", targetCPU = "arm64",
            artifacts = Array.Empty<object>()
        });
        File.WriteAllText(script, "[Console]::WriteLine('" + emptyProtocol.Replace("'", "''") + "')\nexit 0\n");
        await service.BuildAsync(cmakeProject, engine);
        Check(service.TryFindExecutable(cmakeProject) is null, "Plain CMake build with empty artifacts succeeds without a runnable executable");
        await Reject<InvalidOperationException>(() => Task.Run(() => service.FindExecutable(cmakeProject)),
            "Running a plain CMake build with no runnable artifact reports a clear error");

        // Legacy engine output (no AXMOL_BUILD_RESULT) also succeeds for plain CMake projects without Axmol artifact layout.
        File.WriteAllText(script, "exit 0\n");
        await service.BuildAsync(cmakeProject, engine);
        Check(ProjectService.ReadBuildResult(cmakeProject).Source == BuildResultSource.LegacyDiscovery && service.TryFindExecutable(cmakeProject) is null,
            "Legacy plain CMake build succeeds even when no Axmol-layout artifact exists");

        // AI assistant stays in general mode for plain CMake projects without Axmol metadata.
        var guards = WorkspacePaths.GuardsForWorkspace(Path.Combine(fixture, "hub-data"), [engine]);
        var scope = new WorkspaceToolScope(cmakeRoot, guards, Path.Combine(fixture, "hub-data"), "cmake-check", [], null)
        {
            Engines = [engine],
            Sandbox = new WorkspaceSandbox(cmakeRoot, [engine.Path], []),
        };
        Check(AxmolSkillEngine.Resolve(scope).Status == AxmolEngineStatus.NotAxmolWorkspace,
            "Plain CMake project does not trigger Axmol workspace digest");
    }
}
