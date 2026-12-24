using System.Text.Json.Serialization;

namespace apps.Components.Python;

/// <summary>The part of PyPI's <c>/pypi/{name}/json</c> response that is needed to pick a release.</summary>
internal sealed class PypiProject
{
    [JsonPropertyName("releases")]
    public Dictionary<string, PypiFile[]> Releases { get; init; } = [];
}

/// <summary>One downloadable file of a PyPI release.</summary>
internal sealed class PypiFile
{
    [JsonPropertyName("requires_python")]
    public string? RequiresPython { get; init; }

    [JsonPropertyName("yanked")]
    public bool Yanked { get; init; }
}

/// <summary>One downloadable file listed by python.org.</summary>
internal sealed class PythonOrgFile
{
    [JsonPropertyName("url")]
    public string? Url { get; init; }
}

/// <summary>The endoflife.date response for Python.</summary>
internal sealed class EndOfLifeResponse
{
    [JsonPropertyName("result")]
    public EndOfLifeProduct? Result { get; init; }
}

/// <summary>The release lines of a product on endoflife.date.</summary>
internal sealed class EndOfLifeProduct
{
    [JsonPropertyName("releases")]
    public EndOfLifeRelease[] Releases { get; init; } = [];
}

/// <summary>One release line, such as Python 3.13.</summary>
internal sealed class EndOfLifeRelease
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("latest")]
    public EndOfLifeVersion? Latest { get; init; }
}

/// <summary>The newest version of a release line.</summary>
internal sealed class EndOfLifeVersion
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }
}

[JsonSerializable(typeof(PypiProject))]
[JsonSerializable(typeof(PythonOrgFile[]))]
[JsonSerializable(typeof(EndOfLifeResponse))]
internal sealed partial class PythonJsonContext : JsonSerializerContext;
