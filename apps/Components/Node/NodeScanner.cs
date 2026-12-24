using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

using Microsoft.Extensions.Logging;

namespace apps.Components.Node;

/// <summary>
/// Discovers installed Node.js versions and globally installed npm packages.
/// Node versions: reads <c>node --version</c> (system) or lists directories under
/// <c>~/.nvm/versions/node/</c> (nvm). Global npm packages: parses
/// <c>npm list -g --depth=0 --json</c>.
/// Update checks query <c>https://registry.npmjs.org/{name}/latest</c>.
/// </summary>
public sealed class NodeScanner(IProcessRunner runner, IHttpClientFactory httpClientFactory, ILogger<NodeScanner> logger)
    : IScanner
{
    private const string ExecutableName = "node";

    private readonly ConcurrentDictionary<string, Task<string?>> _inflightNpm = new(StringComparer.OrdinalIgnoreCase);

    private string? _nodeExecutablePath;
    private string? _npmExecutablePath;
    private string? _nvmVersionsPath;

    public string Name => "Node";

    /// <inheritdoc/>
    public string DisplayName => "Node";

    /// <inheritdoc/>
    public string ProgressLabel => "Node";

    public OS SupportedOS => OS.MacOS | OS.Windows;
    public AppKind Kind => AppKind.DevTool | AppKind.Package;

    public bool IsAvailable()
    {
        _nodeExecutablePath = ScannerHelper.FindExecutable(ExecutableName);
        _npmExecutablePath = ScannerHelper.FindExecutable("npm");

        var nvmPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nvm", "versions", "node");
        if (Directory.Exists(nvmPath))
        {
            _nvmVersionsPath = nvmPath;
        }

        return _nodeExecutablePath is not null || _nvmVersionsPath is not null;
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<DiscoveredApp> ScanAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var app in EnumerateNodeVersions(cancellationToken))
        {
            yield return app;
        }

        if (_npmExecutablePath is not null)
        {
            await foreach (var app in EnumerateGlobalPackages(_npmExecutablePath, _nodeExecutablePath, cancellationToken))
            {
                yield return app;
            }
        }
    }

    /// <inheritdoc/>
    /// <inheritdoc/>
    public string? GetCacheKey(AppRecord record) =>
        record.App.Attribute.HasFlag(AppAttribute.Sdk) ? null : $"npm|{record.App.UpdateInfo ?? record.App.PackageId ?? record.App.Name}";

    public async IAsyncEnumerable<(AppRecord App, bool Error)> CheckAsync(AppRecord[] apps, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (apps.Length == 0)
        {
            yield break;
        }

        var sdkApps = new List<AppRecord>();
        var npmApps = new List<AppRecord>();

        foreach (var record in apps)
        {
            if (record.App.Attribute.HasFlag(AppAttribute.Sdk))
            {
                sdkApps.Add(record);
            }
            else
            {
                npmApps.Add(record);
            }
        }

        foreach (var record in sdkApps)
        {
            yield return (record, false);
        }

        if (npmApps.Count > 0)
        {
            await foreach (var item in npmApps.WhenAll<AppRecord, (AppRecord Record, bool Error)>(CheckNpmVersionAsync, cancellationToken: cancellationToken))
            {
                yield return item;
            }
        }
    }

    /// <summary>
    /// Queries the npm registry for the latest version of a single package.
    /// Uses in-flight deduplication to avoid redundant requests.
    /// </summary>
    private async Task CheckNpmVersionAsync(AppRecord record, ChannelWriter<(AppRecord Record, bool Error)> writer, CancellationToken cancellationToken)
    {
        var packageName = record.App.UpdateInfo ?? record.App.PackageId ?? record.App.Name;

        try
        {
            var latest = await _inflightNpm
                .GetOrAdd(packageName, name => FetchLatestNpmVersionAsync(name, cancellationToken))
                .ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(latest))
            {
                record.App.LatestVersion = latest;
            }

            await writer.WriteAsync((record, false), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "npm registry check failed for {Package}",
                packageName);
            await writer.WriteAsync((record, true), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Fetches the latest version of an npm package from the registry.
    /// Handles scoped packages by encoding the slash.
    /// </summary>
    private async Task<string?> FetchLatestNpmVersionAsync(string packageName, CancellationToken cancellationToken)
    {
        using var client = httpClientFactory.CreateClient("npm");
        var path = BuildRegistryPath(packageName);

        using var response = await client.GetAsync(path, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            logger.LogDebug("npm registry returned {Status} for {Package}",
                response.StatusCode,
                packageName);
            return null;
        }

        response.EnsureSuccessStatusCode();

        var info = await response.Content
            .ReadFromJsonAsync(NodeJsonContext.Default.NpmPackageLatest, cancellationToken)
            .ConfigureAwait(false);

        return info?.Version;
    }

    private async IAsyncEnumerable<DiscoveredApp> EnumerateNodeVersions([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (_nvmVersionsPath is not null)
        {
            foreach (var app in ScanNvm())
            {
                yield return app;
            }
        }
        else if (_nodeExecutablePath is not null)
        {
            var app = await ScanSystemNodeAsync(cancellationToken);
            if (app is not null)
            {
                yield return app;
            }
        }
    }

    private IEnumerable<DiscoveredApp> ScanNvm()
    {
        string[] versions;
        try
        {
            versions = Directory.GetDirectories(_nvmVersionsPath!, "v*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Cannot list nvm versions in {Dir}", _nvmVersionsPath);
            yield break;
        }

        foreach (var dir in versions)
        {
            var versionTag = Path.GetFileName(dir);
            var version = versionTag.TrimStart('v');

            yield return new DiscoveredApp(this,
                ExecutableName,
                new AppIdentifier(Name, DisplayName, "Sdk"),
                AppKind.DevTool)
            {
                InstalledVersion = version,
                Path = dir,
                Attribute = AppAttribute.DevTool | AppAttribute.Sdk
            };
        }
    }

    private async Task<DiscoveredApp?> ScanSystemNodeAsync(CancellationToken ct)
    {
        var result = await runner.RunAsync(_nodeExecutablePath!, "--version", ct);
        if (!result.Success)
        {
            return null;
        }

        var version = result.StandardOutput.Trim().TrimStart('v');
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        return new DiscoveredApp(this,
            ExecutableName,
            new AppIdentifier(Name, DisplayName, "Sdk"),
            AppKind.DevTool)
        {
            InstalledVersion = version,
            Path = _nodeExecutablePath!,
            Attribute = AppAttribute.DevTool | AppAttribute.Sdk
        };
    }

    /// <summary>
    /// Lists the global packages of npm's current folder and of the folder Node was installed to.
    /// </summary>
    /// <remarks>
    /// The two differ after the user changes npm's <c>prefix</c>. The packages in Node's folder, npm itself
    /// included, stay installed and on <c>PATH</c>, but a plain <c>npm list -g</c> no longer shows them.
    /// </remarks>
    internal async IAsyncEnumerable<DiscoveredApp> EnumerateGlobalPackages(
        string npmPath,
        string? nodePath,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        const string listCommand = "list -g --depth=0 --json";
        var commands = new List<string> { listCommand };

        // On Windows, npm keeps global packages in a different layout, so only npm's current folder is listed.
        if (OperatingSystem.IsMacOS() && Path.GetDirectoryName(Path.GetDirectoryName(nodePath)) is { Length: > 0 } nodePrefix)
        {
            commands.Add($"{listCommand} --prefix \"{nodePrefix}\"");
        }

        var outputs = await Task.WhenAll(commands.Select(command => runner.RunAsync(npmPath, command, cancellationToken)));
        foreach (var (packageName, version) in outputs.SelectMany(ReadGlobalPackages).Distinct())
        {
            yield return new DiscoveredApp(this,
                packageName,
                new AppIdentifier(Name, "npm", "Global Package"),
                AppKind.DevTool)
            {
                PackageId = packageName,
                InstalledVersion = version,
                Attribute = AppAttribute.DevTool | AppAttribute.Library,
                UpdateInfo = packageName,
            };
        }
    }

    private List<(string Name, string? Version)> ReadGlobalPackages(ProcessResult result)
    {
        if (string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            logger.LogWarning("'npm list -g' produced no output. Err: {Err}", result.StandardError.Trim());
            return [];
        }

        try
        {
            return ParseGlobalPackages(result.StandardOutput);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Failed to parse 'npm list -g' JSON output");
            return [];
        }
    }

    /// <summary>
    /// Parses the <c>dependencies</c> object of <c>npm list -g --json</c> output into
    /// (name, version) pairs. A linked local folder (<c>npm link</c>) is not a published package, so it is
    /// left out. Throws <see cref="JsonException"/> on malformed JSON.
    /// </summary>
    internal static List<(string Name, string? Version)> ParseGlobalPackages(string json)
    {
        var packages = new List<(string Name, string? Version)>();

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("dependencies", out var deps))
        {
            return packages;
        }

        foreach (var entry in deps.EnumerateObject())
        {
            if (entry.Value.TryGetProperty("resolved", out var resolved)
                && resolved.ValueKind == JsonValueKind.String
                && resolved.GetString()!.StartsWith("file:", StringComparison.Ordinal))
            {
                continue;
            }

            string? version = null;
            if (entry.Value.TryGetProperty("version", out var verProp))
            {
                version = verProp.GetString();
            }

            packages.Add((entry.Name, version));
        }

        return packages;
    }

    /// <summary>
    /// Builds the registry path for a package name, URL-encoding the '/' in scoped
    /// packages so that <c>@scope/name</c> becomes <c>/@scope%2Fname/latest</c>.
    /// </summary>
    internal static string BuildRegistryPath(string packageName)
    {
        if (!packageName.StartsWith('@'))
        {
            return $"/{packageName}/latest";
        }

        var slashIdx = packageName.IndexOf('/', 1);
        if (slashIdx < 0)
        {
            return $"/{packageName}/latest";
        }

        var scope = packageName[..slashIdx];
        var name = packageName[(slashIdx + 1)..];
        return $"/{scope}%2F{name}/latest";
    }
}

internal sealed class NpmPackageLatest
{
    [JsonPropertyName("version")]
    public string? Version { get; init; }
}

[JsonSerializable(typeof(NpmPackageLatest))]
internal sealed partial class NodeJsonContext : JsonSerializerContext;