using System.Text.Json.Serialization;

namespace apps.Components.Dotnet;

internal sealed class DotnetReleasesIndex
{
    [JsonPropertyName("releases-index")]
    public DotnetChannelEntry[] ReleasesIndex { get; init; } = [];
}

internal sealed class DotnetChannelEntry
{
    [JsonPropertyName("channel-version")]
    public string ChannelVersion { get; init; } = null!;

    [JsonPropertyName("latest-release")]
    public string LatestRelease { get; init; } = null!;

    [JsonPropertyName("latest-sdk")]
    public string LatestSdk { get; init; } = null!;

    [JsonPropertyName("latest-runtime")]
    public string LatestRuntime { get; init; } = null!;

    [JsonPropertyName("support-phase")]
    public string SupportPhase { get; init; } = null!;

    [JsonPropertyName("releases.json")]
    public string ReleasesJsonUrl { get; init; } = null!;
}

internal sealed class NugetVersionIndex
{
    [JsonPropertyName("versions")]
    public string[]? Versions { get; init; }
}

/// <summary>The .NET template engine's list of installed template packages.</summary>
internal sealed class DotnetTemplateList
{
    [JsonPropertyName("Packages")]
    public DotnetTemplatePackage[] Packages { get; init; } = [];
}

/// <summary>One installed template package. A template installed from a folder has no package details.</summary>
internal sealed class DotnetTemplatePackage
{
    [JsonPropertyName("Details")]
    public DotnetTemplateDetails? Details { get; init; }
}

/// <summary>The NuGet package that a template was installed from.</summary>
internal sealed class DotnetTemplateDetails
{
    [JsonPropertyName("PackageId")]
    public string? PackageId { get; init; }

    [JsonPropertyName("Version")]
    public string? Version { get; init; }

    [JsonPropertyName("NuGetSource")]
    public string? NuGetSource { get; init; }
}

[JsonSerializable(typeof(DotnetReleasesIndex))]
[JsonSerializable(typeof(DotnetTemplateList))]
[JsonSerializable(typeof(NugetVersionIndex))]
internal sealed partial class DotnetJsonContext : JsonSerializerContext;

