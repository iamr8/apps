using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

using Microsoft.Extensions.Logging;

namespace apps.Components.AgentPlugins;

/// <summary>Discovers the plugins installed in Codex.</summary>
/// <remarks>
/// Codex names its plugins and marketplaces in <c>config.toml</c> and keeps each plugin in a folder named after
/// its version. The config can hold secrets, so only the plugin and marketplace lines are read and nothing is logged.
/// </remarks>
public sealed partial class CodexPluginScanner(IHttpClientFactory httpClientFactory, ILogger<CodexPluginScanner> logger)
    : MarketplacePluginScanner(httpClientFactory, logger)
{
    // Codex keeps its own copy of this marketplace, and the config does not list it.
    private const string CuratedMarketplace = "openai-curated";

    public override string Name => "Codex";

    /// <inheritdoc/>
    public override string DisplayName => "Codex";

    /// <summary>Codex's own folder. Settable in tests.</summary>
    internal string CodexPath { get; init; } = Path.Join(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");

    protected override string[] MarketplacePaths { get; } = [".agents/plugins/marketplace.json", ".claude-plugin/marketplace.json"];

    protected override string[] ManifestPaths { get; } = [".codex-plugin/plugin.json", ".claude-plugin/plugin.json"];

    private string ConfigPath => Path.Join(CodexPath, "config.toml");

    public override bool IsAvailable() => File.Exists(ConfigPath);

    /// <inheritdoc/>
    public override async IAsyncEnumerable<DiscoveredApp> ScanAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var config = await File.ReadAllTextAsync(ConfigPath, cancellationToken).ConfigureAwait(false);
        var marketplaces = MarketplaceSection().Matches(config)
            .DistinctBy(m => m.Groups["name"].Value)
            .ToDictionary(m => m.Groups["name"].Value, m => SourceLine().Match(m.Groups["body"].Value).Groups["value"].Value);

        foreach (var plugin in PluginSection().Matches(config).DistinctBy(m => m.Groups["id"].Value))
        {
            var marketplace = plugin.Groups["marketplace"].Value;
            if (FindActiveVersion(Path.Join(CodexPath, "plugins", "cache", marketplace, plugin.Groups["name"].Value)) is not { } version)
            {
                continue;
            }

            var source = marketplaces.GetValueOrDefault(marketplace, string.Empty);
            var isFolder = Path.IsPathRooted(source);
            var repository = FindRepository(isFolder ? await ReadCloneUrlAsync(source, cancellationToken).ConfigureAwait(false) : source);
            yield return CreatePlugin(
                plugin.Groups["id"].Value,
                version,
                repository,
                isLocal: repository is null && (isFolder || marketplace == CuratedMarketplace));
        }
    }

    /// <summary>Returns the version that Codex loads: the newest folder. A <c>local</c> folder sorts above any number.</summary>
    private static string? FindActiveVersion(string pluginPath)
    {
        if (!Directory.Exists(pluginPath))
        {
            return null;
        }

        return new DirectoryInfo(pluginPath).EnumerateDirectories()
            .Where(d => d.LinkTarget is null)
            .Select(d => d.Name)
            .OrderDescending(VersionComparer.Instance)
            .FirstOrDefault();
    }

    /// <summary>Returns the address that a local marketplace was cloned from, when it is a git clone.</summary>
    private static async Task<string?> ReadCloneUrlAsync(string folder, CancellationToken cancellationToken)
    {
        var path = Path.Join(folder, ".git", "config");
        if (!File.Exists(path))
        {
            return null;
        }

        var match = OriginUrl().Match(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
        return match.Success ? match.Groups["url"].Value : null;
    }

    [GeneratedRegex(@"^\[plugins\.""(?<id>(?<name>[\w.-]+)@(?<marketplace>[\w.-]+))""[\].]", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex PluginSection();

    [GeneratedRegex(@"^\[marketplaces\.""?(?<name>[\w.-]+?)""?\][^\n]*(?<body>(\n(?!\[)[^\n]*)*)", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex MarketplaceSection();

    [GeneratedRegex(@"^source\s*=\s*""(?<value>[^""\n]*)""", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex SourceLine();

    [GeneratedRegex(@"^\[remote ""origin""\][^\[]*?^\s*url\s*=\s*(?<url>\S+)", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex OriginUrl();
}
