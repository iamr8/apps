using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

using apps.Components.VersionedCli;

using Microsoft.Extensions.Logging;

namespace apps.Components.StandaloneCli;

/// <summary>
/// Discovers known command-line tools that were installed without Homebrew, such as from the vendor's own
/// installer. The latest version comes from the Homebrew formula or cask of the same tool.
/// </summary>
/// <remarks>
/// These tools leave no version on disk, so each one is asked with <c>--version</c>. Only the tools listed
/// here are run: running any file on <c>PATH</c> is not safe, and a command name alone does not prove which
/// product it is.
/// </remarks>
public sealed partial class StandaloneCliScanner(IProcessRunner runner, ILogger<StandaloneCliScanner> logger) : IScanner
{
    private static readonly KnownTool[] KnownTools =
    [
        new("uv", "formulae", "uv"),
        new("pwsh", "formulae", "powershell"),
        new("nmap", "formulae", "nmap"),
        new("inso", "casks", "inso"),
        new("agy", "casks", "antigravity-cli"),
    ];

    public string Name => "StandaloneCli";

    /// <inheritdoc/>
    public string DisplayName => "CLI";

    /// <inheritdoc/>
    public string ProgressLabel => "Standalone Tools";

    /// <inheritdoc/>
    public string ProgressItemNoun => "tool";

    public OS SupportedOS => OS.MacOS;

    public AppKind Kind => AppKind.DevTool;

    /// <summary>The folders searched for commands. Settable in tests; defaults to <c>PATH</c>.</summary>
    internal string[] PathDirectories { get; init; } =
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(':', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The Homebrew package index to read. Settable in tests; defaults to Homebrew's local copy.</summary>
    internal string? BrewIndexPath { get; init; }

    public bool IsAvailable() => KnownTools.Any(tool => FindTool(tool.Command) is not null);

    /// <inheritdoc/>
    public async IAsyncEnumerable<DiscoveredApp> ScanAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var tools = await Task.WhenAll(KnownTools.Select(tool => ReadToolAsync(tool, cancellationToken))).ConfigureAwait(false);
        foreach (var tool in tools.OfType<DiscoveredApp>())
        {
            yield return tool;
        }
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<(AppRecord App, bool Error)> CheckAsync(AppRecord[] apps, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var index = await VersionedCliScanner.LoadIndexAsync(BrewIndexPath, logger, cancellationToken).ConfigureAwait(false);
        foreach (var record in apps)
        {
            record.App.LatestVersion = index is null ? null : FindLatest(index, KnownTools.First(tool => tool.Command == record.App.Name));
            record.CheckFailed = record.App.LatestVersion is null;
            yield return (record, false);
        }
    }

    private async Task<DiscoveredApp?> ReadToolAsync(KnownTool tool, CancellationToken cancellationToken)
    {
        if (FindTool(tool.Command) is not { } path)
        {
            return null;
        }

        var result = await runner.RunAsync(path, "--version", cancellationToken).ConfigureAwait(false);
        var match = VersionNumber().Match(result.StandardOutput);
        if (!result.Success || !match.Success)
        {
            logger.LogWarning("Cannot read the version of {Path}: exit code {ExitCode}", path, result.ExitCode);
            return null;
        }

        return new DiscoveredApp(this, tool.Command, new AppIdentifier(Name, DisplayName), AppKind.DevTool)
        {
            InstalledVersion = match.Value,
            Path = path,
            Attribute = AppAttribute.DevTool,
        };
    }

    /// <summary>
    /// Returns the command that <c>PATH</c> resolves to, or <see langword="null"/> when there is none or it
    /// belongs to Homebrew, whose packages the macOS scanner already lists.
    /// </summary>
    private string? FindTool(string command)
    {
        var path = PathDirectories.Select(directory => Path.Combine(directory, command)).FirstOrDefault(File.Exists);
        if (path is null)
        {
            return null;
        }

        var target = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        return target.Contains("/Cellar/", StringComparison.Ordinal) || target.Contains("/Caskroom/", StringComparison.Ordinal) ? null : path;
    }

    private static string? FindLatest(JsonDocument index, KnownTool tool)
    {
        if (!index.RootElement.TryGetProperty(tool.IndexSection, out var packages)
            || !packages.TryGetProperty(tool.Token, out var package)
            || !package.TryGetProperty(tool.IndexSection == "casks" ? "version" : "stable_version", out var version))
        {
            return null;
        }

        // A cask version can carry a build id after a comma.
        return version.GetString()?.Split(',')[0];
    }

    [GeneratedRegex(@"\d+(\.\d+)+", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex VersionNumber();

    /// <summary>A command, and the section and token of its package in Homebrew's index.</summary>
    private sealed record KnownTool(string Command, string IndexSection, string Token);
}
