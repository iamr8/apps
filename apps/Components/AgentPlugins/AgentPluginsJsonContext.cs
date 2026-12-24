using System.Text.Json;
using System.Text.Json.Serialization;

namespace apps.Components.AgentPlugins;

/// <summary>Claude Code's list of installed plugins, keyed by <c>plugin@marketplace</c>.</summary>
internal sealed class InstalledPlugins
{
    [JsonPropertyName("plugins")]
    public Dictionary<string, PluginInstall[]> Plugins { get; init; } = [];
}

/// <summary>One installed copy of a plugin. Each project can have its own copy.</summary>
internal sealed class PluginInstall
{
    [JsonPropertyName("version")]
    public string? Version { get; init; }
}

/// <summary>A marketplace that the user added.</summary>
internal sealed class KnownMarketplace
{
    [JsonPropertyName("source")]
    public PluginSource? Source { get; init; }
}

/// <summary>The part of Copilot CLI's settings that names the marketplaces.</summary>
internal sealed class CopilotSettings
{
    [JsonPropertyName("extraKnownMarketplaces")]
    public Dictionary<string, KnownMarketplace> Marketplaces { get; init; } = [];
}

/// <summary>A marketplace's list of plugins.</summary>
internal sealed class Marketplace
{
    [JsonPropertyName("plugins")]
    public MarketplacePlugin[] Plugins { get; init; } = [];
}

/// <summary>One plugin that a marketplace offers.</summary>
internal sealed class MarketplacePlugin
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("version")]
    public string? Version { get; init; }

    /// <summary>A folder in the marketplace's own repository, or a <see cref="PluginSource"/> object.</summary>
    [JsonPropertyName("source")]
    public JsonElement Source { get; init; }
}

/// <summary>Where a plugin or a marketplace is stored.</summary>
internal sealed class PluginSource
{
    [JsonPropertyName("source")]
    public string? Kind { get; init; }

    [JsonPropertyName("repo")]
    public string? Repo { get; init; }

    [JsonPropertyName("url")]
    public string? Url { get; init; }

    [JsonPropertyName("path")]
    public string? Path { get; init; }

    [JsonPropertyName("ref")]
    public string? Ref { get; init; }

    [JsonPropertyName("sha")]
    public string? Sha { get; init; }
}

/// <summary>A plugin's own manifest.</summary>
internal sealed class PluginManifest
{
    [JsonPropertyName("version")]
    public string? Version { get; init; }
}

[JsonSerializable(typeof(InstalledPlugins))]
[JsonSerializable(typeof(Dictionary<string, KnownMarketplace>))]
[JsonSerializable(typeof(CopilotSettings))]
[JsonSerializable(typeof(Marketplace))]
[JsonSerializable(typeof(PluginManifest))]
internal sealed partial class AgentPluginsJsonContext : JsonSerializerContext;
