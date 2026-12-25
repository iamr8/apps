using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace apps;

/// <summary>Freshness of a cached update check.</summary>
public enum CacheState
{
    /// <summary>No usable entry: none stored, older than the hard TTL, or dated in the future.</summary>
    Missing,

    /// <summary>Younger than <see cref="CheckCache.FreshFor"/>. Use it without a network check.</summary>
    Fresh,

    /// <summary>Between the two limits. Check again, and use it when the check fails or takes too long.</summary>
    Aging,

    /// <summary>Older than <see cref="CheckCache.WaitAfter"/>. Check again and wait, and use it only when the check fails.</summary>
    Stale
}

/// <summary>
/// The remote result of one update check. <see cref="Latest"/> is <see langword="null"/> when the
/// source had no information for the app ("not found").
/// </summary>
public sealed record CachedCheck(
    [property: JsonPropertyName("latest")] string? Latest,
    [property: JsonPropertyName("latest_build")] string? LatestBuild,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("checked_at")] DateTimeOffset CheckedAt);

/// <summary>
/// Stores the latest remote version per update source between runs, in
/// <c>~/.local/share/apps/cache.json</c>. Only remote facts are stored; the outdated verdict is
/// always computed from the freshly scanned installed version.
/// </summary>
/// <remarks>
/// The file is read once before the check stage and written once after it, so nothing touches the
/// disk while checks run. Lookups and records can come from concurrent check groups.
/// See <c>adr/01-caching-design.md</c> for the age limits.
/// </remarks>
public sealed class CheckCache
{
    internal static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan WaitAfter = TimeSpan.FromHours(6);
    internal static readonly TimeSpan HardTtl = TimeSpan.FromDays(7);

    private const int Schema = 1;

    private static readonly string DefaultCacheFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".local", "share", "apps", "cache.json");

    private readonly string _path;
    private readonly string _appVersion;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();

    private Dictionary<string, CachedCheck> _entries = new(StringComparer.Ordinal);

    /// <summary>Creates a cache backed by the default user cache file.</summary>
    public CheckCache(TimeProvider timeProvider, ILogger<CheckCache> logger)
        : this(DefaultCacheFilePath, Program.Version, timeProvider, logger)
    {
    }

    /// <summary>Creates a cache backed by a specific file. Used by tests to isolate state.</summary>
    internal CheckCache(
        string path,
        string appVersion,
        TimeProvider timeProvider,
        ILogger? logger = null)
    {
        _path = path;
        _appVersion = appVersion;
        _timeProvider = timeProvider;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>Loads the cache file. Any unreadable or outdated file gives an empty cache.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        var entries = new Dictionary<string, CachedCheck>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(_path))
            {
                await using var stream = File.OpenRead(_path);
                var file = await JsonSerializer.DeserializeAsync(stream, CheckCacheJsonContext.Default.CheckCacheFile, cancellationToken).ConfigureAwait(false);

                // Another apps version may parse or compare versions differently, so its results are not reused.
                if (file is { Schema: Schema, Entries: not null } && file.AppsVersion == _appVersion)
                {
                    entries = new Dictionary<string, CachedCheck>(file.Entries, StringComparer.Ordinal);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Ignoring unreadable update-check cache at {Path}", _path);
        }

        lock (_lock)
        {
            _entries = entries;
        }
    }

    /// <summary>Returns the freshness of the entry for <paramref name="key"/> and the entry itself.</summary>
    public (CacheState State, CachedCheck? Entry) Lookup(string key)
    {
        CachedCheck? entry;
        lock (_lock)
        {
            _entries.TryGetValue(key, out entry);
        }

        if (entry is null)
        {
            return (CacheState.Missing, null);
        }

        var age = _timeProvider.GetUtcNow() - entry.CheckedAt;
        if (age < TimeSpan.Zero || age >= HardTtl)
        {
            return (CacheState.Missing, null);
        }

        var state = age < FreshFor
            ? CacheState.Fresh
            : age < WaitAfter
                ? CacheState.Aging
                : CacheState.Stale;
        return (state, entry);
    }

    /// <summary>Stores a successful check result, dated now.</summary>
    public void Record(string key, string? latest, string? latestBuild, string? description)
    {
        var entry = new CachedCheck(latest, latestBuild, description, _timeProvider.GetUtcNow());
        lock (_lock)
        {
            _entries[key] = entry;
        }
    }

    /// <summary>
    /// Writes the cache file without entries older than the hard TTL. The file is written to a temp
    /// file and renamed over the old one, so a crash or a parallel run never leaves a half-written file.
    /// </summary>
    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        Dictionary<string, CachedCheck> kept;
        lock (_lock)
        {
            kept = _entries
                .Where(e => now - e.Value.CheckedAt < HardTtl)
                .ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
        }

        var file = new CheckCacheFile { Schema = Schema, AppsVersion = _appVersion, Entries = kept };
        var tempPath = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, file, CheckCacheJsonContext.Default.CheckCacheFile, cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not save the update-check cache to {Path}", _path);
        }
        finally
        {
            File.Delete(tempPath);
        }
    }
}

/// <summary>Root object of the cache file.</summary>
public sealed class CheckCacheFile
{
    /// <summary>File format version. A different value makes the file unusable.</summary>
    [JsonPropertyName("schema")]
    public int Schema { get; init; }

    /// <summary>The <c>apps</c> version that wrote the file.</summary>
    [JsonPropertyName("apps_version")]
    public string? AppsVersion { get; init; }

    /// <summary>Cached checks by cache key.</summary>
    [JsonPropertyName("entries")]
    public Dictionary<string, CachedCheck>? Entries { get; init; }
}

[JsonSerializable(typeof(CheckCacheFile))]
internal sealed partial class CheckCacheJsonContext : JsonSerializerContext;
