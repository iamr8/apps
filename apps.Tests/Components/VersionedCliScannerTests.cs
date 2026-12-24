using System.Text.Json;

using apps.Components.VersionedCli;

using Microsoft.Extensions.Logging.Abstractions;

namespace apps.Tests.Components;

public class VersionedCliScannerTests
{
    private const string Home = "/Users/me";

    // Homebrew stores the verified index after a line with its signature.
    private const string SignatureLine = "{\"protected\":\"eyJhbGciOiJQUzUxMiJ9\",\"signature\":\"c2ln\"}\n";

    // Two channels of one tool, plus a cask that ships the same command but owns another folder.
    private const string Index = """
        {
          "formulae": {},
          "casks": {
            "claude-code": {
              "version": "2.1.345",
              "raw_artifacts": [
                [":binary", ["claude"]],
                [":zap", { ":trash": ["~/.cache/claude", "~/.local/share/claude"], ":rmdir": "~/.claude" }]
              ]
            },
            "claude-code@latest": {
              "version": "2.1.348",
              "raw_artifacts": [
                [":binary", ["claude"]],
                [":zap", { ":trash": ["~/.local/share/claude/"] }]
              ]
            },
            "other-claude": {
              "version": "9.9.9",
              "raw_artifacts": [
                [":binary", ["claude"]],
                [":zap", { ":trash": ["~/.local/share/other"] }]
              ]
            },
            "tool-with-build": {
              "version": "1.2.3,456",
              "raw_artifacts": [
                [":binary", ["bin/tool"]],
                [":uninstall", { ":delete": "~/.local/share/tool" }]
              ]
            },
            "renamed": {
              "version": "2.0.25",
              "raw_artifacts": [
                [":binary", ["agent-host-2.0.25-macos-aarch64"], { ":target": "grok" }],
                [":zap", { ":rmdir": "~/.grok" }]
              ]
            },
            "unversioned": {
              "version": "latest",
              "raw_artifacts": [
                [":binary", ["drift"]],
                [":zap", { ":trash": "~/.local/share/drift" }]
              ]
            }
          }
        }
        """;

    [Test]
    public async Task FindVersionedCommands_KeepsOnlyLinksIntoVersionsFolders()
    {
        // Breaks if a Homebrew Cellar link, a .NET tool store link, a non-version file name, a version outside a
        // versions folder or a plain file is taken, or if a later PATH folder overrides an earlier one.
        var root = Directory.CreateTempSubdirectory("apps-cli-").FullName;
        try
        {
            var bin = Directory.CreateDirectory(Path.Combine(root, "bin")).FullName;
            var later = Directory.CreateDirectory(Path.Combine(root, "later")).FullName;
            var claudeRoot = Path.Combine(root, "share", "claude");
            var claude = await CreateFile(Path.Combine(claudeRoot, "versions", "2.1.348"));
            File.CreateSymbolicLink(Path.Combine(bin, "claude"), claude);
            File.CreateSymbolicLink(Path.Combine(later, "claude"), await CreateFile(Path.Combine(root, "share", "old", "versions", "1.0.0")));
            File.CreateSymbolicLink(Path.Combine(bin, "brewtool"), await CreateFile(Path.Combine(root, "Cellar", "tool", "1.2.3", "bin", "tool")));
            File.CreateSymbolicLink(Path.Combine(bin, "pwsh"), await CreateFile(Path.Combine(root, ".store", "powershell", "7.7.1", "pwsh")));
            File.CreateSymbolicLink(Path.Combine(bin, "drift"), await CreateFile(Path.Combine(root, "share", "drift", "versions", "latest")));
            File.CreateSymbolicLink(Path.Combine(bin, "relay"), await CreateFile(Path.Combine(root, "share", "relay", "releases", "3.0.0")));
            await CreateFile(Path.Combine(bin, "plain"));

            var found = VersionedCliScanner.FindVersionedCommands([bin, later, Path.Combine(root, "missing")]);

            await Assert.That(found).IsEquivalentTo(new[] { new VersionedCommand("claude", "2.1.348", claudeRoot, claude) });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task FindVersionedCommands_ReadsTheCurrentLinkOfAScript()
    {
        // Breaks if a command that is a script is skipped although its data folder links to the active version,
        // or if a script without such a link is taken.
        var root = Directory.CreateTempSubdirectory("apps-cli-").FullName;
        try
        {
            var bin = Directory.CreateDirectory(Path.Combine(root, "bin")).FullName;
            var junieRoot = Path.Combine(root, "share", "junie");
            var version = Directory.CreateDirectory(Path.Combine(junieRoot, "versions", "1468.30")).FullName;
            Directory.CreateSymbolicLink(Path.Combine(junieRoot, "current"), version);
            await CreateFile(Path.Combine(bin, "junie"));
            await CreateFile(Path.Combine(bin, "script"));

            var found = VersionedCliScanner.FindVersionedCommands([bin]);

            await Assert.That(found).IsEquivalentTo(new[] { new VersionedCommand("junie", "1468.30", junieRoot, version) });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task FindVersionedCommands_ReadsTheVersionInTheFileName()
    {
        // Breaks if the version is not read from "<command>-<version>-macos-<cpu>", or if a link to a file
        // without a version, or to the file of another command, is taken.
        var root = Directory.CreateTempSubdirectory("apps-cli-").FullName;
        try
        {
            var bin = Directory.CreateDirectory(Path.Combine(root, "bin")).FullName;
            var downloads = Path.Combine(root, ".grok", "downloads");
            var grok = await CreateFile(Path.Combine(downloads, "grok-0.2.45-macos-aarch64"));
            File.CreateSymbolicLink(Path.Combine(bin, "grok"), grok);
            File.CreateSymbolicLink(Path.Combine(bin, "agent"), await CreateFile(Path.Combine(downloads, "grok-macos-aarch64")));
            File.CreateSymbolicLink(Path.Combine(bin, "other"), grok);

            var found = VersionedCliScanner.FindVersionedCommands([bin]);

            await Assert.That(found).IsEquivalentTo(new[] { new VersionedCommand("grok", "0.2.45", Path.Combine(root, ".grok"), grok) });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    [Arguments("claude", "/Users/me/.local/share/claude", "2.1.348")]
    [Arguments("tool", "/Users/me/.local/share/tool", "1.2.3")]
    [Arguments("grok", "/Users/me/.grok", "2.0.25")]
    [Arguments("claude", "/Users/me/.local/share/elsewhere", null)]
    [Arguments("gemini", "/Users/me/.local/share/claude", null)]
    [Arguments("drift", "/Users/me/.local/share/drift", null)]
    public async Task FindCaskVersion_MatchesCommandAndInstallFolder(string command, string installRoot, string? expected)
    {
        // Breaks if a cask is matched on the command name alone, the highest channel is not taken, a build
        // suffix is kept, or a cask whose version is "latest" is used.
        using var index = JsonDocument.Parse(Index);

        var version = VersionedCliScanner.FindCaskVersion(index, command, installRoot, Home);

        await Assert.That(version).IsEqualTo(expected);
    }

    [Test]
    [Arguments(true, "packages.arm64_golden_gate.jws.json.payload")]
    [Arguments(false, "packages.golden_gate.jws.json.payload")]
    public async Task FindBrewIndex_PicksIndexForThisArchitecture(bool arm64, string expected)
    {
        // Breaks if an Apple silicon Mac reads the Intel index (or the other way round), whose cask versions can differ.
        var api = Directory.CreateTempSubdirectory("apps-brew-").FullName;
        try
        {
            var dir = Directory.CreateDirectory(Path.Combine(api, "internal")).FullName;
            await File.WriteAllTextAsync(Path.Combine(dir, "packages.golden_gate.jws.json.payload"), "{}");
            await File.WriteAllTextAsync(Path.Combine(dir, "packages.arm64_golden_gate.jws.json.payload"), "{}");
            await File.WriteAllTextAsync(Path.Combine(dir, "packages.arm64_golden_gate.jws.json"), "{}");

            await Assert.That(VersionedCliScanner.FindBrewIndex(api, arm64)).IsEqualTo(Path.Combine(dir, expected));
            await Assert.That(VersionedCliScanner.FindBrewIndex(Path.Combine(api, "missing"), arm64)).IsNull();
        }
        finally
        {
            Directory.Delete(api, recursive: true);
        }
    }

    [Test]
    public async Task CheckAsync_SetsLatestFromIndex()
    {
        var root = Directory.CreateTempSubdirectory("apps-cli-").FullName;
        try
        {
            var indexPath = Path.Combine(root, "index.json");
            await File.WriteAllTextAsync(indexPath, SignatureLine + Index.Replace("~/.local/share/claude", Path.Combine(root, "claude")));
            var scanner = new VersionedCliScanner(NullLogger<VersionedCliScanner>.Instance) { BrewIndexPath = indexPath };
            var record = Record(scanner, "claude", Path.Combine(root, "claude"));

            var results = await Check(scanner, record);

            await Assert.That(results).IsEquivalentTo(new[] { (record, false) });
            await Assert.That(record.App.LatestVersion).IsEqualTo("2.1.348");
            await Assert.That(record.CheckFailed).IsFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CheckAsync_NoIndexOrNoMatchingCask_MarksUnchecked(bool indexExists)
    {
        // Breaks if a tool nothing could check looks up to date.
        var root = Directory.CreateTempSubdirectory("apps-cli-").FullName;
        try
        {
            var indexPath = Path.Combine(root, "index.json");
            if (indexExists)
            {
                await File.WriteAllTextAsync(indexPath, SignatureLine + Index);
            }

            var scanner = new VersionedCliScanner(NullLogger<VersionedCliScanner>.Instance) { BrewIndexPath = indexPath };
            var record = Record(scanner, "claude", Path.Combine(root, "unknown"));

            var results = await Check(scanner, record);

            await Assert.That(results).IsEquivalentTo(new[] { (record, false) });
            await Assert.That(record.App.LatestVersion).IsNull();
            await Assert.That(record.CheckFailed).IsTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task ScanAsync_YieldsDevToolWithInstalledVersion()
    {
        var root = Directory.CreateTempSubdirectory("apps-cli-").FullName;
        try
        {
            var bin = Directory.CreateDirectory(Path.Combine(root, "bin")).FullName;
            var claudeRoot = Path.Combine(root, "share", "claude");
            File.CreateSymbolicLink(Path.Combine(bin, "claude"), await CreateFile(Path.Combine(claudeRoot, "versions", "2.1.348")));
            var scanner = new VersionedCliScanner(NullLogger<VersionedCliScanner>.Instance) { PathDirectories = [bin] };

            var apps = new List<DiscoveredApp>();
            await foreach (var app in scanner.ScanAsync())
            {
                apps.Add(app);
            }

            await Assert.That(apps.Count).IsEqualTo(1);
            await Assert.That(apps[0].Name).IsEqualTo("claude");
            await Assert.That(apps[0].InstalledVersion).IsEqualTo("2.1.348");
            await Assert.That(apps[0].Kind).IsEqualTo(AppKind.DevTool);
            await Assert.That(apps[0].UpdateInfo).IsEqualTo(claudeRoot);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static AppRecord Record(VersionedCliScanner scanner, string name, string installRoot) =>
        new(new DiscoveredApp(scanner, name, new AppIdentifier(scanner.Name, scanner.DisplayName), AppKind.DevTool)
        {
            InstalledVersion = "2.1.300",
            UpdateInfo = installRoot,
            Attribute = AppAttribute.DevTool,
        });

    private static async Task<List<(AppRecord App, bool Error)>> Check(VersionedCliScanner scanner, params AppRecord[] records)
    {
        var results = new List<(AppRecord App, bool Error)>();
        await foreach (var item in scanner.CheckAsync(records))
        {
            results.Add(item);
        }

        return results;
    }

    private static async Task<string> CreateFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "#!/bin/sh");
        return path;
    }
}
