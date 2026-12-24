using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using System.Threading.Channels;

using Microsoft.Extensions.Logging;

namespace apps.Components.AgentPlugins;

/// <summary>
/// Checks the plugins of a coding agent against the marketplaces on GitHub that they were installed from.
/// </summary>
/// <remarks>
/// The local copy of a marketplace is refreshed only now and then, so the marketplace is read from GitHub.
/// It can pin a plugin to a commit. That commit is what an update installs, so its version is the latest one.
/// One repository can hold a manifest for each agent, with different versions, so each agent names its own paths.
/// </remarks>
public abstract partial class MarketplacePluginScanner(IHttpClientFactory httpClientFactory, ILogger logger) : IScanner
{
    /// <summary>The marketplace kind of a folder on this Mac. Its plugins have no version to look up.</summary>
    protected const string LocalMarketplace = "directory";

    /// <inheritdoc/>
    public abstract string Name { get; }

    /// <inheritdoc/>
    public abstract string DisplayName { get; }

    /// <inheritdoc/>
    public string ProgressLabel => $"{DisplayName} Plugins";

    /// <inheritdoc/>
    public string ProgressItemNoun => "plugin";

    public OS SupportedOS => OS.MacOS;

    public AppKind Kind => AppKind.Extension;

    /// <summary>Where the agent looks for a marketplace's list in its repository, in order.</summary>
    protected abstract string[] MarketplacePaths { get; }

    /// <summary>Where the agent looks for a plugin's manifest in its folder, in order.</summary>
    protected abstract string[] ManifestPaths { get; }

    public abstract bool IsAvailable();

    /// <inheritdoc/>
    public abstract IAsyncEnumerable<DiscoveredApp> ScanAsync(CancellationToken cancellationToken = default);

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

    /// <summary>Reads one of the agent's own files, or returns <see langword="null"/> when it cannot be read.</summary>
    protected async Task<T?> ReadFileAsync<T>(string path, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync(stream, typeInfo, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Cannot read the {Agent} plugin list at {Path}", DisplayName, path);
            return null;
        }
    }

    /// <summary>Creates the row of an installed plugin.</summary>
    /// <param name="id">The plugin and its marketplace, as <c>plugin@marketplace</c>.</param>
    /// <param name="version">The installed version.</param>
    /// <param name="repository">The marketplace's <c>owner/repo</c>, or <see langword="null"/> when it is not on GitHub.</param>
    /// <param name="isLocal">Whether the marketplace is a folder on this Mac.</param>
    protected DiscoveredApp CreatePlugin(
        string id,
        string? version,
        string? repository,
        bool isLocal) =>
        new(this, id, new AppIdentifier(Name, DisplayName, "Plugin"), AppKind.Extension)
        {
            InstalledVersion = version,
            Attribute = AppAttribute.DevTool,
            UpdateInfo = repository,
            OwnerId = isLocal ? LocalMarketplace : null,
        };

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
                marketplace = await FetchFirstAsync($"/{repo}/HEAD", MarketplacePaths, AgentPluginsJsonContext.Default.Marketplace, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Cannot read the {Agent} marketplace {Repository}", DisplayName, repo);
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
            // The plugin's own manifest wins over the version in the marketplace, as in the agents themselves.
            var folder = FindPluginFolder(plugin.Source, record.App.UpdateInfo!);
            var manifest = folder is null
                ? null
                : await FetchFirstAsync(folder, ManifestPaths, AgentPluginsJsonContext.Default.PluginManifest, cancellationToken).ConfigureAwait(false);
            record.App.LatestVersion = manifest?.Version ?? plugin.Version;
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Update check failed for the {Agent} plugin {Plugin}", DisplayName, record.App.Name);
            return false;
        }
    }

    /// <summary>Returns the first of <paramref name="paths"/> that exists, or <see langword="null"/> when none does.</summary>
    private async Task<T?> FetchFirstAsync<T>(
        string folder,
        string[] paths,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
        where T : class
    {
        foreach (var path in paths)
        {
            if (await FetchAsync($"{folder}/{path}", typeInfo, cancellationToken).ConfigureAwait(false) is { } found)
            {
                return found;
            }
        }

        return null;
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

    /// <summary>Returns the <c>owner/repo</c> of a GitHub address, or <see langword="null"/> for any other address.</summary>
    protected static string? FindRepository(string? url) =>
        GitHubUrl().Match(url ?? string.Empty) is { Success: true } match ? match.Groups["repo"].Value : null;

    /// <summary>
    /// Returns the plugin's folder on <c>raw.githubusercontent.com</c>, or <see langword="null"/> when the
    /// plugin is not stored on GitHub.
    /// </summary>
    private static string? FindPluginFolder(JsonElement source, string marketplaceRepo)
    {
        if (source.ValueKind == JsonValueKind.String)
        {
            return FolderPath(marketplaceRepo, "HEAD", source.GetString());
        }

        if (source.ValueKind != JsonValueKind.Object || source.Deserialize(AgentPluginsJsonContext.Default.PluginSource) is not { } remote)
        {
            return null;
        }

        // Codex can write a folder of the marketplace itself as an object too.
        var repo = remote.Kind == "local" ? marketplaceRepo : remote.Repo ?? FindRepository(remote.Url);
        return repo is null ? null : FolderPath(repo, remote.Sha ?? remote.Ref ?? "HEAD", remote.Path);
    }

    private static string FolderPath(string repo, string revision, string? folder)
    {
        var segments = (folder ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries).Where(s => s != ".");
        return $"/{string.Join('/', [repo, revision, .. segments])}";
    }

    [GeneratedRegex(@"^\d+(\.\d+)+", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex VersionNumber();

    [GeneratedRegex(@"^https://github\.com/(?<repo>[^/]+/[^/]+?)(\.git)?/?$", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex GitHubUrl();
}
