using System.Diagnostics;

using apps.Components.Audit;

namespace apps;

/// <summary>
/// A discovered app enriched with a resolved update method and check results.
/// Built in-memory from <see cref="App"/> — no database backing.
/// </summary>
[DebuggerDisplay("{App.Name} v{App.InstalledVersion}")]
public sealed class AppRecord(DiscoveredApp app)
{
    /// <summary>
    /// Error message from the most recent update check, or <see langword="null"/> when the
    /// last check succeeded.
    /// </summary>
    public string? LastCheckError { get; init; }

    /// <summary>
    /// Known CVE vulnerabilities found for this package during a <c>--check</c> audit.
    /// Empty when no audit was run or no vulnerabilities were found.
    /// </summary>
    public IReadOnlyList<VulnerabilityInfo>? Vulnerabilities { get; set; }

    /// <summary>
    /// When <c>true</c>, the package is pinned at its current version.
    /// Pinned packages are shown in output but update checking is suppressed for them.
    /// </summary>
    public bool IsPinned { get; set; }

    /// <summary>
    /// When the latest version came from the update-check cache, the time of the check that produced
    /// it; <see langword="null"/> when this run checked the app over the network.
    /// </summary>
    public DateTimeOffset? CheckedAt { get; set; }

    /// <summary>
    /// <see langword="true"/> when this run's check failed and the latest version is an older cached value.
    /// </summary>
    public bool IsStale { get; set; }

    /// <summary>
    /// When <c>true</c>, the update status could not be determined — a genuine check failure
    /// (network/registry error) or an unresolvable package (an image that needs a registry login, an
    /// app with no known update source). Such rows are rendered dimmed so they are not mistaken
    /// for confirmed up-to-date packages. A package with a known <see cref="NoSourceReason"/> is not unchecked.
    /// </summary>
    public bool CheckFailed { get; set; }

    /// <summary>
    /// <see langword="true"/> when the check hid a failed lookup behind a normal result, so the result must not be cached.
    /// </summary>
    public bool SkipCache { get; set; }

    /// <summary>
    /// What updates this app when no update source was found for it: <c>macOS</c>, or the path of
    /// the program the app runs. <see langword="null"/> when unknown.
    /// </summary>
    public string? ManagedBy { get; set; }

    /// <summary>
    /// Why the app has no public update source, such as <c>not on Docker Hub</c>. An app with a known
    /// reason is not counted as unchecked. <see langword="null"/> when there is none.
    /// </summary>
    public string? NoSourceReason { get; set; }

    public List<AppRecord>? SubApps => App.SubApps?.Select(c => From(new KeyValuePair<string, DiscoveredApp>(c.Name, c))).ToList() ?? null;

    public DiscoveredApp App { get; init; } = app;

    /// <summary><see langword="true"/> when <see cref="DiscoveredApp.LatestVersion"/> is newer than the installed version.</summary>
    /// <remarks>
    /// A <c>sha256:</c> latest version is a digest that a checker sets only when it differs from the local one,
    /// so it counts as an update by itself. Compared with a tag such as <c>trixie</c>, it would sort as older.
    /// </remarks>
    public bool UpdateAvailable =>
        App.LatestVersion?.StartsWith("sha256:", StringComparison.Ordinal) == true
        || IsOutdated(App);

    /// <summary>
    /// <see langword="true"/> when this app or any of its sub-apps has a newer version available.
    /// Used by the outdated-only view and the update count so a sub-app update (e.g. a Homebrew
    /// cask channel) still surfaces even when the parent bundle is itself current.
    /// </summary>
    public bool HasUpdate =>
        UpdateAvailable
        || (App.SubApps is { Count: > 0 } subApps
            && subApps.Any(IsOutdated));

    /// <summary>Creates an <see cref="AppRecord"/> from a <see cref="App"/>.</summary>
    public static AppRecord From(KeyValuePair<string, DiscoveredApp> kvp) => new(kvp.Value);

    /// <summary>
    /// Compares the versions. Some apps show a shortened version (<c>1.219.1</c>) and keep the full one
    /// (<c>1.219.1.1</c>) as their build number, so a latest version equal to that build number is installed already.
    /// </summary>
    private static bool IsOutdated(DiscoveredApp app)
    {
        var fullVersionInstalled = app.InstalledBuildNumber is { } build
            && build == app.LatestVersion
            && build.StartsWith(app.InstalledVersion + ".", StringComparison.Ordinal);

        return !fullVersionInstalled && VersionComparer.IsNewer(app.InstalledVersion, app.LatestVersion);
    }
}