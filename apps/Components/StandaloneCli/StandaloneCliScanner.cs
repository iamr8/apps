using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

using apps.Components.MacOs;
using apps.Components.VersionedCli;

using Microsoft.Extensions.Logging;

namespace apps.Components.StandaloneCli;

/// <summary>
/// Discovers the commands on <c>PATH</c> that no package manager or other scanner covers, such as a tool from
/// the vendor's own installer. The latest version comes from the Homebrew formula that ships the same command.
/// </summary>
/// <remarks>
/// These tools leave no version on disk, so a tool is asked with <c>--version</c>. Only a compiled program whose
/// name is in exactly one formula is run: running any file on <c>PATH</c> is not safe. The others are listed
/// without an update source. A name does not prove the product, so each row names the formula.
/// </remarks>
public sealed partial class StandaloneCliScanner(IProcessRunner runner, ILogger<StandaloneCliScanner> logger) : IScanner
{
    private static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(5);

    private static readonly string[] SystemFolders =
        ["/usr/bin", "/bin", "/usr/sbin", "/sbin", "/System", "/Library/Developer", "/Library/Apple"];

    /// <summary>Install folders of package managers, app bundles, and tools that another scanner lists.</summary>
    private static readonly string[] CoveredFolders =
    [
        "/Cellar/", "/Caskroom/", "/opt/homebrew/", "/usr/local/opt/", "/usr/local/Homebrew/", "/opt/local/", "/node_modules/",
        ".app/", "/Python.framework/", "/uv/python/", "/share/dotnet/", "/.dotnet/tools/", "/go/bin/"
    ];

    /// <summary>This tool, and Node.js, which the Node scanner lists from any folder.</summary>
    private static readonly string[] CoveredCommands = ["apps", "node"];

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

    /// <summary>Homebrew's list of the commands in each formula. Settable in tests; defaults to Homebrew's local copy.</summary>
    internal string BrewCommandsPath { get; init; } =
        Path.Join(MacApplicationsScanner.ResolveBrewApiCacheDir(), "internal", "executables.txt");

    /// <summary>The Homebrew package index to read. Settable in tests; defaults to Homebrew's local copy.</summary>
    internal string? BrewIndexPath { get; init; }

    public bool IsAvailable() => true;

    /// <inheritdoc/>
    public async IAsyncEnumerable<DiscoveredApp> ScanAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var commands = FindCommands();
        if (commands.Count == 0)
        {
            yield break;
        }

        var formulae = await LoadFormulaeAsync(cancellationToken).ConfigureAwait(false);
        var tools = commands
            .Select(command => command with { Formula = command.CanRun ? formulae.GetValueOrDefault(command.Name) : null })
            .GroupBy(command => command.Formula ?? command.Path, StringComparer.Ordinal)
            .Select(group => group.FirstOrDefault(command => command.Name == command.Formula) ?? group.First());

        foreach (var tool in await Task.WhenAll(tools.Select(tool => ReadToolAsync(tool, cancellationToken))).ConfigureAwait(false))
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
            if (record.App.UpdateInfo is { } formula)
            {
                record.App.LatestVersion = index is null || record.App.InstalledVersion is null ? null : FindLatest(index, formula);
                record.CheckFailed = record.App.LatestVersion is null;
            }

            yield return (record, false);
        }
    }

    /// <inheritdoc/>
    public void ClassifyResult(AppRecord record, bool error)
    {
        if (record.App.UpdateInfo is null)
        {
            record.NoSourceReason = "no update source";
        }
    }

    private async Task<DiscoveredApp> ReadToolAsync(Command command, CancellationToken cancellationToken)
    {
        return new DiscoveredApp(this, command.Name, new AppIdentifier(Name, DisplayName), AppKind.DevTool)
        {
            InstalledVersion = command.Formula is null ? null : await ReadVersionAsync(command.Path, cancellationToken).ConfigureAwait(false),
            Path = command.Path,
            Description = command.Formula is null ? null : $"Compared with Homebrew formula {command.Formula}",
            UpdateInfo = command.Formula,
            Attribute = AppAttribute.DevTool,
        };
    }

    private async Task<string?> ReadVersionAsync(string path, CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync(path, "--version", VersionTimeout, cancellationToken).ConfigureAwait(false);
        var match = VersionNumber().Match(result.StandardOutput);
        if (!match.Success)
        {
            match = VersionNumber().Match(result.StandardError);
        }

        if (!result.Success || !match.Success)
        {
            logger.LogWarning("Cannot read the version of {Path}: exit code {ExitCode}", path, result.ExitCode);
            return null;
        }

        return match.Value;
    }

    /// <summary>
    /// Returns the commands in <see cref="PathDirectories"/> that neither macOS nor <see cref="CoveredFolders"/> holds.
    /// The first folder wins when a name repeats, as on <c>PATH</c>.
    /// </summary>
    private List<Command> FindCommands()
    {
        var directories = PathDirectories.Where(directory => !IsSystemFolder(directory)).ToArray();
        var covered = VersionedCliScanner.FindVersionedCommands(directories)
            .Select(command => command.Name)
            .Concat(CoveredCommands)
            .ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var found = new List<Command>();

        foreach (var directory in directories)
        {
            try
            {
                var paths = Directory.Exists(directory) ? Directory.GetFileSystemEntries(directory) : [];
                foreach (var path in paths.Order(StringComparer.Ordinal))
                {
                    var name = Path.GetFileName(path);
                    if (!name.StartsWith('.') && seen.Add(name) && !covered.Contains(name) && ReadCommand(name, path) is { } command)
                    {
                        found.Add(command);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Cannot list {Directory}", directory);
            }
        }

        return found;
    }

    private async Task<Dictionary<string, string?>> LoadFormulaeAsync(CancellationToken cancellationToken)
    {
        var formulae = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (!File.Exists(BrewCommandsPath))
        {
            logger.LogDebug("No Homebrew command list at {Path}, standalone tools have no update source", BrewCommandsPath);
            return formulae;
        }

        // Each line is "formula:command command". A command in several formulae names none of them.
        await foreach (var line in File.ReadLinesAsync(BrewCommandsPath, cancellationToken).ConfigureAwait(false))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            foreach (var command in line[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                formulae[command] = formulae.ContainsKey(command) ? null : line[..colon];
            }
        }

        return formulae;
    }

    private static bool IsSystemFolder(string directory)
        => SystemFolders.Any(folder => $"{directory}/".StartsWith($"{folder}/", StringComparison.Ordinal));

    /// <summary>Returns the command at <paramref name="path"/>, or <see langword="null"/> when it is not a command or is covered.</summary>
    private static Command? ReadCommand(string name, string path)
    {
        try
        {
            var target = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
            if (!File.Exists(target) || CoveredFolders.Any(folder => target.Contains(folder, StringComparison.Ordinal)))
            {
                return null;
            }

#pragma warning disable CA1416 // The scanner runs on macOS only.
            var mode = File.GetUnixFileMode(target);
#pragma warning restore CA1416
            if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
            {
                return null;
            }

            // A program with one of these flags runs with the rights of its owner, not of the user.
            var privileged = (mode & (UnixFileMode.SetUser | UnixFileMode.SetGroup)) != 0;
            return new Command(name, path, CanRun: !privileged && IsCompiled(target), Formula: null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Tells whether a file is a Mach-O program, for one processor type or for several.</summary>
    private static bool IsCompiled(string path)
    {
        Span<byte> magic = stackalloc byte[4];
        using var file = File.OpenRead(path);
        return file.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false) == magic.Length
               && (magic.SequenceEqual<byte>([0xCF, 0xFA, 0xED, 0xFE]) || magic.SequenceEqual<byte>([0xCA, 0xFE, 0xBA, 0xBE]));
    }

    private static string? FindLatest(JsonDocument index, string formula)
        => index.RootElement.TryGetProperty("formulae", out var formulae)
           && formulae.TryGetProperty(formula, out var package)
           && package.TryGetProperty("stable_version", out var version)
            ? version.GetString()
            : null;

    [GeneratedRegex(@"\d+(\.\d+)+", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex VersionNumber();

    /// <summary>A command, whether it is safe to run, and the only Homebrew formula that ships its name.</summary>
    private sealed record Command(
        string Name,
        string Path,
        bool CanRun,
        string? Formula);
}
