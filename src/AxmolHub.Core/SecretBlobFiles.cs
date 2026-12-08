namespace AxmolHub.Core;

/// <summary>
/// Where stored secrets sit on disk, and how one gets written: <c>auth-root/ai/secrets/&lt;id&gt;.bin</c>,
/// replaced by an atomic rename.
///
/// Extracted from <c>DpapiSecretStore</c> so every file-backed tier shares one layout — the Windows DPAPI blob,
/// and the AES-GCM blob use the same directory and naming, which lets <see cref="SecretBlobFormat.Classify"/>
/// tell them apart. Writers use the platform user directory; the original data root is only a migration source.
/// Backing up Hub data alone no longer includes newly stored credentials.
/// </summary>
public sealed class SecretBlobFiles(string dataRoot)
{
    /// <summary>The directory every blob lives in.</summary>
    public string Directory { get; } = System.IO.Path.Combine(dataRoot, "ai", "secrets");

    /// <summary>
    /// The blob path for a provider id. Ids are manifest ids ("orcarouter") or <c>custom-&lt;guid&gt;</c>, but the
    /// value arrives from a file a user can edit, so it is sanitised rather than trusted: a path separator or a
    /// <c>..</c> in an id must not be able to move a write outside the secrets directory.
    /// </summary>
    public string PathFor(string providerId)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var safe = string.Concat(providerId.Select(character => Array.IndexOf(invalid, character) >= 0 ? '_' : character));
        if (safe.Length == 0 || safe.All(c => c == '.')) safe = "_" + safe;
        return System.IO.Path.Combine(Directory, safe + ".bin");
    }

    public bool Exists(string providerId) => File.Exists(PathFor(providerId));

    /// <summary>The raw blob, or <c>null</c> when nothing is stored for that id.</summary>
    public byte[]? Read(string providerId)
    {
        var path = PathFor(providerId);
        try { return File.ReadAllBytes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    /// <summary>
    /// Writes a blob so a reader never sees a half-written file: write to a unique temporary name, then rename
    /// over the target. A crash mid-write leaves the previous blob intact and an orphan <c>.tmp</c> behind, which
    /// the same rule that cleans the temporary up after a failure already handles.
    /// </summary>
    public void Write(string providerId, byte[] blob)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var path = PathFor(providerId);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, blob);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public void Delete(string providerId)
    {
        var path = PathFor(providerId);
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) { }
    }
}
