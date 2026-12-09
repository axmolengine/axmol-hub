using System.Text.Json;

namespace AxmolHub.Core;

/// <summary>Loads the public defaults on demand without passing along any provider credentials.</summary>
internal sealed class CustomModelDefaultsStore(string profileRoot)
{
    private const string OfficialUrl = "https://axmol.dev/hub/manifests/" + CustomModelDefaults.FileName;
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);
    private readonly string _cachePath = Path.Combine(profileRoot, "ai", CustomModelDefaults.FileName);
    private readonly SemaphoreSlim _gate = new(1);
    private DateTime _nextDownload;
    private CustomModelDefaults? _unsaved;

    internal async Task<CustomModelDefaults?> LoadAsync(HttpClient? http, CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var cached = CustomModelDefaults.TryRead(_cachePath);
            var now = DateTime.UtcNow;
            if (http is not null && now >= _nextDownload && (cached is null || _unsaved is not null || !CacheIsFresh(now)))
            {
                var fresh = await FetchAsync(http, token).ConfigureAwait(false);
                _nextDownload = DateTime.UtcNow + (fresh is null ? RetryDelay : MaxAge);
                if (fresh is not null)
                {
                    _unsaved = fresh;
                    try
                    {
                        fresh.Save(_cachePath);
                        _unsaved = null;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    return fresh;
                }
            }
            return _unsaved ?? cached ?? CustomModelDefaults.TryRead(CustomModelDefaults.BundledPath);
        }
        finally { _gate.Release(); }
    }

    private bool CacheIsFresh(DateTime now)
    {
        try
        {
            var age = now - File.GetLastWriteTimeUtc(_cachePath);
            return age >= TimeSpan.Zero && age < MaxAge;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static async Task<CustomModelDefaults?> FetchAsync(HttpClient http, CancellationToken token)
    {
        var (bytes, _) = await BoundedHttpsDownload.FetchAsync(http, OfficialUrl, CustomModelDefaults.MaxBytes,
            FetchTimeout, token).ConfigureAwait(false);
        if (bytes is null) return null;

        try { return CustomModelDefaults.Parse(bytes); }
        catch (JsonException) { return null; }
    }
}
