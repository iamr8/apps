using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Threading.Channels;

using Microsoft.Extensions.Logging;

namespace apps.Components.GitHubCli;

/// <summary>
/// Discovers GitHub CLI extensions installed from a release (<c>gh extension install</c>) and checks each
/// one against the latest release of its repository.
/// </summary>
/// <remarks>An extension without a <c>manifest.yml</c> is a git clone of a script. It has no release version, so it is left out.</remarks>
public sealed class GitHubCliExtensionScanner(IHttpClientFactory httpClientFactory, ILogger<GitHubCliExtensionScanner> logger) : IScanner
{
    public string Name => "GitHubCli";

    /// <inheritdoc/>
    public string DisplayName => "GitHub CLI";

    /// <inheritdoc/>
    public string ProgressLabel => "GitHub CLI Extensions";

    /// <inheritdoc/>
    public string ProgressItemNoun => "extension";

    public OS SupportedOS => OS.MacOS;

    public AppKind Kind => AppKind.Extension;

    /// <summary>The folder that holds one folder per extension. Settable in tests.</summary>
    internal string ExtensionsPath { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "gh", "extensions");

    public bool IsAvailable() => Directory.Exists(ExtensionsPath);

    /// <inheritdoc/>
    public async IAsyncEnumerable<DiscoveredApp> ScanAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var folder in Directory.GetDirectories(ExtensionsPath))
        {
            var manifest = await YamlReader.ReadAsync(Path.Combine(folder, "manifest.yml"), cancellationToken).ConfigureAwait(false);
            if (manifest?.GetString("owner") is not { } owner || manifest.GetString("name") is not { } name || manifest.GetString("tag") is not { } tag)
            {
                continue;
            }

            yield return new DiscoveredApp(this, name, new AppIdentifier(Name, DisplayName, "Extension"), AppKind.Extension)
            {
                InstalledVersion = tag.TrimStart('v'),
                Path = folder,
                Attribute = AppAttribute.DevTool,
                UpdateInfo = manifest.GetString("host") == "github.com" ? $"{owner}/{name}" : null,
            };
        }
    }

    /// <inheritdoc/>
    public string? GetCacheKey(AppRecord record) => record.App.UpdateInfo;

    /// <inheritdoc/>
    public void ClassifyResult(AppRecord record, bool error) => record.CheckFailed = !error && record.App.LatestVersion is null;

    /// <inheritdoc/>
    public IAsyncEnumerable<(AppRecord App, bool Error)> CheckAsync(AppRecord[] apps, CancellationToken cancellationToken = default) =>
        apps.WhenAll<AppRecord, (AppRecord App, bool Error)>(CheckExtensionAsync, cancellationToken);

    private async Task CheckExtensionAsync(
        AppRecord record,
        ChannelWriter<(AppRecord App, bool Error)> writer,
        CancellationToken cancellationToken)
    {
        var error = false;
        try
        {
            // An extension from a company's own GitHub server is not sent to github.com.
            if (record.App.UpdateInfo is { } repository)
            {
                record.App.LatestVersion = await FetchLatestAsync(repository, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Release check failed for the GitHub CLI extension {Repository}", record.App.UpdateInfo);
            error = true;
        }

        await writer.WriteAsync((record, error), cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> FetchLatestAsync(string repository, CancellationToken cancellationToken)
    {
        using var client = httpClientFactory.CreateClient("github-api");
        using var response = await client.GetAsync($"/repos/{repository}/releases/latest", cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var release = await response.Content.ReadFromJsonAsync(GitHubCliJsonContext.Default.GitHubCliRelease, cancellationToken).ConfigureAwait(false);
        return release?.TagName?.TrimStart('v');
    }
}

/// <summary>The part of a GitHub release that names its version.</summary>
internal sealed class GitHubCliRelease
{
    [JsonPropertyName("tag_name")]
    public string? TagName { get; init; }
}

[JsonSerializable(typeof(GitHubCliRelease))]
internal sealed partial class GitHubCliJsonContext : JsonSerializerContext;
