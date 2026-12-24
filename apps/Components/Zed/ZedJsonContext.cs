using System.Text.Json.Serialization;

namespace apps.Components.Zed;

/// <summary>Zed's own list of installed extensions, keyed by extension id.</summary>
internal sealed class ZedIndex
{
    [JsonPropertyName("extensions")]
    public Dictionary<string, ZedIndexEntry> Extensions { get; init; } = [];
}

/// <summary>One installed extension.</summary>
internal sealed class ZedIndexEntry
{
    [JsonPropertyName("manifest")]
    public ZedManifest? Manifest { get; init; }

    /// <summary>Whether the extension was installed from a folder on this machine.</summary>
    [JsonPropertyName("dev")]
    public bool IsLocal { get; init; }
}

/// <summary>The name and version of an extension.</summary>
internal sealed class ZedManifest
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("version")]
    public string? Version { get; init; }
}

/// <summary>The registry's answer: the newest version of each requested extension.</summary>
internal sealed class ZedRegistryResponse
{
    [JsonPropertyName("data")]
    public ZedManifest[] Extensions { get; init; } = [];
}

[JsonSerializable(typeof(ZedIndex))]
[JsonSerializable(typeof(ZedRegistryResponse))]
internal sealed partial class ZedJsonContext : JsonSerializerContext;
