using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

using apps.Components.MacOs;

using Microsoft.Extensions.Logging;

namespace apps.Components.VersionedCli;

/// <summary>
/// Discovers command-line tools that install each version into its own folder and link the
/// active one onto <c>PATH</c> (<c>~/.local/bin/claude</c> → <c>~/.local/share/claude/versions/2.1.348</c>),
/// or that keep the version in a <c>current</c> link or in the file name.
/// The latest version comes from the Homebrew cask that ships the same command.
/// </summary>
/// <remarks>
/// The installed version is read from the folder or file name, so the tool is never run. A cask counts only when
/// it ships the command and lists the install folder among the paths it removes: a command name alone is
/// shared by many casks (<c>code</c> belongs to several editors).
/// </remarks>
public sealed partial class VersionedCliScanner(ILogger<VersionedCliScanner> logger) : IScanner
{
    public string Name => "VersionedCli";

    /// <inheritdoc/>
    public string DisplayName => "CLI";

    /// <inheritdoc/>
    public string ProgressLabel => "CLI Tools";

    /// <inheritdoc/>
    public string ProgressItemNoun => "tool";

    public OS SupportedOS => OS.MacOS;

    public AppKind Kind => AppKind.DevTool;

    /// <summary>The folders searched for commands. Settable in tests; defaults to <c>PATH</c>.</summary>
    internal string[] PathDirectories { get; init; } =
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(':', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The Homebrew package index to read. Settable in tests; defaults to Homebrew's local copy.</summary>
    internal string? BrewIndexPath { get; init; }

    public bool IsAvailable() => true;

    public async IAsyncEnumerable<DiscoveredApp> ScanAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var command in FindVersionedCommands(PathDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new DiscoveredApp(this, command.Name, new AppIdentifier(Name, DisplayName), AppKind.DevTool)
            {
                InstalledVersion = command.Version,
                Path = command.Target,
                UpdateInfo = command.InstallRoot,
                Attribute = AppAttribute.DevTool,
            };
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    public async IAsyncEnumerable<(AppRecord App, bool Error)> CheckAsync(AppRecord[] apps, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var index = await LoadIndexAsync(BrewIndexPath, logger, cancellationToken).ConfigureAwait(false);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        foreach (var record in apps)
        {
            var latest = index is null || record.App.UpdateInfo is not { } installRoot
                ? null
                : FindCaskVersion(index, record.App.Name, installRoot, home);

            record.App.LatestVersion = latest;
            record.CheckFailed = latest is null;
            yield return (record, false);
        }
    }

    /// <summary>
    /// Reads Homebrew's package index from <paramref name="indexPath"/>, or from Homebrew's local copy when
    /// it is <see langword="null"/>. Returns <see langword="null"/> when there is no readable index.
    /// </summary>
    internal static async Task<JsonDocument?> LoadIndexAsync(
        string? indexPath,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var path = indexPath
                   ?? FindBrewIndex(MacApplicationsScanner.ResolveBrewApiCacheDir(), RuntimeInformation.OSArchitecture == Architecture.Arm64);
        if (path is null || !File.Exists(path))
        {
            logger.LogDebug("No Homebrew package index found, CLI tools stay unchecked");
            return null;
        }

        try
        {
            // The file holds a line with Homebrew's signature, then the index it verified.
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            var newline = Array.IndexOf(bytes, (byte)'\n');
            return JsonDocument.Parse(bytes.AsMemory(newline + 1));
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Cannot read the Homebrew package index at {Path}", path);
            return null;
        }
    }

    /// <summary>
    /// Returns every command in <paramref name="directories"/> whose install layout names its version.
    /// The first folder wins when a name repeats, as on <c>PATH</c>.
    /// </summary>
    internal static IReadOnlyList<VersionedCommand> FindVersionedCommands(IEnumerable<string> directories)
    {
        var found = new List<VersionedCommand>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var directory in directories)
        {
            string[] entries;
            try
            {
                entries = Directory.Exists(directory) ? Directory.GetFileSystemEntries(directory) : [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                // An earlier folder's command shadows this one, whatever its layout.
                var name = Path.GetFileName(entry);
                if (!seen.Add(name))
                {
                    continue;
                }

                // A script that starts the active version is not a link. Its data folder has the link instead.
                var target = ResolveLink(entry) ?? ResolveLink(Path.Join(Path.GetDirectoryName(directory), "share", name, "current"));
                if (target is not null && ReadVersion(name, target) is { } command)
                {
                    found.Add(command);
                }
            }
        }

        return found;
    }

    /// <summary>
    /// Returns the highest version among the casks that ship <paramref name="command"/> and list
    /// <paramref name="installRoot"/> among the paths they remove, or <see langword="null"/> when none does.
    /// </summary>
    internal static string? FindCaskVersion(JsonDocument index, string command, string installRoot, string home)
    {
        if (!index.RootElement.TryGetProperty("casks", out var casks) || casks.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var root = Path.TrimEndingDirectorySeparator(installRoot);
        string? best = null;
        foreach (var cask in casks.EnumerateObject())
        {
            if (!cask.Value.TryGetProperty("version", out var versionElement)
                || versionElement.ValueKind != JsonValueKind.String
                || versionElement.GetString()!.Split(',')[0] is not { Length: > 0 } version
                || !char.IsAsciiDigit(version[0])
                || !cask.Value.TryGetProperty("raw_artifacts", out var artifacts)
                || artifacts.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            bool ships = false, owns = false;
            foreach (var artifact in artifacts.EnumerateArray())
            {
                if (artifact.ValueKind != JsonValueKind.Array || artifact.GetArrayLength() < 2)
                {
                    continue;
                }

                switch (artifact[0].GetString())
                {
                    case ":binary":
                        // The options after the file can rename the command: { ":target": "grok" }.
                        ships |= artifact.EnumerateArray().Skip(1).SelectMany(Strings).Any(binary => Path.GetFileName(binary) == command);
                        break;
                    case ":zap" or ":uninstall":
                        owns |= Strings(artifact[1]).Any(path => ExpandHome(path, home) == root);
                        break;
                }
            }

            if (ships && owns && (best is null || VersionComparer.IsNewer(best, version)))
            {
                best = version;
            }
        }

        return best;
    }

    /// <summary>
    /// Returns Homebrew's local package index for this architecture under <paramref name="brewApiDir"/>,
    /// or <see langword="null"/> when there is none (an older Homebrew keeps no such index).
    /// </summary>
    internal static string? FindBrewIndex(string brewApiDir, bool arm64)
    {
        var directory = Path.Join(brewApiDir, "internal");
        if (!Directory.Exists(directory))
        {
            return null;
        }

        return Directory.GetFiles(directory, "packages.*.jws.json.payload")
            .Order(StringComparer.Ordinal)
            .FirstOrDefault(file => Path.GetFileName(file).StartsWith("packages.arm64_", StringComparison.Ordinal) == arm64);
    }

    /// <summary>
    /// Reads the version from <c>versions/1.2.3</c>, or from a file named <c>tool-1.2.3-macos-aarch64</c>.
    /// </summary>
    private static VersionedCommand? ReadVersion(string name, string target)
    {
        var fileName = Path.GetFileName(target);
        if (Path.GetDirectoryName(target) is not { } folder || Path.GetDirectoryName(folder) is not { } installRoot)
        {
            return null;
        }

        if (Path.GetFileName(folder) == "versions")
        {
            return VersionName().IsMatch(fileName) ? new VersionedCommand(name, fileName, installRoot, target) : null;
        }

        var match = VersionedFileName().Match(fileName);
        return match.Success && match.Groups["name"].Value == name
            ? new VersionedCommand(name, match.Groups["version"].Value, installRoot, target)
            : null;
    }

    private static string? ResolveLink(string path)
    {
        try
        {
            return new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ExpandHome(string path, string home)
    {
        var expanded = path.StartsWith("~/", StringComparison.Ordinal) ? Path.Join(home, path[2..]) : path;
        return Path.TrimEndingDirectorySeparator(expanded);
    }

    private static IEnumerable<string> Strings(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                yield return element.GetString()!;
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray().SelectMany(Strings))
                {
                    yield return item;
                }

                break;
            case JsonValueKind.Object:
                foreach (var item in element.EnumerateObject().SelectMany(p => Strings(p.Value)))
                {
                    yield return item;
                }

                break;
        }
    }

    [GeneratedRegex(@"^\d+(\.\d+)+([-+][0-9A-Za-z.-]+)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex VersionName();

    [GeneratedRegex(@"^(?<name>.+?)-(?<version>\d+(\.\d+)+)-(macos|darwin)-[0-9a-z_]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex VersionedFileName();
}

/// <summary>A command linked to a versioned install: its name, installed version, the tool's own folder, and the link target.</summary>
internal readonly record struct VersionedCommand(string Name, string Version, string InstallRoot, string Target);
