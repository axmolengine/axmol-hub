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
            RunLogDiagnosticLocationChecks();
        }
        finally { Directory.Delete(fixture, true); }
    }

    private static void RunLogDiagnosticLocationChecks()
    {
        // Clang/GCC with Hub ISO timestamp, line and column.
        const string clangFull = "2026-12-04T21:02:57.8683400+08:00 /Users/simdsoft/axmolhub/projects/FlappyBird/Source/AppDelegate.cpp:33:32: error: expected unqualified-id";
        Check(HubLog.TryParseDiagnosticLocation(clangFull, out var loc)
              && loc.FilePath == "/Users/simdsoft/axmolhub/projects/FlappyBird/Source/AppDelegate.cpp"
              && loc.Line == 33 && loc.Column == 32
              && clangFull.Substring(loc.StartIndex, loc.Length) == "/Users/simdsoft/axmolhub/projects/FlappyBird/Source/AppDelegate.cpp:33:32",
            "Clang/GCC timestamped error parses file, line, column and highlight span");

        // Clang/GCC with line only, no line/col, Windows drive path, and ANSI colors.
        Check(HubLog.TryParseDiagnosticLocation("Source/AppDelegate.cpp:33: warning: unused variable", out loc)
              && loc.FilePath == "Source/AppDelegate.cpp" && loc.Line == 33 && loc.Column is null,
            "Clang/GCC warning with line only leaves column null");
        Check(HubLog.TryParseDiagnosticLocation("/Users/dev/AppDelegate.cpp: error: undeclared identifier", out loc)
              && loc.FilePath == "/Users/dev/AppDelegate.cpp" && loc.Line is null && loc.Column is null,
            "Clang/GCC error without line or column still parses file path");
        Check(HubLog.TryParseDiagnosticLocation(@"C:\proj\Source\AppDelegate.cpp:12:4: fatal error: 'missing.h' file not found", out loc)
              && loc.FilePath == @"C:\proj\Source\AppDelegate.cpp" && loc.Line == 12 && loc.Column == 4,
            "Clang/GCC Windows drive colon is preserved as part of the file path");
        Check(HubLog.TryParseDiagnosticLocation("\x1b[1mSource/Main.cpp:8:5:\x1b[0m \x1b[1;31merror:\x1b[0m expected ';'", out loc)
              && loc.FilePath == "Source/Main.cpp" && loc.Line == 8 && loc.Column == 5,
            "Clang/GCC diagnostic with ANSI SGR codes parses cleanly");

        // MSVC / MSBuild variants (line, line+col, ranges, optional line/col, node prefix, parentheses in path).
        Check(HubLog.TryParseDiagnosticLocation(@"2026-12-04T21:02:57.8683400+08:00   1>C:\Program Files (x86)\Windows Kits\10\Include\foo.h(123,4): warning C4100: unreferenced parameter [C:\proj\App.vcxproj]", out loc)
              && loc.FilePath == @"C:\Program Files (x86)\Windows Kits\10\Include\foo.h" && loc.Line == 123 && loc.Column == 4,
            "MSVC warning with timestamp, MSBuild node prefix and parentheses in path parses file, line and column");
        Check(HubLog.TryParseDiagnosticLocation(@"C:\dir1\strings.resx(2) : error BC30188: Declaration expected.", out loc)
              && loc.FilePath == @"C:\dir1\strings.resx" && loc.Line == 2 && loc.Column is null,
            "MSVC/MSBuild error with line only parses line and leaves column null");
        Check(HubLog.TryParseDiagnosticLocation(@"C:\proj\Main.cpp(17,20-25): error C2065: undeclared identifier", out loc)
              && loc.FilePath == @"C:\proj\Main.cpp" && loc.Line == 17 && loc.Column == 20,
            "MSVC column range parses starting line and column");
        Check(HubLog.TryParseDiagnosticLocation(@"C:\proj\Main.cpp(17,20,18,5): warning C4244: conversion", out loc)
              && loc.FilePath == @"C:\proj\Main.cpp" && loc.Line == 17 && loc.Column == 20,
            "MSVC 4-part span parses starting line and column");
        Check(HubLog.TryParseDiagnosticLocation(@"C:\proj\Main.cpp(17-20): error C2065: undeclared identifier", out loc)
              && loc.FilePath == @"C:\proj\Main.cpp" && loc.Line == 17 && loc.Column is null,
            "MSVC line range parses starting line and leaves column null");
        Check(HubLog.TryParseDiagnosticLocation(@"C:\proj\AppDelegate.cpp : fatal error C1083: Cannot open include file", out loc)
              && loc.FilePath == @"C:\proj\AppDelegate.cpp" && loc.Line is null && loc.Column is null,
            "MSVC fatal error without line or column still parses file path");

        // CMake, include-chain, and general file path lines without error/warning keywords.
        Check(HubLog.TryParseDiagnosticLocation("2026-12-04T21:37:22.9205850+08:00 CMake Warning at /Users/simdsoft/oss/axmol/1k/platforms.cmake:123 (message):", out loc)
              && loc.FilePath == "/Users/simdsoft/oss/axmol/1k/platforms.cmake" && loc.Line == 123 && loc.Column is null,
            "CMake Warning with embedded path and line parses cleanly");
        Check(HubLog.TryParseDiagnosticLocation("2026-12-04T22:11:04.1273380+08:00 CMake Warning (author) at /Users/simdsoft/oss/axmol/axmol/CMakeLists.txt:558 (message):", out loc)
              && loc.FilePath == "/Users/simdsoft/oss/axmol/axmol/CMakeLists.txt" && loc.Line == 558 && loc.Column is null,
            "CMake Warning (author) with embedded path and line parses cleanly");
        Check(HubLog.TryParseDiagnosticLocation("CMake Error at CMakeLists.txt:45 (add_executable):", out loc)
              && loc.FilePath == "CMakeLists.txt" && loc.Line == 45 && loc.Column is null,
            "CMake Error with bare filename and line parses cleanly");
        Check(HubLog.TryParseDiagnosticLocation("2026-12-04T21:32:44.5795860+08:00 In file included from /Users/simdsoft/oss/axmol/extensions/sceneio/src/sceneio/WidgetReader/ButtonReader/ButtonReader.cpp:9:", out loc)
              && loc.FilePath == "/Users/simdsoft/oss/axmol/extensions/sceneio/src/sceneio/WidgetReader/ButtonReader/ButtonReader.cpp" && loc.Line == 9 && loc.Column is null,
            "Clang/GCC include-chain line parses embedded path and line");
        Check(HubLog.TryParseDiagnosticLocation("  cmake/Modules/AxmolConfig.cmake:88 (include)", out loc)
              && loc.FilePath == "cmake/Modules/AxmolConfig.cmake" && loc.Line == 88 && loc.Column is null,
            "CMake call-stack relative path with line parses cleanly");
        Check(HubLog.TryParseDiagnosticLocation("Generated /Users/simdsoft/oss/axmol/CMakeLists.txt successfully", out loc)
              && loc.FilePath == "/Users/simdsoft/oss/axmol/CMakeLists.txt" && loc.Line is null && loc.Column is null,
            "General log line with bare file path parses without error/warning keywords");
        Check(!HubLog.TryParseDiagnosticLocation("2026-12-04T21:37:22.9205100+08:00 -- AX_WASM_THREADS=4", out _),
            "CMake variable status line without a file path is rejected");

        // Negative cases: non-file tool names and URLs must not match.
        Check(!HubLog.TryParseDiagnosticLocation("cl : Command line warning D4024 : unrecognized source file type", out _),
            "MSVC bare tool name origin is rejected");
        Check(!HubLog.TryParseDiagnosticLocation("error CS0006: Metadata file could not be found.", out _),
            "Origin-less MSBuild error is rejected");
        Check(!HubLog.TryParseDiagnosticLocation("https://example.com: error: not a local path", out _),
            "URL origin is rejected");

        // External editor file-launch plans with optional line and column.
        var vscodeMac = new EditorBinding(new("vscode", "VS Code"), "/Applications/Visual Studio Code.app");
        var (fn1, args1) = CodeEditors.LaunchFilePlan(vscodeMac, "/tmp/a.cpp", 33, 32);
        Check(fn1 == "/usr/bin/open" && args1.SequenceEqual(["-a", "/Applications/Visual Studio Code.app", "--args", "--goto", "/tmp/a.cpp:33:32"]),
            "macOS VS Code bundle launches with --args --goto file:line:col");
        var (fn2, args2) = CodeEditors.LaunchFilePlan(vscodeMac, "/tmp/a.cpp", null, null);
        Check(fn2 == "/usr/bin/open" && args2.SequenceEqual(["-a", "/Applications/Visual Studio Code.app", "/tmp/a.cpp"]),
            "macOS VS Code bundle without line opens file directly");
        var vsWin = new EditorBinding(new("visualstudio", "Visual Studio"), @"C:\VS\devenv.exe");
        var (fn3, args3) = CodeEditors.LaunchFilePlan(vsWin, @"C:\proj\a.cpp", 42, 8);
        Check(fn3 == @"C:\VS\devenv.exe" && args3.SequenceEqual(["/Edit", @"C:\proj\a.cpp", "/Command", "Edit.GoTo 42"]),
            "Visual Studio launches with /Edit and Edit.GoTo line");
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
