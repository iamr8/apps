using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json.Serialization;

namespace apps;

/// <summary>
/// Checks whether a newer version of the apps CLI is available on GitHub Releases.
/// Compares the embedded assembly version against the latest release tag from
/// <c>https://github.com/iamr8/apps</c>.
/// </summary>
public static class SelfUpdateChecker
{
    private const string RepoOwner = "iamr8";
    private const string RepoName = "apps";

    /// <summary>Gets the current version of the running binary from the assembly informational version.</summary>
    public static string CurrentVersion
    {
        get
        {
            var attr = typeof(SelfUpdateChecker).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            var version = attr?.InformationalVersion ?? "0.0.0";
            var plusIdx = version.IndexOf('+');
            return plusIdx >= 0 ? version[..plusIdx] : version;
        }
    }

    /// <summary>
    /// Queries GitHub Releases for the latest version and prints a notice when a newer version is
    /// available, pointing the user at <c>apps --upgrade</c>. Used as a best-effort check at the end
    /// of a normal run; the actual upgrade is performed by <see cref="SelfUpdater"/>.
    /// </summary>
    public static async Task<SelfUpdateResult> CheckForUpdateAsync(IHttpClientFactory httpClientFactory, CancellationToken cancellationToken)
    {
        var info = await FetchLatestReleaseAsync(httpClientFactory, includePrerelease: false, cancellationToken).ConfigureAwait(false);

        if (info.Result == SelfUpdateResult.UpdateAvailable)
        {
            Console.WriteLine();
            Console.WriteLine($"\e[33m⚡ A new version of apps is available: v{info.LatestVersion} (current: v{CurrentVersion})\e[0m");
            Console.WriteLine($"\e[33m   call apps (--upgrade|-u) to upgrade to v{info.LatestVersion}\e[0m");
        }

        return info.Result;
    }

    /// <summary>
    /// Queries GitHub Releases for the release to upgrade to and compares it against the running
    /// binary, without printing anything. Returns the comparison outcome together with the version
    /// tag and downloadable assets so <c>--upgrade</c> can fetch the matching archive.
    /// </summary>
    /// <remarks>
    /// Reads the release list, because <c>/releases/latest</c> never returns a pre-release. See
    /// <see cref="SelectRelease"/> for which release is chosen.
    /// </remarks>
    internal static Task<SelfUpdateInfo> FetchLatestReleaseAsync(
        IHttpClientFactory httpClientFactory,
        bool includePrerelease,
        CancellationToken cancellationToken) =>
        FetchLatestReleaseAsync(httpClientFactory, CurrentVersion, includePrerelease, cancellationToken);

    /// <summary>Same as the overload without <paramref name="currentVersion"/>; tests pass the running version in.</summary>
    internal static async Task<SelfUpdateInfo> FetchLatestReleaseAsync(
        IHttpClientFactory httpClientFactory,
        string currentVersion,
        bool includePrerelease,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = httpClientFactory.CreateClient("github-api");
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/repos/{RepoOwner}/{RepoName}/releases?per_page=20");

            // The list names the binary that --upgrade installs with sudo, so it must never come from a user-writable file.
            request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return new SelfUpdateInfo(SelfUpdateResult.CheckFailed, null, [], null);
            }

            var releases = await response.Content
                .ReadFromJsonAsync(SelfUpdateJsonContext.Default.SelfUpdateReleaseArray, cancellationToken)
                .ConfigureAwait(false);

            if (releases is null)
            {
                return new SelfUpdateInfo(SelfUpdateResult.CheckFailed, null, [], null);
            }

            var (target, newerPrerelease) = SelectRelease(releases, currentVersion, includePrerelease);
            if (target is null)
            {
                return new SelfUpdateInfo(SelfUpdateResult.UpToDate, null, [], null, newerPrerelease);
            }

            return new SelfUpdateInfo(SelfUpdateResult.UpdateAvailable, target.TagName!.TrimStart('v'), target.Assets ?? [], target.Body, newerPrerelease);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Self-update check is best-effort; swallow failures silently.
            return new SelfUpdateInfo(SelfUpdateResult.CheckFailed, null, [], null);
        }
    }

    /// <summary>
    /// Picks the release to upgrade to: the newest stable release, or the newest of any kind when
    /// <paramref name="includePrerelease"/> is set or the running build is itself a pre-release. Drafts
    /// are never taken. Also returns a pre-release newer than both, to mention to a stable user.
    /// </summary>
    /// <remarks>
    /// Only newer releases are taken, so a pre-release build moves to stable only when a newer stable
    /// release ships. A downgrade could read files a newer build changed, so it is never offered.
    /// </remarks>
    internal static (SelfUpdateRelease? Target, string? NewerPrerelease) SelectRelease(
        IEnumerable<SelfUpdateRelease> releases,
        string currentVersion,
        bool includePrerelease)
    {
        var anyTrack = includePrerelease || currentVersion.Contains('-');
        var newer = releases
            .Where(r => !r.Draft && !string.IsNullOrWhiteSpace(r.TagName?.TrimStart('v')))
            .Where(r => VersionComparer.IsNewer(currentVersion, r.TagName!.TrimStart('v')))
            .OrderByDescending(r => r.TagName!.TrimStart('v'), VersionComparer.Instance)
            .ToArray();

        var target = newer.FirstOrDefault(r => anyTrack || !r.Prerelease);
        var newestPrerelease = newer.FirstOrDefault(r => r.Prerelease);
        var hint = !anyTrack && newestPrerelease is not null && (target is null || newer[0] == newestPrerelease)
            ? newestPrerelease.TagName!.TrimStart('v')
            : null;

        return (target, hint);
    }
}

/// <summary>Result of a latest-release lookup: the comparison outcome, version tag, assets, and changelog body.</summary>
internal readonly record struct SelfUpdateInfo(
    SelfUpdateResult Result,
    string? LatestVersion,
    IReadOnlyList<ReleaseAsset> Assets,
    string? Changelog,
    string? NewerPrerelease = null);

/// <summary>Outcome of a self-update check against GitHub Releases.</summary>
public enum SelfUpdateResult
{
    /// <summary>The running binary is already at the latest published version.</summary>
    UpToDate,
    /// <summary>A newer version is available; the notice has already been printed.</summary>
    UpdateAvailable,
    /// <summary>The check could not complete (network error, rate limit, or unexpected response).</summary>
    CheckFailed
}

internal sealed record SelfUpdateRelease(
    [property: JsonPropertyName("tag_name")]
    string? TagName,
    [property: JsonPropertyName("body")]
    string? Body,
    [property: JsonPropertyName("assets")]
    ReleaseAsset[]? Assets,
    [property: JsonPropertyName("prerelease")]
    bool Prerelease,
    [property: JsonPropertyName("draft")]
    bool Draft);

/// <summary>A single downloadable asset attached to a GitHub release.</summary>
internal sealed record ReleaseAsset(
    [property: JsonPropertyName("name")]
    string? Name,
    [property: JsonPropertyName("browser_download_url")]
    string? DownloadUrl);

[JsonSerializable(typeof(SelfUpdateRelease[]))]
internal sealed partial class SelfUpdateJsonContext : JsonSerializerContext;