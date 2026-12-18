using System.IO.Compression;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AxmolHub.Core;

// CMake manages the native build; Gradle only wraps the existing native libraries and the official Java
// entry point. All generated files stay in the target output directory.
// Note: **Android packaging is no longer on the product path** — the build (including Gradle packaging) is
// done by the engine's `axmol build -p android`. This class keeps two things: ① the structural validators
// (ELF ABI/16 KB alignment, APK/AAB layout, signing receipt), which are unrelated to the packager and still
// used in acceptance; ② signing/alignment checks, whose fate will be decided once Android Release signing is
// hooked up to the engine build. Therefore paths inside this class are written against the **engine tree**
// layout (tools/external/adt/sdk, jdk).
public sealed class AndroidPackageService(string toolsRoot)
{
    private string Tool(string path) => Path.GetFullPath(Path.Combine(toolsRoot, path));
    public string Java => Tool(OperatingSystem.IsWindows() ? "jdk/bin/java.exe" : "jdk/bin/java");
    public static string StageDirectory(ProjectEntry project) => Path.Combine(project.Path, ProjectService.MarkerDirectory, "android");
    public static string ApkPath(ProjectEntry project) => Path.Combine(StageDirectory(project), "app/build/outputs/apk", project.Configuration.ToLowerInvariant(), "app-" + project.Configuration.ToLowerInvariant() + ".apk");
    public static string BundlePath(ProjectEntry project) => Path.Combine(StageDirectory(project), "app/build/outputs/bundle", project.Configuration.ToLowerInvariant(), "app-" + project.Configuration.ToLowerInvariant() + ".aab");
    public static string PackageName(ProjectEntry project)
    {
        var file = Path.Combine(project.Path, ".axproj");
        var match = Regex.Match(File.ReadAllText(file), @"(?m)^package_name\s*=\s*([^\r\n]+)");
        var name = match.Groups[1].Value.Trim();
        if (!Regex.IsMatch(name, @"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+$")) throw new InvalidDataException("Invalid Android application ID in .axproj.");
        return name;
    }
    public BuildCommand GradleCommand(ProjectEntry project, IReadOnlyDictionary<string, string> environment, params string[] arguments)
        => new(Java, ["-Duser.home=" + environment["HOME"], "-Djava.io.tmpdir=" + environment["TEMP"], "-classpath", Tool("gradle/lib/gradle-gradle-cli-main-8.13.jar"), "org.gradle.launcher.GradleMain",
            "--no-daemon", "--console=plain", "--max-workers=2", "--gradle-user-home", environment["GRADLE_USER_HOME"], .. arguments], StageDirectory(project));

    public static void ValidateApk(string apk, ProjectEntry project)
        => ValidateArchive(apk, project, false);
    public static void ValidateBundle(string bundle, ProjectEntry project)
        => ValidateArchive(bundle, project, true);
    private static void ValidateArchive(string archive, ProjectEntry project, bool bundle)
    {
        using var zip = ZipFile.OpenRead(archive); var abi = BuildTargets.Get(project.Platform).Architecture;
        var prefix = bundle ? "base/" : "";
        foreach (var file in new[] { bundle ? "manifest/AndroidManifest.xml" : "AndroidManifest.xml", bundle ? "dex/classes.dex" : "classes.dex", $"lib/{abi}/lib{project.Name}.so", $"lib/{abi}/libopenal.so", $"lib/{abi}/libc++_shared.so" })
            if (zip.GetEntry(prefix + file) == null) throw new InvalidDataException("Android archive is missing " + prefix + file);
        if (bundle && (zip.GetEntry("BundleConfig.pb") == null || !zip.Entries.Any(entry => entry.FullName.StartsWith("META-INF/") && (entry.FullName.EndsWith(".RSA") || entry.FullName.EndsWith(".EC") || entry.FullName.EndsWith(".DSA")))))
            throw new InvalidDataException("Android bundle configuration or signature is missing.");
        foreach (var entry in zip.Entries.Where(entry => entry.FullName.StartsWith(prefix + "lib/") && entry.FullName.EndsWith(".so")))
        { using var native = entry.Open(); ValidateElf(native, abi); }
        if (!zip.Entries.Any(entry => entry.FullName.StartsWith(prefix + "assets/axslc/") && entry.Length > 0)) throw new InvalidDataException("Android archive has no compiled shader assets.");
        if (zip.Entries.Any(entry => entry.FullName.StartsWith(prefix + "lib/") && !entry.FullName.StartsWith($"{prefix}lib/{abi}/"))) throw new InvalidDataException("Android archive contains another target ABI.");
    }
    public static void ValidateElf(Stream stream, string abi)
    {
        var (elfClass, machine) = abi switch
        {
            "armeabi-v7a" => (1, 40),
            "arm64-v8a" => (2, 183),
            "x86_64" => (2, 62),
            _ => throw new InvalidDataException("Unsupported Android ABI.")
        };
        var is64Bit = elfClass == 2;
        var header = new byte[is64Bit ? 64 : 52];
        stream.ReadExactly(header);
        if (header[0] != 0x7f || header[1] != 'E' || header[2] != 'L' || header[3] != 'F' || header[4] != elfClass || header[5] != 1
            || BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(16)) != 3 || BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(18)) != machine)
            throw new InvalidDataException("Android native library does not match the target ELF ABI.");
        var offset = is64Bit ? BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(32)) : BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(28));
        var size = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(is64Bit ? 54 : 42));
        var count = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(is64Bit ? 56 : 44));
        var minimumProgramSize = is64Bit ? 56 : 32;
        if (offset < (ulong)header.Length || offset > 1024 * 1024 || size < minimumProgramSize || size > 1024 || count == 0 || count > 1024)
            throw new InvalidDataException("Invalid ELF program header table.");
        var skip = new byte[4096];
        for (var remaining = offset - (ulong)header.Length; remaining > 0;)
        {
            var take = (int)Math.Min((ulong)skip.Length, remaining);
            stream.ReadExactly(skip.AsSpan(0, take));
            remaining -= (uint)take;
        }
        var program = new byte[size];
        var loadSegments = 0;
        for (var index = 0; index < count; index++)
        {
            stream.ReadExactly(program);
            if (BinaryPrimitives.ReadUInt32LittleEndian(program) != 1) continue;
            loadSegments++;
            var fileOffset = is64Bit ? BinaryPrimitives.ReadUInt64LittleEndian(program.AsSpan(8)) : BinaryPrimitives.ReadUInt32LittleEndian(program.AsSpan(4));
            var virtualAddress = is64Bit ? BinaryPrimitives.ReadUInt64LittleEndian(program.AsSpan(16)) : BinaryPrimitives.ReadUInt32LittleEndian(program.AsSpan(8));
            var alignment = is64Bit ? BinaryPrimitives.ReadUInt64LittleEndian(program.AsSpan(48)) : BinaryPrimitives.ReadUInt32LittleEndian(program.AsSpan(28));
            if (alignment < 16384 || fileOffset % 16384 != virtualAddress % 16384)
                throw new InvalidDataException("Android native library is not aligned for 16 KB pages.");
        }
        if (loadSegments == 0) throw new InvalidDataException("Android native library has no loadable segment.");
    }
    public static string VerifiedApk(ProjectEntry project)
    {
        var apk = ApkPath(project); var receipt = Path.Combine(StageDirectory(project), ".hub-apk.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(receipt));
        using var stream = File.OpenRead(apk);
        var expectedApplicationId = project.Configuration == "Release" ? AndroidReleaseSettings.Require(project).ApplicationId : PackageName(project);
        if (project.Configuration == "Release" && (doc.RootElement.GetProperty("Configuration").GetString() != "Release"
            || doc.RootElement.GetProperty("ReleaseSettingsHash").GetString() != AndroidReleaseSettings.Require(project).Fingerprint()))
            throw new InvalidDataException("Release settings changed. Build again before deployment.");
        if (doc.RootElement.GetProperty("Target").GetString() != project.Platform || doc.RootElement.GetProperty("ApplicationId").GetString() != expectedApplicationId
            || !Convert.ToHexString(SHA256.HashData(stream)).Equals(doc.RootElement.GetProperty("Sha256").GetString(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("APK changed after its verified build. Build this target again.");
        return apk;
    }
    public static string LaunchComponent(ProjectEntry project)
    {
        var manifest = XDocument.Load(Path.Combine(project.Path, "proj.android/app/AndroidManifest.xml"));
        XNamespace android = "http://schemas.android.com/apk/res/android";
        var activity = manifest.Root?.Element("application")?.Elements("activity").FirstOrDefault(item => item.Elements("intent-filter").Any(filter =>
            filter.Elements("action").Any(action => (string?)action.Attribute(android + "name") == "android.intent.action.MAIN") &&
            filter.Elements("category").Any(category => (string?)category.Attribute(android + "name") == "android.intent.category.LAUNCHER")));
        var name = (string?)activity?.Attribute(android + "name") ?? throw new InvalidDataException("Android launcher activity is missing.");
        var package = PackageName(project);
        name = name.StartsWith('.') ? package + name : !name.Contains('.') ? package + "." + name : name;
        if (!Regex.IsMatch(name, @"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+$")) throw new InvalidDataException("Invalid Android launcher activity.");
        return (project.Configuration == "Release" ? AndroidReleaseSettings.Require(project).ApplicationId : package) + "/" + name;
    }
}
