using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using System.Threading.Channels;

using Microsoft.Extensions.Logging;

namespace apps.Components.ClaudeCode;

/// <summary>
/// Discovers installed Claude Code plugins and checks each one against its marketplace on GitHub.
/// </summary>
/// <remarks>
/// The local copy of a marketplace is refreshed only now and then, so the marketplace is read from GitHub.
/// It can pin a plugin to a commit. That commit is what an update installs, so its version is the latest one.
/// </remarks>
public sealed partial class ClaudeCodePluginScanner(IHttpClientFactory httpClientFactory, ILogger<ClaudeCodePluginScanner> logger) : IScanner
{
    private const string LocalMarketplace = "directory";

    public string Name => "ClaudeCode";

    /// <inheritdoc/>
    public string DisplayName => "Claude Code";

    /// <inheritdoc/>
    public string ProgressLabel => "Claude Code Plugins";

    /// <inheritdoc/>
    public string ProgressItemNoun => "plugin";

    public OS SupportedOS => OS.MacOS;

    public AppKind Kind => AppKind.Extension;

    /// <summary>The folder that holds Claude Code's plugin lists. Settable in tests.</summary>
    internal string PluginsPath { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "plugins");

    public bool IsAvailable() => File.Exists(Path.Combine(PluginsPath, "installed_plugins.json"));

    /// <inheritdoc/>
    public async IAsyncEnumerable<DiscoveredApp> ScanAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var installed = await ReadFileAsync("installed_plugins.json", ClaudeCodeJsonContext.Default.InstalledPlugins, cancellationToken).ConfigureAwait(false);
        var marketplaces = await ReadFileAsync("known_marketplaces.json", ClaudeCodeJsonContext.Default.DictionaryStringKnownMarketplace, cancellationToken).ConfigureAwait(false);

        foreach (var (id, installs) in installed?.Plugins ?? [])
        {
            // Projects can hold different versions of a plugin. The oldest one is the one that needs an update.
            var version = installs.Select(i => i.Version).OfType<string>().Order(VersionComparer.Instance).FirstOrDefault();
            var source = marketplaces?.GetValueOrDefault(id[(id.LastIndexOf('@') + 1)..])?.Source;
            yield return new DiscoveredApp(this, id, new AppIdentifier(Name, DisplayName, "Plugin"), AppKind.Extension)
            {
                InstalledVersion = version,
                Attribute = AppAttribute.DevTool,
                UpdateInfo = source is { Kind: "github", Repo: { } repo } ? repo : null,
                OwnerId = source?.Kind,
            };
        }
    }

    /// <inheritdoc/>
    public string? GetCacheKey(AppRecord record) => record.App.UpdateInfo is { } repo ? $"{repo}|{record.App.Name}" : null;

    /// <inheritdoc/>
    /// <remarks>A plugin without a version is recorded with a commit hash, which cannot be compared.</remarks>
    public void ClassifyResult(AppRecord record, bool error)
    {
        if (error)
        {
            return;
        }

        if (record.App.OwnerId == LocalMarketplace)
        {
            record.NoSourceReason = "local marketplace";
            return;
        }

        if (!VersionNumber().IsMatch(record.App.InstalledVersion ?? string.Empty))
        {
            record.App.LatestVersion = null;
        }

        record.CheckFailed = record.App.LatestVersion is null;
    }

    /// <inheritdoc/>
    public IAsyncEnumerable<(AppRecord App, bool Error)> CheckAsync(AppRecord[] apps, CancellationToken cancellationToken = default) =>
        apps.GroupBy(record => record.App.UpdateInfo)
            .WhenAll<IGrouping<string?, AppRecord>, (AppRecord App, bool Error)>(CheckMarketplaceAsync, cancellationToken);

    /// <summary>Reads a marketplace once, then checks every plugin that was installed from it.</summary>
    private async Task CheckMarketplaceAsync(
        IGrouping<string?, AppRecord> group,
        ChannelWriter<(AppRecord App, bool Error)> writer,
        CancellationToken cancellationToken)
    {
        Marketplace? marketplace = null;
        var error = false;
        if (group.Key is { } repo)
        {
            try
            {
                marketplace = await FetchAsync($"/{repo}/HEAD/.claude-plugin/marketplace.json", ClaudeCodeJsonContext.Default.Marketplace, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Cannot read the Claude Code marketplace {Repository}", repo);
                error = true;
            }
        }

        await Task.WhenAll(group.Select(async record =>
        {
            var pluginError = error || !await TryCheckPluginAsync(record, marketplace, cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync((record, pluginError), cancellationToken).ConfigureAwait(false);
        })).ConfigureAwait(false);
    }

    /// <summary>Sets the latest version when it is known. Returns <see langword="false"/> when the check itself failed.</summary>
    private async Task<bool> TryCheckPluginAsync(AppRecord record, Marketplace? marketplace, CancellationToken cancellationToken)
    {
        var name = record.App.Name[..record.App.Name.LastIndexOf('@')];
        if (marketplace?.Plugins.FirstOrDefault(p => p.Name == name) is not { } plugin)
        {
            return true;
        }

        try
        {
            // The plugin's own manifest wins over the version in the marketplace, as in Claude Code.
            var path = FindManifestPath(plugin.Source, record.App.UpdateInfo!);
            var manifest = path is null
                ? null
                : await FetchAsync(path, ClaudeCodeJsonContext.Default.PluginManifest, cancellationToken).ConfigureAwait(false);
            record.App.LatestVersion = manifest?.Version ?? plugin.Version;
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Update check failed for the Claude Code plugin {Plugin}", record.App.Name);
            return false;
        }
    }

    private async Task<T?> FetchAsync<T>(string path, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
        where T : class
    {
        using var client = httpClientFactory.CreateClient("github-raw");
        using var response = await client.GetAsync(path, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync(typeInfo, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T?> ReadFileAsync<T>(string fileName, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
        where T : class
    {
        var path = Path.Combine(PluginsPath, fileName);
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync(stream, typeInfo, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Cannot read the Claude Code plugin list at {Path}", path);
            return null;
        }
    }

    /// <summary>
    /// Returns the path of the plugin's manifest on <c>raw.githubusercontent.com</c>, or
    /// <see langword="null"/> when the plugin is not stored on GitHub.
    /// </summary>
    private static string? FindManifestPath(JsonElement source, string marketplaceRepo)
    {
        if (source.ValueKind == JsonValueKind.String)
        {
            return ManifestPath(marketplaceRepo, "HEAD", source.GetString());
        }

        if (source.ValueKind != JsonValueKind.Object || source.Deserialize(ClaudeCodeJsonContext.Default.PluginSource) is not { } remote)
        {
            return null;
        }

        var match = GitHubUrl().Match(remote.Url ?? string.Empty);
        var repo = remote.Repo ?? (match.Success ? match.Groups["repo"].Value : null);
        return repo is null ? null : ManifestPath(repo, remote.Sha ?? remote.Ref ?? "HEAD", remote.Path);
    }

    private static string ManifestPath(string repo, string revision, string? folder)
    {
        var segments = (folder ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries).Where(s => s != ".");
        return $"/{string.Join('/', [repo, revision, .. segments, ".claude-plugin", "plugin.json"])}";
    }

    [GeneratedRegex(@"^\d+(\.\d+)+", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex VersionNumber();

    [GeneratedRegex(@"^https://github\.com/(?<repo>[^/]+/[^/]+?)(\.git)?/?$", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex GitHubUrl();
}
