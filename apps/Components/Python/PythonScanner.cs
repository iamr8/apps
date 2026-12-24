using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading.Channels;

using Microsoft.Extensions.Logging;

namespace apps.Components.Python;

/// <summary>
/// Discovers Python 3 interpreters installed from python.org or by <c>uv</c>, and the packages the user
/// installed with <c>pip</c> for each Python version. Everything is read from disk; Python is never run.
/// </summary>
/// <remarks>
/// <para>
/// A package counts only when pip marked it as <c>REQUESTED</c>, so dependencies are not listed. A package
/// installed from a URL or a local folder (<c>direct_url.json</c>) has no index to check and is left out.
/// </para>
/// <para>
/// Homebrew's Python is a formula, so the macOS scanner reports it. Apple's Python is updated with the
/// developer tools, so only its user-installed packages are listed.
/// </para>
/// </remarks>
public sealed partial class PythonScanner(IHttpClientFactory httpClientFactory, ILogger<PythonScanner> logger) : IScanner
{
    private const string PythonOrgSource = "python.org";
    private const string UvSource = "uv";

    private static readonly string UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public string Name => "Python";

    /// <inheritdoc/>
    public string DisplayName => "Python";

    public OS SupportedOS => OS.MacOS;

    public AppKind Kind => AppKind.DevTool;

    /// <summary>The folder where the python.org installer puts each minor version. Settable in tests.</summary>
    internal string FrameworkVersionsPath { get; init; } = "/Library/Frameworks/Python.framework/Versions";

    /// <summary>The folder where <c>uv</c> installs interpreters. Settable in tests.</summary>
    internal string UvPythonPath { get; init; } = Path.Combine(UserProfile, ".local", "share", "uv", "python");

    /// <summary>The folder that holds the user's packages for each minor version. Settable in tests.</summary>
    internal string UserLibraryPath { get; init; } = Path.Combine(UserProfile, "Library", "Python");

    public bool IsAvailable() =>
        Directory.Exists(FrameworkVersionsPath) || Directory.Exists(UvPythonPath) || Directory.Exists(UserLibraryPath);

    /// <inheritdoc/>
    public async IAsyncEnumerable<DiscoveredApp> ScanAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var frameworks = FindMinorFolders(FrameworkVersionsPath);
        foreach (var (minor, folder) in frameworks)
        {
            var version = await ReadFrameworkVersionAsync(folder, cancellationToken).ConfigureAwait(false);
            if (version is not null)
            {
                yield return CreateInterpreter(PythonOrgSource, minor, version, folder);
            }
        }

        foreach (var (minor, version, folder) in FindUvInterpreters())
        {
            yield return CreateInterpreter(UvSource, minor, version, folder);
        }

        // Python loads the user's copy of a package before the framework's copy, so the user's folders come first.
        var sitePackages = FindMinorFolders(UserLibraryPath)
            .Select(f => (f.Minor, Folder: Path.Combine(f.Folder, "lib", "python", "site-packages")))
            .Concat(frameworks.Select(f => (f.Minor, Folder: Path.Combine(f.Folder, "lib", $"python3.{f.Minor}", "site-packages"))));
        var seen = new HashSet<(int Minor, string Name)>();
        foreach (var (minor, folder) in sitePackages)
        {
            await foreach (var (name, version, path) in ReadRequestedPackagesAsync(folder, cancellationToken).ConfigureAwait(false))
            {
                var normalizedName = NormalizeName(name);
                if (seen.Add((minor, normalizedName)))
                {
                    yield return new DiscoveredApp(this, $"{name} (3.{minor})", new AppIdentifier(Name, "PyPI"), AppKind.DevTool)
                    {
                        InstalledVersion = version,
                        Path = path,
                        Attribute = AppAttribute.DevTool | AppAttribute.Library,
                        UpdateInfo = normalizedName,
                        OwnerId = $"3.{minor}",
                    };
                }
            }
        }
    }

    /// <inheritdoc/>
    public string? GetCacheKey(AppRecord record) => $"{GetSource(record)}|{record.App.OwnerId}";

    /// <inheritdoc/>
    /// <remarks>
    /// An installed version that is not plain numeric, such as <c>2.9.0.post0</c>, cannot be compared
    /// correctly, so its row is unchecked instead of wrongly up to date.
    /// </remarks>
    public void ClassifyResult(AppRecord record, bool error)
    {
        if (error)
        {
            return;
        }

        if (!PythonVersionRules.IsPlainNumeric(record.App.InstalledVersion))
        {
            record.App.LatestVersion = null;
        }

        record.CheckFailed = record.App.LatestVersion is null;
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<(AppRecord App, bool Error)> CheckAsync(AppRecord[] apps, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var groups = apps.GroupBy(GetSource);
        await foreach (var result in groups.WhenAll<IGrouping<string, AppRecord>, (AppRecord App, bool Error)>(CheckSourceAsync, cancellationToken).ConfigureAwait(false))
        {
            yield return result;
        }
    }

    /// <summary>Asks one source once, then answers every record that depends on it.</summary>
    private async Task CheckSourceAsync(
        IGrouping<string, AppRecord> group,
        ChannelWriter<(AppRecord App, bool Error)> writer,
        CancellationToken cancellationToken)
    {
        Func<int, string?>? findLatest = null;
        try
        {
            findLatest = group.Key switch
            {
                PythonOrgSource => await FetchPythonOrgAsync(cancellationToken).ConfigureAwait(false),
                UvSource => await FetchEndOfLifeAsync(cancellationToken).ConfigureAwait(false),
                _ => await FetchPyPiAsync(group.First().App.UpdateInfo!, cancellationToken).ConfigureAwait(false)
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Python update check failed for {Source}", group.Key);
        }

        foreach (var record in group)
        {
            if (findLatest is not null)
            {
                record.App.LatestVersion = findLatest(ParseMinor(record.App.OwnerId!));
            }

            await writer.WriteAsync((record, findLatest is null), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads the newest patch of each minor version that has a macOS installer. A minor version that only
    /// gets security fixes is released as source code, which the installer user cannot install.
    /// </summary>
    private async Task<Func<int, string?>> FetchPythonOrgAsync(CancellationToken cancellationToken)
    {
        using var client = httpClientFactory.CreateClient("python-org");
        var files = await client
            .GetFromJsonAsync("/api/v2/downloads/release_file/?os=2", PythonJsonContext.Default.PythonOrgFileArray, cancellationToken)
            .ConfigureAwait(false);

        var versions = (files ?? [])
            .Select(f => InstallerUrl().Match(f.Url ?? string.Empty))
            .Where(m => m.Success)
            .Select(m => Version.Parse(m.Groups["version"].Value))
            .ToArray();
        return minor => versions.Where(v => v.Minor == minor).Max()?.ToString();
    }

    /// <summary>Reads the newest patch of each minor version. The builds that <c>uv</c> installs follow these releases.</summary>
    private async Task<Func<int, string?>> FetchEndOfLifeAsync(CancellationToken cancellationToken)
    {
        using var client = httpClientFactory.CreateClient("endoflife");
        var response = await client
            .GetFromJsonAsync("/api/v1/products/python/", PythonJsonContext.Default.EndOfLifeResponse, cancellationToken)
            .ConfigureAwait(false);

        var releases = response?.Result?.Releases ?? [];
        return minor => releases.FirstOrDefault(r => r.Name == $"3.{minor}")?.Latest?.Name;
    }

    private async Task<Func<int, string?>> FetchPyPiAsync(string packageName, CancellationToken cancellationToken)
    {
        using var client = httpClientFactory.CreateClient("pypi");
        using var response = await client.GetAsync($"/pypi/{Uri.EscapeDataString(packageName)}/json", cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            logger.LogDebug("PyPI has no package {Package}", packageName);
            return _ => null;
        }

        response.EnsureSuccessStatusCode();
        var project = await response.Content.ReadFromJsonAsync(PythonJsonContext.Default.PypiProject, cancellationToken).ConfigureAwait(false);
        return minor => project is null ? null : PythonVersionRules.FindNewest(project, minor);
    }

    private DiscoveredApp CreateInterpreter(
        string source,
        int minor,
        string version,
        string folder)
    {
        // The source is part of the name: the scan merges items that share a name.
        return new DiscoveredApp(this, $"Python 3.{minor} ({source})", new AppIdentifier(Name, DisplayName), AppKind.DevTool)
        {
            InstalledVersion = version,
            Path = folder,
            Attribute = AppAttribute.DevTool | AppAttribute.Sdk,
            UpdateInfo = source,
            OwnerId = $"3.{minor}",
        };
    }

    private async Task<string?> ReadFrameworkVersionAsync(string folder, CancellationToken cancellationToken)
    {
        var plist = Path.Combine(folder, "Resources", "Info.plist");
        try
        {
            var match = BundleVersion().Match(await File.ReadAllTextAsync(plist, cancellationToken).ConfigureAwait(false));
            return match.Success ? match.Groups["version"].Value : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An uninstalled version can leave its folder behind.
            logger.LogDebug(ex, "No Python version in {Path}", plist);
            return null;
        }
    }

    /// <summary>Returns the newest patch of each minor version. <c>uv</c> keeps older patches after an upgrade.</summary>
    private IEnumerable<(int Minor, string Version, string Folder)> FindUvInterpreters()
    {
        if (!Directory.Exists(UvPythonPath))
        {
            return [];
        }

        return Directory.GetDirectories(UvPythonPath)
            .Select(folder => (Folder: folder, Match: UvFolder().Match(Path.GetFileName(folder))))
            .Where(f => f.Match.Success)
            .Select(f => (Minor: ParseMinor(f.Match.Groups["minor"].Value), Version: f.Match.Groups["version"].Value, f.Folder))
            .GroupBy(f => f.Minor)
            .Select(g => g.MaxBy(f => Version.Parse(f.Version)));
    }

    private async IAsyncEnumerable<(string Name, string Version, string Path)> ReadRequestedPackagesAsync(string sitePackages, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!Directory.Exists(sitePackages))
        {
            yield break;
        }

        foreach (var distInfo in Directory.GetDirectories(sitePackages, "*.dist-info"))
        {
            if (!File.Exists(Path.Combine(distInfo, "REQUESTED")) || File.Exists(Path.Combine(distInfo, "direct_url.json")))
            {
                continue;
            }

            if (await ReadMetadataAsync(Path.Combine(distInfo, "METADATA"), cancellationToken).ConfigureAwait(false) is { } package)
            {
                yield return (package.Name, package.Version, distInfo);
            }
        }
    }

    /// <summary>Reads the name and version headers. The headers end at the first empty line.</summary>
    private async Task<(string Name, string Version)?> ReadMetadataAsync(string path, CancellationToken cancellationToken)
    {
        string? name = null;
        string? version = null;
        try
        {
            await foreach (var line in File.ReadLinesAsync(path, cancellationToken).ConfigureAwait(false))
            {
                if (line.Length == 0)
                {
                    break;
                }

                if (line.StartsWith("Name:", StringComparison.OrdinalIgnoreCase))
                {
                    name = line["Name:".Length..].Trim();
                }
                else if (line.StartsWith("Version:", StringComparison.OrdinalIgnoreCase))
                {
                    version = line["Version:".Length..].Trim();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Cannot read the Python package metadata at {Path}", path);
            return null;
        }

        return string.IsNullOrEmpty(name) || string.IsNullOrEmpty(version) ? null : (name, version);
    }

    /// <summary>Returns the folders named <c>3.x</c>.</summary>
    private static (int Minor, string Folder)[] FindMinorFolders(string root)
    {
        if (!Directory.Exists(root))
        {
            return [];
        }

        return Directory.GetDirectories(root)
            .Where(folder => MinorFolder().IsMatch(Path.GetFileName(folder)))
            .Select(folder => (ParseMinor(Path.GetFileName(folder)), folder))
            .ToArray();
    }

    /// <summary>Names where the latest version comes from. A package can itself be called <c>uv</c>, so packages have a prefix.</summary>
    private static string GetSource(AppRecord record) =>
        record.App.Attribute.HasFlag(AppAttribute.Library) ? $"pypi|{record.App.UpdateInfo}" : record.App.UpdateInfo!;

    private static int ParseMinor(string version) => int.Parse(version.AsSpan(version.IndexOf('.') + 1), CultureInfo.InvariantCulture);

    /// <summary>Returns the name as PyPI stores it: lower case, with <c>-</c> for each run of <c>-</c>, <c>_</c> and <c>.</c>.</summary>
    private static string NormalizeName(string name) => NameSeparators().Replace(name, "-").ToLowerInvariant();

    [GeneratedRegex(@"^3\.\d{1,3}$", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex MinorFolder();

    [GeneratedRegex(@"^cpython-(?<version>(?<minor>3\.\d{1,3})\.\d{1,3})-macos-", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex UvFolder();

    [GeneratedRegex(@"<key>CFBundleVersion</key>\s*<string>(?<version>3\.\d+\.\d+)</string>", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex BundleVersion();

    [GeneratedRegex(@"/python-(?<version>3\.\d{1,3}\.\d{1,3})-macos[\w.]*\.pkg$", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex InstallerUrl();

    [GeneratedRegex("[-_.]+", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex NameSeparators();
}
