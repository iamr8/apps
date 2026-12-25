using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Logging;

namespace apps.Components.MacOs;

/// <summary>The ids and app file names a Homebrew cask declares.</summary>
/// <param name="Ids">Bundle and service ids from the cask's <c>uninstall</c> stanza.</param>
/// <param name="AppNames">Lower-case <c>.app</c> file names from its <c>app</c> artifact and <c>uninstall delete</c> paths.</param>
public sealed record CaskIdentity(
    [property: JsonPropertyName("ids")] string[] Ids,
    [property: JsonPropertyName("apps")] string[] AppNames);

/// <summary>Finds the Homebrew cask that installs an app, by the app's bundle id.</summary>
/// <remarks>
/// Casks list the ids of the apps and services they install in their <c>uninstall</c> stanza. The index is
/// built from Homebrew's public catalog (<c>/api/cask.json</c>), kept in <c>~/.local/share/apps/cask-index.json</c>
/// and refreshed at most once a day with <c>If-None-Match</c>. It is loaded only when an app is not matched by
/// name, so most runs never read it. See <c>adr/04-generic-update-source-matching.md</c>.
/// </remarks>
public sealed class CaskBundleIndex(
    IHttpClientFactory httpClientFactory,
    string path,
    TimeProvider timeProvider,
    ILogger logger)
{
    internal static readonly TimeSpan MaxAge = TimeSpan.FromDays(1);

    internal static readonly string DefaultPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".local", "share", "apps", "cask-index.json");

    // zap is left out: casks also list files there that other apps own.
    private static readonly string[] UninstallIdKeys = ["quit", "launchctl", "signal", "login_item"];

    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private Dictionary<string, CaskIdentity>? _casks;

    /// <summary>
    /// Returns the token of the only cask that owns <paramref name="bundleId"/>, or <see langword="null"/> when
    /// none or several do, or when the catalog cannot be read.
    /// </summary>
    public async Task<string?> FindCaskAsync(string bundleId, string appFileName, CancellationToken cancellationToken)
    {
        var casks = await GetCasksAsync(cancellationToken).ConfigureAwait(false);
        return MatchCask(casks, bundleId, appFileName);
    }

    private async Task<Dictionary<string, CaskIdentity>> GetCasksAsync(CancellationToken cancellationToken)
    {
        if (_casks is { } loaded)
        {
            return loaded;
        }

        await _loadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _casks ??= await LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    private async Task<Dictionary<string, CaskIdentity>> LoadAsync(CancellationToken cancellationToken)
    {
        var stored = await ReadStoredAsync(cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        if (stored is not null && now - stored.FetchedAt < MaxAge)
        {
            return stored.Casks;
        }

        try
        {
            using var client = httpClientFactory.CreateClient("homebrew-api");
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/cask.json");

            // The catalog is large, and this class already keeps the ETag with the small part it needs.
            request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            if (stored?.ETag is { Length: > 0 } etag && EntityTagHeaderValue.TryParse(etag, out var tag))
            {
                request.Headers.IfNoneMatch.Add(tag);
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified && stored is not null)
            {
                await WriteStoredAsync(stored with { FetchedAt = now }, cancellationToken).ConfigureAwait(false);
                return stored.Casks;
            }

            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var casks = await ParseCatalogAsync(stream, cancellationToken).ConfigureAwait(false);
            await WriteStoredAsync(new CaskIndexFile(response.Headers.ETag?.ToString(), now, casks), cancellationToken).ConfigureAwait(false);
            logger.LogDebug("Homebrew cask catalog indexed: {Count} casks with ids", casks.Count);
            return casks;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Could not download the Homebrew cask catalog: {Message}", ex.Message);
            return stored?.Casks ?? [];
        }
    }

    private async Task<CaskIndexFile?> ReadStoredAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync(stream, CaskIndexJsonContext.Default.CaskIndexFile, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Ignoring unreadable cask index at {Path}", path);
            return null;
        }
    }

    private async Task WriteStoredAsync(CaskIndexFile file, CancellationToken cancellationToken)
    {
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, file, CaskIndexJsonContext.Default.CaskIndexFile, cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not save the cask index to {Path}", path);
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    /// <summary>
    /// Reads Homebrew's cask catalog one cask at a time and keeps, per token, the ids from its
    /// <c>uninstall</c> stanza and the <c>.app</c> file names it installs or deletes. Casks with no ids are left out.
    /// </summary>
    internal static async Task<Dictionary<string, CaskIdentity>> ParseCatalogAsync(Stream stream, CancellationToken cancellationToken)
    {
        var casks = new Dictionary<string, CaskIdentity>(StringComparer.Ordinal);
        await foreach (var entry in JsonSerializer.DeserializeAsyncEnumerable(stream, CaskIndexJsonContext.Default.CaskCatalogEntry, cancellationToken).ConfigureAwait(false))
        {
            if (entry?.Token is not { Length: > 0 } token || entry.Artifacts is null)
            {
                continue;
            }

            var ids = new List<string>();
            var appNames = new List<string>();
            foreach (var artifact in entry.Artifacts.Where(a => a.ValueKind == JsonValueKind.Object))
            {
                if (artifact.TryGetProperty("app", out var app))
                {
                    AddAppNames(app, appNames);
                }

                if (!artifact.TryGetProperty("uninstall", out var uninstall) || uninstall.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var step in uninstall.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object))
                {
                    foreach (var key in UninstallIdKeys)
                    {
                        if (step.TryGetProperty(key, out var value))
                        {
                            ids.AddRange(Strings(value).Where(s => s.Contains('.')));
                        }
                    }

                    if (step.TryGetProperty("delete", out var delete))
                    {
                        AddAppNames(delete, appNames);
                    }
                }
            }

            if (ids.Count > 0)
            {
                casks[token] = new CaskIdentity(ids.Distinct(StringComparer.Ordinal).ToArray(), appNames.Distinct(StringComparer.Ordinal).ToArray());
            }
        }

        return casks;
    }

    /// <summary>
    /// Picks the cask that owns <paramref name="bundleId"/>: casks listing the id exactly are tried first, then
    /// casks listing an id under it (<c>&lt;id&gt;.LoginHelper</c>). Only casks that own the id count, and a match
    /// needs exactly one.
    /// </summary>
    /// <remarks>
    /// A cask owns the id when it names the app's file, or when most of its ids share the id's vendor domain
    /// (<c>com.google</c>). This drops a cask that only quits another vendor's app before it installs its own.
    /// </remarks>
    internal static string? MatchCask(IReadOnlyDictionary<string, CaskIdentity> casks, string bundleId, string appFileName)
    {
        var nestedPrefix = bundleId + ".";
        var exact = casks.Where(c => c.Value.Ids.Contains(bundleId, StringComparer.OrdinalIgnoreCase)).ToArray();
        var nested = casks
            .Where(c => !c.Value.Ids.Contains(bundleId, StringComparer.OrdinalIgnoreCase)
                        && c.Value.Ids.Any(id => id.StartsWith(nestedPrefix, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        foreach (var candidates in (KeyValuePair<string, CaskIdentity>[][])[exact, nested])
        {
            var owners = candidates.Where(c => Owns(c.Value, bundleId, appFileName)).ToArray();
            if (owners.Length > 0)
            {
                return owners.Length == 1 ? owners[0].Key : null;
            }
        }

        return null;
    }

    private static bool Owns(CaskIdentity cask, string bundleId, string appFileName)
    {
        if (cask.AppNames.Contains(appFileName.ToLowerInvariant(), StringComparer.Ordinal))
        {
            return true;
        }

        var vendor = VendorOf(bundleId);
        var sameVendor = cask.Ids.Count(id => VendorOf(id).Equals(vendor, StringComparison.OrdinalIgnoreCase));
        return sameVendor * 2 > cask.Ids.Length;
    }

    /// <summary>The first two labels of a reverse-DNS id: <c>com.google</c> for <c>com.google.Chrome</c>.</summary>
    private static string VendorOf(string id)
    {
        var first = id.IndexOf('.');
        var second = first < 0 ? -1 : id.IndexOf('.', first + 1);
        return second < 0 ? id : id[..second];
    }

    private static void AddAppNames(JsonElement value, List<string> appNames)
    {
        appNames.AddRange(Strings(value)
            .Select(s => Path.GetFileName(s.TrimEnd('/')))
            .Where(name => name.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            .Select(name => name.ToLowerInvariant()));
    }

    /// <summary>Yields every string in <paramref name="value"/>, through nested arrays and objects.</summary>
    private static IEnumerable<string> Strings(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                yield return value.GetString()!;
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray().SelectMany(Strings))
                {
                    yield return item;
                }

                break;
            case JsonValueKind.Object:
                foreach (var item in value.EnumerateObject().SelectMany(p => Strings(p.Value)))
                {
                    yield return item;
                }

                break;
        }
    }
}

/// <summary>One cask in Homebrew's catalog, reduced to what the index reads.</summary>
public sealed class CaskCatalogEntry
{
    [JsonPropertyName("token")]
    public string? Token { get; init; }

    /// <summary>Artifacts vary in shape between casks, so they are read as raw JSON.</summary>
    [JsonPropertyName("artifacts")]
    public JsonElement[]? Artifacts { get; init; }
}

/// <summary>The stored cask index.</summary>
public sealed record CaskIndexFile(
    [property: JsonPropertyName("etag")] string? ETag,
    [property: JsonPropertyName("fetched_at")] DateTimeOffset FetchedAt,
    [property: JsonPropertyName("casks")] Dictionary<string, CaskIdentity> Casks);

[JsonSerializable(typeof(CaskCatalogEntry))]
[JsonSerializable(typeof(CaskIndexFile))]
internal sealed partial class CaskIndexJsonContext : JsonSerializerContext;
