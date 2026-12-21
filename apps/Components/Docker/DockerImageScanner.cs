using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Channels;

using Microsoft.Extensions.Logging;

namespace apps.Components.Docker;

/// <summary>
/// Discovers local Docker images via <c>docker images</c> and checks each image's tag
/// against its registry (Docker Hub, or the host in the image name) to detect content changes behind a stable tag.
/// One <see cref="AppKind.DevTool"/> entry is emitted per unique repository:tag pair.
/// Images with no registry digest (locally built) are skipped; images on registries that need a login stay unchecked.
/// </summary>
public sealed partial class DockerImageScanner(IProcessRunner runner, IHttpClientFactory httpClientFactory, ILogger<DockerImageScanner> logger)
    : IScanner
{
    private static readonly string[] ManifestMediaTypes =
    [
        "application/vnd.oci.image.index.v1+json",
        "application/vnd.docker.distribution.manifest.list.v2+json",
        "application/vnd.oci.image.manifest.v1+json",
        "application/vnd.docker.distribution.manifest.v2+json",
    ];

    private static readonly string PreferredArch =
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "amd64";

    private string? _executablePath;

    public string Name => "Docker";

    /// <inheritdoc/>
    public string DisplayName => "Docker";

    /// <inheritdoc/>
    public string ProgressLabel => "Docker Images";

    /// <inheritdoc/>
    public string ProgressItemNoun => "image";

    public OS SupportedOS => OS.MacOS | OS.Windows;
    public AppKind Kind => AppKind.DevTool;

    public bool IsAvailable()
    {
        _executablePath = ScannerHelper.FindExecutable("docker");
        return _executablePath is not null;
    }

    /// <inheritdoc/>
    public bool StripTagFromDisplayName => true;

    /// <inheritdoc/>
    public async IAsyncEnumerable<DiscoveredApp> ScanAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        const string format = @"--format {{.Repository}}|{{.Tag}}|{{.Digest}}|{{.ID}}";
        var result = await runner.RunAsync(_executablePath!, $"images {format}", cancellationToken);

        if (!result.Success)
        {
            logger.LogWarning("'docker images' failed ({Code}): {Err}", result.ExitCode, result.StandardError.Trim());
            yield break;
        }

        var localImageIds = await GetLocallyBuiltImageIdsAsync(cancellationToken);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var lines = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            if (ParseLine(line, seen, localImageIds) is { } app)
            {
                yield return app;
            }
        }
    }

    /// <summary>
    /// Returns the IDs of images built locally by Docker Compose (identified by the
    /// <c>com.docker.compose.project</c> label). Such images are not published to any registry,
    /// so checking them against Docker Hub only produces spurious errors.
    /// </summary>
    private async Task<HashSet<string>> GetLocallyBuiltImageIdsAsync(CancellationToken cancellationToken)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var result = await runner.RunAsync(_executablePath!, "images --filter label=com.docker.compose.project --format {{.ID}}", cancellationToken);

        if (!result.Success)
        {
            return ids;
        }

        foreach (var id in result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            ids.Add(id);
        }

        return ids;
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<(AppRecord App, bool Error)> CheckAsync(AppRecord[] apps, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (apps.Length == 0)
        {
            yield break;
        }

        await foreach (var item in apps.WhenAll<AppRecord, (AppRecord Record, bool Error)>(CheckImageAsync, cancellationToken: cancellationToken))
        {
            yield return item;
        }
    }

    /// <summary>
    /// Compares the locally stored sha256 digest against the remote digest from Docker Hub.
    /// </summary>
    private async Task CheckImageAsync(
        AppRecord record,
        ChannelWriter<(AppRecord Record, bool Error)> writer,
        CancellationToken cancellationToken)
    {
        var imageRef = record.App.UpdateInfo;
        if (string.IsNullOrWhiteSpace(imageRef))
        {
            await writer.WriteAsync((record, false), cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!TryParseImageRef(imageRef, out var ns, out var repo, out var tag))
        {
            if (TryParseRegistryRef(imageRef, out var host, out var path, out var registryTag))
            {
                await CheckRegistryImageAsync(record, host, path, registryTag, writer, cancellationToken).ConfigureAwait(false);
                return;
            }

            record.CheckFailed = true;
            await writer.WriteAsync((record, false), cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            using var client = httpClientFactory.CreateClient("dockerhub");
            using var response = await client
                .GetAsync($"/v2/repositories/{ns}/{repo}/tags/{tag}", cancellationToken)
                .ConfigureAwait(false);

            if (response.StatusCode is System.Net.HttpStatusCode.NotFound)
            {
                // Tag/repo not on Docker Hub (e.g. a locally-built image): there is nothing to compare against.
                logger.LogDebug("Docker Hub has no tag {Image}", imageRef);
                record.NoSourceReason = "not on Docker Hub";
                await writer.WriteAsync((record, false), cancellationToken).ConfigureAwait(false);
                return;
            }

            response.EnsureSuccessStatusCode();

            var tagInfo = await response.Content
                .ReadFromJsonAsync(DockerJsonContext.Default.DockerTagInfo, cancellationToken)
                .ConfigureAwait(false);

            var remoteDigest = tagInfo?.Digest;

            if (string.IsNullOrWhiteSpace(remoteDigest))
            {
                remoteDigest = tagInfo?.Images?
                    .FirstOrDefault(img =>
                        string.Equals(img.Os, "linux", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(img.Architecture, PreferredArch, StringComparison.OrdinalIgnoreCase))
                    ?.Digest;
            }

            if (string.IsNullOrWhiteSpace(remoteDigest))
            {
                remoteDigest = tagInfo?.Images?
                    .FirstOrDefault(img => string.Equals(img.Os, "linux", StringComparison.OrdinalIgnoreCase))
                    ?.Digest;
            }

            if (string.IsNullOrWhiteSpace(remoteDigest))
            {
                await writer.WriteAsync((record, false), cancellationToken).ConfigureAwait(false);
                return;
            }

            ApplyRemoteDigest(record, remoteDigest);
            if (record.App.LatestVersion is not null)
            {
                await LabelLatestTagAsync(
                    client,
                    record,
                    $"{ns}/{repo}",
                    tag,
                    remoteDigest,
                    cancellationToken).ConfigureAwait(false);
            }

            await writer.WriteAsync((record, false), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to fetch digest update for {Image}", imageRef);
            record.CheckFailed = true;
            await writer.WriteAsync((record, true), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Labels the new digest with a readable tag from the newest page of the repository's Docker Hub tags.
    /// Keeps the digest when no other tag on that page has it or the request fails.
    /// </summary>
    /// <remarks>
    /// Tags that move together are pushed together, so the newest page holds the tags that share the new digest.
    /// The label is only for display, so a failure here does not fail the check.
    /// </remarks>
    private async Task LabelLatestTagAsync(
        HttpClient client,
        AppRecord record,
        string repoPath,
        string tag,
        string remoteDigest,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client
                .GetAsync($"/v2/repositories/{repoPath}/tags?page_size=100&ordering=last_updated", cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("Docker Hub answered {Status} for the tags of {Repo}", (int)response.StatusCode, repoPath);
                return;
            }

            var page = await response.Content
                .ReadFromJsonAsync(DockerJsonContext.Default.DockerTagPage, cancellationToken)
                .ConfigureAwait(false);
            var matching = page?.Results?
                .Where(t => t.Name is not null && string.Equals(t.Digest, remoteDigest, StringComparison.Ordinal))
                .Select(t => t.Name!) ?? [];
            record.App.LatestVersionLabel = PickReadableTag(tag, matching);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed to read the tags of {Repo}", repoPath);
        }
    }

    /// <summary>
    /// Reads the tag's manifest digest from a registry through the standard registry API. A registry that
    /// asks for a Bearer token gets one anonymous token request; no stored login is ever used, so an image
    /// that needs one stays unchecked.
    /// </summary>
    private async Task CheckRegistryImageAsync(
        AppRecord record,
        string host,
        string path,
        string tag,
        ChannelWriter<(AppRecord Record, bool Error)> writer,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = httpClientFactory.CreateClient("oci-registry");
            var manifestUri = new Uri($"https://{host}/v2/{path}/manifests/{tag}");

            var response = await HeadManifestAsync(client, manifestUri, token: null, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized
                && BuildTokenUri(response.Headers.WwwAuthenticate.FirstOrDefault(h => h.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))?.Parameter, path) is { } tokenUri
                && await FetchAnonymousTokenAsync(client, tokenUri, cancellationToken).ConfigureAwait(false) is { } token)
            {
                response.Dispose();
                response = await HeadManifestAsync(client, manifestUri, token, cancellationToken).ConfigureAwait(false);
            }

            using (response)
            {
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                {
                    logger.LogDebug("Registry {Host} answered {Status} for {Image}; treating as unresolvable", host, (int)response.StatusCode, record.App.UpdateInfo);
                    record.CheckFailed = true;
                    await writer.WriteAsync((record, false), cancellationToken).ConfigureAwait(false);
                    return;
                }

                response.EnsureSuccessStatusCode();
                if (response.Headers.TryGetValues("Docker-Content-Digest", out var digests) && digests.FirstOrDefault() is { Length: > 0 } remoteDigest)
                {
                    ApplyRemoteDigest(record, remoteDigest);
                }
            }

            await writer.WriteAsync((record, false), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to fetch digest update for {Image}", record.App.UpdateInfo);
            record.CheckFailed = true;
            await writer.WriteAsync((record, true), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<HttpResponseMessage> HeadManifestAsync(HttpClient client, Uri manifestUri, string? token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, manifestUri);
        foreach (var mediaType in ManifestMediaTypes)
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
        }

        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> FetchAnonymousTokenAsync(HttpClient client, Uri tokenUri, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(tokenUri, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var body = await response.Content.ReadFromJsonAsync(DockerJsonContext.Default.RegistryToken, cancellationToken).ConfigureAwait(false);
        return body?.Token ?? body?.AccessToken;
    }

    private static void ApplyRemoteDigest(AppRecord record, string remoteDigest)
    {
        var localDigest = record.App.Digest;
        if (!string.IsNullOrWhiteSpace(localDigest)
            && localDigest.StartsWith("sha256:", StringComparison.Ordinal)
            && !string.Equals(localDigest, remoteDigest, StringComparison.Ordinal))
        {
            record.App.LatestVersion = remoteDigest;
        }
    }

    [GeneratedRegex(@"(\w+)=""([^""]*)""", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex ChallengeParameterRegex();

    [GeneratedRegex(@"^\d+(?:\.\d+)*", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex TagVersionRegex();

    private DiscoveredApp? ParseLine(string line, HashSet<string> seen, HashSet<string> localImageIds)
    {
        var parts = line.Split('|', 4);
        if (parts.Length < 4)
        {
            return null;
        }

        var repo = parts[0].Trim();
        var tag = parts[1].Trim();

        if (repo == "<none>" || tag == "<none>")
        {
            return null;
        }

        // Skip images built locally by Compose that carry no registry host — they exist only on
        // this machine, so a Docker Hub lookup would always fail. Host-qualified references
        // (e.g. mcr.microsoft.com/...) stay, even if Compose-labelled.
        var id = parts[3].Trim();
        if (localImageIds.Contains(id) && !HasRegistryHost(repo))
        {
            return null;
        }

        var imageRef = $"{repo}:{tag}";
        if (!seen.Add(imageRef))
        {
            return null;
        }

        var digest = parts[2].Trim() is { Length: > 0 } d && d != "<none>" ? d : null;

        if (digest is null)
        {
            return null;
        }

        return new DiscoveredApp(this,
            imageRef,
            new AppIdentifier(Name, DisplayName, "Image"),
            AppKind.DevTool)
        {
            InstalledVersion = tag,
            Digest = digest,
            Attribute = AppAttribute.DevTool | AppAttribute.Image,
            UpdateInfo = imageRef,
        };
    }

    /// <summary>
    /// Splits an image reference into its Docker Hub namespace, repository, and tag.
    /// Official images get the <c>library</c> namespace and a missing tag defaults to <c>latest</c>.
    /// Returns <see langword="false"/> for private-registry references (host contains a '.' or ':').
    /// </summary>
    /// <summary>
    /// Returns <see langword="true"/> when a repository name is qualified by a registry host
    /// (its first path segment contains a '.' or ':' — e.g. <c>mcr.microsoft.com/...</c>).
    /// </summary>
    /// <summary>
    /// Builds the anonymous token request from a <c>Bearer</c> challenge's parameters, asking for pull
    /// access to <paramref name="repoPath"/> when the challenge names no scope.
    /// Returns <see langword="null"/> unless the realm is an absolute HTTPS URL.
    /// </summary>
    internal static Uri? BuildTokenUri(string? challenge, string repoPath)
    {
        if (string.IsNullOrEmpty(challenge))
        {
            return null;
        }

        var parameters = ChallengeParameterRegex().Matches(challenge)
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value, StringComparer.OrdinalIgnoreCase);
        if (!parameters.TryGetValue("realm", out var realm)
            || !Uri.TryCreate(realm, UriKind.Absolute, out var realmUri)
            || realmUri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        var query = new List<string>(2);
        if (parameters.TryGetValue("service", out var service))
        {
            query.Add($"service={Uri.EscapeDataString(service)}");
        }

        var scope = parameters.GetValueOrDefault("scope") ?? $"repository:{repoPath}:pull";
        query.Add($"scope={Uri.EscapeDataString(scope)}");

        return new UriBuilder(realmUri) { Query = string.Join('&', query) }.Uri;
    }

    /// <summary>
    /// Splits a registry-qualified image reference (<c>host/path[:tag]</c>) into its host, repository
    /// path, and tag. Returns <see langword="false"/> when the first segment is not a registry host.
    /// </summary>
    internal static bool TryParseRegistryRef(string imageRef, out string host, out string path, out string tag)
    {
        host = path = tag = string.Empty;

        var slashIdx = imageRef.IndexOf('/');
        if (slashIdx < 0 || !HasRegistryHost(imageRef))
        {
            return false;
        }

        host = imageRef[..slashIdx];
        var rest = imageRef[(slashIdx + 1)..];
        var colonIdx = rest.LastIndexOf(':');
        path = colonIdx > 0 ? rest[..colonIdx] : rest;
        tag = colonIdx > 0 ? rest[(colonIdx + 1)..] : "latest";
        return path.Length > 0 && tag.Length > 0;
    }

    /// <summary>
    /// Picks the most readable of the tags that share the new digest: the most specific version of the same
    /// variant (<c>16</c> → <c>16.16</c>, <c>16-alpine</c> → <c>16.16-alpine</c>, <c>latest</c> → <c>8.12.2</c>),
    /// else the longest other tag (<c>24.04</c> → <c>noble-20261214</c>).
    /// Returns <see langword="null"/> when no other tag matches.
    /// </summary>
    internal static string? PickReadableTag(string currentTag, IEnumerable<string> matchingTags)
    {
        var (version, variant) = SplitTag(currentTag);
        if (version.Length == 0)
        {
            variant = currentTag == "latest" ? "" : "-" + currentTag;
        }

        string? best = null;
        var bestParts = 0;
        string? longest = null;
        foreach (var tag in matchingTags)
        {
            if (tag == currentTag)
            {
                continue;
            }

            if (longest is null || tag.Length > longest.Length)
            {
                longest = tag;
            }

            var (tagVersion, tagVariant) = SplitTag(tag);
            if (tagVersion.Length == 0
                || tagVariant != variant
                || (version.Length > 0 && !tagVersion.StartsWith(version + ".", StringComparison.Ordinal)))
            {
                continue;
            }

            var parts = tagVersion.Count(c => c == '.') + 1;
            if (parts > bestParts)
            {
                best = tag;
                bestParts = parts;
            }
        }

        return best ?? longest;
    }

    internal static bool HasRegistryHost(string repo)
    {
        var slashIdx = repo.IndexOf('/');
        if (slashIdx < 0)
        {
            return false;
        }

        var host = repo[..slashIdx];
        return host.Contains('.') || host.Contains(':');
    }

    internal static bool TryParseImageRef(string imageRef, out string ns, out string repo, out string tag)
    {
        ns = repo = tag = string.Empty;

        var colonIdx = imageRef.LastIndexOf(':');
        var imageNoTag = colonIdx > 0 ? imageRef[..colonIdx] : imageRef;
        tag = colonIdx > 0 ? imageRef[(colonIdx + 1)..] : "latest";

        var slashIdx = imageNoTag.IndexOf('/');

        if (slashIdx < 0)
        {
            ns = "library";
            repo = imageNoTag;
            return !string.IsNullOrWhiteSpace(repo);
        }

        var possibleHost = imageNoTag[..slashIdx];

        if (possibleHost.Contains('.') || possibleHost.Contains(':'))
        {
            return false;
        }

        ns = possibleHost;
        repo = imageNoTag[(slashIdx + 1)..];
        return !string.IsNullOrWhiteSpace(ns) && !string.IsNullOrWhiteSpace(repo);
    }

    /// <summary>Splits a tag into its leading version (<c>16.16</c>) and the variant after it (<c>-alpine</c>).</summary>
    private static (string Version, string Variant) SplitTag(string tag)
    {
        var version = TagVersionRegex().Match(tag).Value;
        return (version, tag[version.Length..]);
    }
}

internal sealed class DockerTagInfo
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>
    /// Manifest list (multi-arch index) digest — matches what <c>docker images</c> reports locally.
    /// </summary>
    [JsonPropertyName("digest")]
    public string? Digest { get; init; }

    [JsonPropertyName("images")]
    public DockerImageInfo[]? Images { get; init; }
}

internal sealed class DockerImageInfo
{
    [JsonPropertyName("architecture")]
    public string? Architecture { get; init; }

    [JsonPropertyName("os")]
    public string? Os { get; init; }

    [JsonPropertyName("digest")]
    public string? Digest { get; init; }
}

/// <summary>One page of a Docker Hub repository's tags.</summary>
internal sealed class DockerTagPage
{
    [JsonPropertyName("results")]
    public DockerTagInfo[]? Results { get; init; }
}

/// <summary>An anonymous registry token. Registries name the field <c>token</c> or <c>access_token</c>.</summary>
internal sealed class RegistryToken
{
    [JsonPropertyName("token")]
    public string? Token { get; init; }

    [JsonPropertyName("access_token")]
    public string? AccessToken { get; init; }
}

[JsonSerializable(typeof(DockerTagInfo))]
[JsonSerializable(typeof(DockerTagPage))]
[JsonSerializable(typeof(RegistryToken))]
internal sealed partial class DockerJsonContext : JsonSerializerContext;