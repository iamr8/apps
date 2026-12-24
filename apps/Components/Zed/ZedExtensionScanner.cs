using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;

using Microsoft.Extensions.Logging;

namespace apps.Components.Zed;

/// <summary>Discovers installed Zed extensions and checks all of them with one request to Zed's registry.</summary>
public sealed class ZedExtensionScanner(IHttpClientFactory httpClientFactory, ILogger<ZedExtensionScanner> logger) : IScanner
{
    // The registry requires the range of extension formats that the editor supports. This range is wide open, so an
    // extension that needs a newer Zed is reported too.
    private const string UpdatesPath = "/extensions/updates?min_schema_version=0&max_schema_version=99&min_wasm_api_version=0.0.0&max_wasm_api_version=99.0.0&ids=";

    public string Name => "Zed";

    /// <inheritdoc/>
    public string DisplayName => "Zed";

    /// <inheritdoc/>
    public string ProgressLabel => "Zed Extensions";

    /// <inheritdoc/>
    public string ProgressItemNoun => "extension";

    public OS SupportedOS => OS.MacOS;

    public AppKind Kind => AppKind.Extension;

    /// <summary>Zed's own list of installed extensions. Settable in tests.</summary>
    internal string IndexPath { get; init; } = Path.Join(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library", "Application Support", "Zed", "extensions", "index.json");

    public bool IsAvailable() => File.Exists(IndexPath);

    /// <inheritdoc/>
    public async IAsyncEnumerable<DiscoveredApp> ScanAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var (id, entry) in (await ReadIndexAsync(cancellationToken).ConfigureAwait(false))?.Extensions ?? [])
        {
            yield return new DiscoveredApp(this, entry.Manifest?.Name ?? id, new AppIdentifier(Name, DisplayName, "Extension"), AppKind.Extension)
            {
                PackageId = entry.IsLocal ? null : id,
                InstalledVersion = entry.Manifest?.Version,
                Attribute = AppAttribute.DevTool,
            };
        }
    }

    /// <inheritdoc/>
    public string? GetCacheKey(AppRecord record) => record.App.PackageId;

    /// <inheritdoc/>
    public void ClassifyResult(AppRecord record, bool error)
    {
        if (record.App.PackageId is null)
        {
            record.NoSourceReason = "local extension";
        }
        else if (!error)
        {
            record.CheckFailed = record.App.LatestVersion is null;
        }
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<(AppRecord App, bool Error)> CheckAsync(AppRecord[] apps, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var ids = apps.Select(record => record.App.PackageId).OfType<string>().ToArray();
        var latest = ids.Length == 0 ? [] : await FetchLatestAsync(ids, cancellationToken).ConfigureAwait(false);

        foreach (var record in apps)
        {
            if (record.App.PackageId is { } id)
            {
                record.App.LatestVersion = latest?.GetValueOrDefault(id);
            }

            yield return (record, latest is null && record.App.PackageId is not null);
        }
    }

    /// <summary>Returns the newest version by extension id, or <see langword="null"/> when the registry cannot be read.</summary>
    private async Task<Dictionary<string, string?>?> FetchLatestAsync(string[] ids, CancellationToken cancellationToken)
    {
        try
        {
            using var client = httpClientFactory.CreateClient("zed");
            var response = await client.GetFromJsonAsync(
                UpdatesPath + string.Join(',', ids.Select(Uri.EscapeDataString)),
                ZedJsonContext.Default.ZedRegistryResponse,
                cancellationToken).ConfigureAwait(false);
            return response?.Extensions.Where(e => e.Id is not null).ToDictionary(e => e.Id!, e => e.Version, StringComparer.Ordinal);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Cannot check {Count} Zed extensions", ids.Length);
            return null;
        }
    }

    private async Task<ZedIndex?> ReadIndexAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = File.OpenRead(IndexPath);
            return await JsonSerializer.DeserializeAsync(stream, ZedJsonContext.Default.ZedIndex, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Cannot read the Zed extension list at {Path}", IndexPath);
            return null;
        }
    }
}
