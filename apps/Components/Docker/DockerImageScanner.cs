using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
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

    private const int MaxRegistryCandidates = 3;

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
            var platformDigest = tagInfo?.Images?
                .FirstOrDefault(img =>
                    string.Equals(img.Os, "linux", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(img.Architecture, PreferredArch, StringComparison.OrdinalIgnoreCase))
                ?.Digest;
            if (record.App.LatestVersion is not null
                && await IsSameImageForThisPlatformAsync(record, platformDigest, cancellationToken).ConfigureAwait(false))
            {
                record.App.LatestVersion = null;
            }

            if (record.App.LatestVersion is not null)
            {
                await LabelLatestTagAsync(
                    client,
                    record,
                    $"{ns}/{repo}",
                    tag,
                    remoteDigest,
                    cancellationToken).ConfigureAwait(false);
                await LabelInstalledVersionAsync(
                    record,
                    tag,
                    candidate => FetchHubTagDigestAsync(client, $"{ns}/{repo}", candidate, cancellationToken),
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

            string? token = null;
            var response = await HeadManifestAsync(client, manifestUri, token, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized
                && BuildTokenUri(response.Headers.WwwAuthenticate.FirstOrDefault(h => h.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))?.Parameter, path) is { } tokenUri
                && await FetchAnonymousTokenAsync(client, tokenUri, cancellationToken).ConfigureAwait(false) is { } anonymousToken)
            {
                token = anonymousToken;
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
                    if (record.App.LatestVersion is not null
                        && await IsSameImageForThisPlatformAsync(
                            record,
                            await FetchPlatformDigestAsync(client, manifestUri, token, cancellationToken).ConfigureAwait(false),
                            cancellationToken).ConfigureAwait(false))
                    {
                        record.App.LatestVersion = null;
                    }

                    if (record.App.LatestVersion is not null)
                    {
                        await LabelRegistryTagAsync(
                            client,
                            record,
                            $"https://{host}/v2/{path}",
                            tag,
                            token,
                            remoteDigest,
                            cancellationToken).ConfigureAwait(false);
                        await LabelInstalledVersionAsync(
                            record,
                            tag,
                            candidate => FetchRegistryTagDigestAsync(client, new Uri($"https://{host}/v2/{path}/manifests/{candidate}"), token, cancellationToken),
                            cancellationToken).ConfigureAwait(false);
                    }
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

    /// <summary>
    /// Labels a moving tag with the version the local image holds, such as <c>latest (8.10.1)</c>. Takes the
    /// version from the image's <c>*_VERSION</c> environment variables or its OCI version label, and shows it
    /// only when the registry tag of that version still has the local digest.
    /// </summary>
    /// <remarks>
    /// The image metadata alone is not proof: a base image can pass on its own version variable or label.
    /// The label is only for display, so a failure here does not fail the check.
    /// </remarks>
    private async Task LabelInstalledVersionAsync(
        AppRecord record,
        string tag,
        Func<string, Task<string?>> fetchTagDigest,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await runner
                .RunAsync(_executablePath!, $"image inspect {record.App.UpdateInfo} --format \"{{{{json .Config}}}}\"", cancellationToken)
                .ConfigureAwait(false);
            if (!result.Success)
            {
                return;
            }

            var config = JsonSerializer.Deserialize(result.StandardOutput, DockerJsonContext.Default.DockerImageConfig);
            foreach (var candidate in InstalledVersionCandidates(tag, config?.Env ?? [], config?.Labels).Take(MaxRegistryCandidates))
            {
                if (string.Equals(await fetchTagDigest(candidate).ConfigureAwait(false), record.App.Digest, StringComparison.Ordinal))
                {
                    record.App.InstalledVersionLabel = $"{tag} ({candidate})";
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed to find the installed version of {Image}", record.App.UpdateInfo);
        }
    }

    private static async Task<string?> FetchHubTagDigestAsync(HttpClient client, string repoPath, string tag, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync($"/v2/repositories/{repoPath}/tags/{tag}", cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var info = await response.Content.ReadFromJsonAsync(DockerJsonContext.Default.DockerTagInfo, cancellationToken).ConfigureAwait(false);
        return info?.Digest;
    }

    private static async Task<string?> FetchRegistryTagDigestAsync(HttpClient client, Uri manifestUri, string? token, CancellationToken cancellationToken)
    {
        using var response = await HeadManifestAsync(client, manifestUri, token, cancellationToken).ConfigureAwait(false);
        return response.IsSuccessStatusCode && response.Headers.TryGetValues("Docker-Content-Digest", out var digests)
            ? digests.FirstOrDefault()
            : null;
    }

    /// <summary>
    /// Returns <see langword="true"/> when the local image for this CPU is the same as the remote one,
    /// even though the multi-arch index digest changed.
    /// </summary>
    /// <remarks>
    /// A registry can push a new index (for example with new attestations) around unchanged images, which
    /// would show as an update. Docker's classic image store keeps only the index digest, so it reads no
    /// platform digest and the index comparison stands.
    /// </remarks>
    private async Task<bool> IsSameImageForThisPlatformAsync(AppRecord record, string? remotePlatformDigest, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(remotePlatformDigest))
        {
            return false;
        }

        var result = await runner
            .RunAsync(_executablePath!, $"image inspect --platform linux/{PreferredArch} {record.App.UpdateInfo} --format {{{{.Descriptor.Digest}}}}", cancellationToken)
            .ConfigureAwait(false);
        return result.Success && string.Equals(result.StandardOutput.Trim(), remotePlatformDigest, StringComparison.Ordinal);
    }

    /// <summary>
    /// Reads the multi-arch index behind <paramref name="manifestUri"/> and returns the digest of the Linux
    /// image for this CPU, or <see langword="null"/> when the tag has no index or the request fails.
    /// </summary>
    private async Task<string?> FetchPlatformDigestAsync(HttpClient client, Uri manifestUri, string? token, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, manifestUri);
            foreach (var mediaType in ManifestMediaTypes)
            {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
            }

            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var index = await response.Content
                .ReadFromJsonAsync(DockerJsonContext.Default.OciIndex, cancellationToken)
                .ConfigureAwait(false);
            return index?.Manifests?
                .FirstOrDefault(m =>
                    string.Equals(m.Platform?.Os, "linux", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(m.Platform?.Architecture, PreferredArch, StringComparison.OrdinalIgnoreCase))
                ?.Digest;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed to read the image index at {Uri}", manifestUri);
            return null;
        }
    }

    /// <summary>
    /// Labels the new digest with the newest more specific tag of the same variant that has it, such as
    /// <c>8.0.34</c> for <c>8.0</c>. Reads the registry's tag list, then compares the digests of the
    /// first <see cref="MaxRegistryCandidates"/> candidates. Keeps the digest when none matches.
    /// </summary>
    /// <remarks>
    /// The tag list has names only, so each candidate costs one HEAD request. The label is only for display,
    /// so a failure here does not fail the check.
    /// </remarks>
    private async Task LabelRegistryTagAsync(
        HttpClient client,
        AppRecord record,
        string repoUri,
        string tag,
        string? token,
        string remoteDigest,
        CancellationToken cancellationToken)
    {
        try
        {
            // Registries page the list (GitHub's at 100 tags) unless asked for more.
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"{repoUri}/tags/list?n=10000"));
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("Registry answered {Status} for the tags of {Repo}", (int)response.StatusCode, repoUri);
                return;
            }

            var list = await response.Content
                .ReadFromJsonAsync(DockerJsonContext.Default.RegistryTagList, cancellationToken)
                .ConfigureAwait(false);
            foreach (var candidate in RankCandidateTags(tag, list?.Tags ?? []).Take(MaxRegistryCandidates))
            {
                using var head = await HeadManifestAsync(client, new Uri($"{repoUri}/manifests/{candidate}"), token, cancellationToken).ConfigureAwait(false);
                if (head.IsSuccessStatusCode
                    && head.Headers.TryGetValues("Docker-Content-Digest", out var digests)
                    && string.Equals(digests.FirstOrDefault(), remoteDigest, StringComparison.Ordinal))
                {
                    record.App.LatestVersionLabel = candidate;
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed to read the tags of {Repo}", repoUri);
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
        var tags = matchingTags.ToArray();
        return RankCandidateTags(currentTag, tags).FirstOrDefault()
            ?? tags.Where(t => t != currentTag).MaxBy(t => t.Length);
    }

    /// <summary>
    /// Returns the tags that are a more specific version of the same variant as <paramref name="currentTag"/>,
    /// newest version first: <c>8.0</c> → <c>8.0.34</c>, <c>16-alpine</c> → <c>16.10-alpine</c>,
    /// <c>latest</c> → <c>1.2.0</c>. Other variants and pre-releases (<c>1.2.0-rc2</c>) are left out.
    /// </summary>
    internal static string[] RankCandidateTags(string currentTag, IEnumerable<string> tags)
    {
        var (version, variant) = SplitCurrentTag(currentTag);

        var candidates = new List<(string Tag, long[] Version)>();
        foreach (var tag in tags)
        {
            var (tagVersion, tagVariant) = SplitTag(tag);
            if (tagVersion.Length == 0
                || tagVariant != variant
                || (version.Length > 0 && !tagVersion.StartsWith(version + ".", StringComparison.Ordinal)))
            {
                continue;
            }

            candidates.Add((tag, ParseVersionParts(tagVersion)));
        }

        candidates.Sort((a, b) => CompareVersionParts(b.Version, a.Version));
        return candidates.Select(c => c.Tag).ToArray();
    }

    /// <summary>
    /// Builds the tags the local image may also have, from its <c>*_VERSION</c> environment variables and its
    /// <c>org.opencontainers.image.version</c> label: <c>REDIS_VERSION=8.10.1</c> gives <c>8.10.1</c> for
    /// <c>latest</c>, and <c>PG_VERSION=16.11</c> gives <c>16.11-alpine</c> for <c>16-alpine</c>. Keeps only
    /// more specific versions of the same variant, in the order found.
    /// </summary>
    internal static string[] InstalledVersionCandidates(string currentTag, IEnumerable<string> env, IReadOnlyDictionary<string, string>? labels)
    {
        var variant = SplitCurrentTag(currentTag).Variant;
        var values = env
            .Select(e => e.Split('=', 2))
            .Where(kv => kv.Length == 2 && kv[0].EndsWith("_VERSION", StringComparison.Ordinal))
            .Select(kv => kv[1]);
        if (labels is not null && labels.TryGetValue("org.opencontainers.image.version", out var label))
        {
            values = values.Append(label);
        }

        var candidates = values
            .Select(v => TagVersionRegex().Match(v).Value)
            .Where(v => v.Length > 0)
            .Select(v => v + variant)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var allowed = RankCandidateTags(currentTag, candidates).ToHashSet(StringComparer.Ordinal);
        return candidates.Where(allowed.Contains).ToArray();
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

    private static long[] ParseVersionParts(string version) =>
        version.Split('.').Select(p => long.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : long.MaxValue).ToArray();

    /// <summary>Compares versions part by part; when one is a prefix of the other, the longer one is newer.</summary>
    private static int CompareVersionParts(long[] a, long[] b)
    {
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            if (a[i] != b[i])
            {
                return a[i].CompareTo(b[i]);
            }
        }

        return a.Length.CompareTo(b.Length);
    }

    /// <summary>
    /// Splits the tag being checked like <see cref="SplitTag"/>. A tag with no version is a variant of its own
    /// (<c>alpine</c> → <c>-alpine</c>), except <c>latest</c>, which matches plain version tags.
    /// </summary>
    private static (string Version, string Variant) SplitCurrentTag(string tag)
    {
        var (version, variant) = SplitTag(tag);
        return version.Length > 0 ? (version, variant) : ("", tag == "latest" ? "" : "-" + tag);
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

/// <summary>The part of a local image's config that names its version.</summary>
internal sealed class DockerImageConfig
{
    [JsonPropertyName("Env")]
    public string[]? Env { get; init; }

    [JsonPropertyName("Labels")]
    public Dictionary<string, string>? Labels { get; init; }
}

/// <summary>An OCI image index (multi-arch manifest list): one image manifest per platform.</summary>
internal sealed class OciIndex
{
    [JsonPropertyName("manifests")]
    public OciDescriptor[]? Manifests { get; init; }
}

internal sealed class OciDescriptor
{
    [JsonPropertyName("digest")]
    public string? Digest { get; init; }

    [JsonPropertyName("platform")]
    public OciPlatform? Platform { get; init; }
}

internal sealed class OciPlatform
{
    [JsonPropertyName("os")]
    public string? Os { get; init; }

    [JsonPropertyName("architecture")]
    public string? Architecture { get; init; }
}

/// <summary>A registry's tag list for one repository.</summary>
internal sealed class RegistryTagList
{
    [JsonPropertyName("tags")]
    public string[]? Tags { get; init; }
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
[JsonSerializable(typeof(RegistryTagList))]
[JsonSerializable(typeof(OciIndex))]
[JsonSerializable(typeof(DockerImageConfig))]
[JsonSerializable(typeof(RegistryToken))]
internal sealed partial class DockerJsonContext : JsonSerializerContext;