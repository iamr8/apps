using System.Runtime.CompilerServices;

using Microsoft.Extensions.Logging;

namespace apps.Components.AgentPlugins;

/// <summary>Discovers the plugins installed in Claude Code.</summary>
public sealed class ClaudeCodePluginScanner(IHttpClientFactory httpClientFactory, ILogger<ClaudeCodePluginScanner> logger)
    : MarketplacePluginScanner(httpClientFactory, logger)
{
    public override string Name => "ClaudeCode";

    /// <inheritdoc/>
    public override string DisplayName => "Claude Code";

    /// <summary>The folder that holds Claude Code's plugin lists. Settable in tests.</summary>
    internal string PluginsPath { get; init; } = Path.Join(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "plugins");

    protected override string[] MarketplacePaths { get; } = [".claude-plugin/marketplace.json"];

    protected override string[] ManifestPaths { get; } = [".claude-plugin/plugin.json"];

    public override bool IsAvailable() => File.Exists(Path.Join(PluginsPath, "installed_plugins.json"));

    /// <inheritdoc/>
    public override async IAsyncEnumerable<DiscoveredApp> ScanAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var installed = await ReadFileAsync(Path.Join(PluginsPath, "installed_plugins.json"), AgentPluginsJsonContext.Default.InstalledPlugins, cancellationToken).ConfigureAwait(false);
        var marketplaces = await ReadFileAsync(Path.Join(PluginsPath, "known_marketplaces.json"), AgentPluginsJsonContext.Default.DictionaryStringKnownMarketplace, cancellationToken).ConfigureAwait(false);

        foreach (var (id, installs) in installed?.Plugins ?? [])
        {
            // Projects can hold different versions of a plugin. The oldest one is the one that needs an update.
            var version = installs.Select(i => i.Version).OfType<string>().Order(VersionComparer.Instance).FirstOrDefault();
            var source = marketplaces?.GetValueOrDefault(id[(id.LastIndexOf('@') + 1)..])?.Source;
            yield return CreatePlugin(id, version, source?.Repo ?? FindRepository(source?.Url), source?.Kind == LocalMarketplace);
        }
    }
}
