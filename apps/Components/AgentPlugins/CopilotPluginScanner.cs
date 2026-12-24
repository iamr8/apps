using System.Runtime.CompilerServices;

using Microsoft.Extensions.Logging;

namespace apps.Components.AgentPlugins;

/// <summary>Discovers the plugins installed in GitHub Copilot CLI.</summary>
/// <remarks>Each plugin is in <c>installed-plugins/marketplace/plugin</c>, and <c>settings.json</c> names the marketplaces.</remarks>
public sealed class CopilotPluginScanner(IHttpClientFactory httpClientFactory, ILogger<CopilotPluginScanner> logger)
    : MarketplacePluginScanner(httpClientFactory, logger)
{
    public override string Name => "Copilot";

    /// <inheritdoc/>
    public override string DisplayName => "Copilot CLI";

    /// <summary>Copilot CLI's own folder. Settable in tests.</summary>
    internal string CopilotPath { get; init; } = Path.Join(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot");

    protected override string[] MarketplacePaths { get; } =
        ["marketplace.json", ".plugin/marketplace.json", ".github/plugin/marketplace.json", ".claude-plugin/marketplace.json"];

    protected override string[] ManifestPaths { get; } =
        [".plugin/plugin.json", "plugin.json", ".github/plugin/plugin.json", ".claude-plugin/plugin.json"];

    private string InstalledPath => Path.Join(CopilotPath, "installed-plugins");

    public override bool IsAvailable() => Directory.Exists(InstalledPath);

    /// <inheritdoc/>
    public override async IAsyncEnumerable<DiscoveredApp> ScanAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var settings = await ReadFileAsync(Path.Join(CopilotPath, "settings.json"), AgentPluginsJsonContext.Default.CopilotSettings, cancellationToken).ConfigureAwait(false);

        foreach (var marketplace in new DirectoryInfo(InstalledPath).EnumerateDirectories())
        {
            var source = settings?.Marketplaces.GetValueOrDefault(marketplace.Name)?.Source;
            foreach (var plugin in marketplace.EnumerateDirectories())
            {
                var manifestPath = ManifestPaths.Select(p => Path.Join(plugin.FullName, p)).FirstOrDefault(File.Exists);
                var manifest = manifestPath is null
                    ? null
                    : await ReadFileAsync(manifestPath, AgentPluginsJsonContext.Default.PluginManifest, cancellationToken).ConfigureAwait(false);
                yield return CreatePlugin(
                    $"{plugin.Name}@{marketplace.Name}",
                    manifest?.Version,
                    source?.Repo ?? FindRepository(source?.Url),
                    source?.Kind == LocalMarketplace);
            }
        }
    }
}
