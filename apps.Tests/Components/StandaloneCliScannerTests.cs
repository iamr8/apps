using apps.Components;
using apps.Components.StandaloneCli;
using apps.Tests.Fakes;

using Microsoft.Extensions.Logging.Abstractions;

namespace apps.Tests.Components;

/// <summary>Covers <see cref="StandaloneCliScanner"/>: known tools installed outside Homebrew, checked against Homebrew's index.</summary>
public sealed class StandaloneCliScannerTests : IDisposable
{
    private const string Index = """
        {"signature":"c2ln"}
        {
          "formulae": { "uv": { "stable_version": "0.14.0" }, "nmap": { "stable_version": "7.993" } },
          "casks": { "antigravity-cli": { "version": "1.6.4,4620199824064512" } }
        }
        """;

    private readonly string _root = Directory.CreateTempSubdirectory("apps-standalone-").FullName;
    private readonly FakeProcessRunner _runner = new();

    [Test]
    [Arguments("uv", "uv 0.9.28 (0e1351e40 2026-01-29)\n", "0.9.28")]
    [Arguments("nmap", "Nmap version 7.95 ( https://nmap.org )\nPlatform: x86_64-apple-darwin21.6.0\n", "7.95")]
    [Arguments("pwsh", "PowerShell 7.6.1\n", "7.6.1")]
    [Arguments("inso", "12.4.0\n", "12.4.0")]
    [Arguments("agy", "1.0.16\n", "1.0.16")]
    public async Task ScanAsync_ReadsTheVersionOfEachKnownTool(string command, string output, string expected)
    {
        var path = AddTool("bin", command);
        _runner.WithSuccess(path, "--version", output);

        var found = await ScanAsync(Scanner());

        await Assert.That(found.Select(a => (a.Name, a.InstalledVersion, a.Path))).IsEquivalentTo([(command, (string?)expected, (string?)path)]);
    }

    [Test]
    public async Task ScanAsync_NeverRunsAnUnknownTool()
    {
        // Breaks if any file on PATH is run to ask for its version.
        AddTool("bin", "unknown-tool");

        await Assert.That(await ScanAsync(Scanner())).IsEmpty();
        await Assert.That(_runner.Invocations).IsEmpty();
    }

    [Test]
    [Arguments("Cellar")]
    [Arguments("Caskroom")]
    public async Task ScanAsync_SkipsAToolFromHomebrew(string store)
    {
        // Breaks if a tool that the Homebrew scan already lists appears twice.
        var target = AddTool(Path.Combine(store, "uv", "0.14.0", "bin"), "uv");
        Directory.CreateDirectory(Path.Combine(_root, "bin"));
        File.CreateSymbolicLink(Path.Combine(_root, "bin", "uv"), target);

        await Assert.That(await ScanAsync(Scanner())).IsEmpty();
        await Assert.That(_runner.Invocations).IsEmpty();
    }

    [Test]
    public async Task ScanAsync_ToolThatFails_DoesNotStopTheOthers()
    {
        _runner.WithFailure(AddTool("bin", "uv"), "--version", "crashed").WithSuccess(AddTool("bin", "nmap"), "--version", "Nmap version 7.95");

        await Assert.That((await ScanAsync(Scanner())).Select(a => a.Name)).IsEquivalentTo(["nmap"]);
    }

    [Test]
    public async Task CheckAsync_ReadsFormulaAndCaskVersionsFromTheIndex()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "index.json"), Index);
        _runner.WithSuccess(AddTool("bin", "uv"), "--version", "uv 0.9.28").WithSuccess(AddTool("bin", "agy"), "--version", "1.0.16");

        var results = await CheckAsync(Scanner());

        await Assert.That(results.Select(r => (r.App.App.Name, r.App.App.LatestVersion, r.App.CheckFailed)))
            .IsEquivalentTo([("uv", (string?)"0.14.0", false), ("agy", "1.6.4", false)]);
    }

    [Test]
    public async Task CheckAsync_WithoutHomebrewIndex_LeavesTheToolUnchecked()
    {
        _runner.WithSuccess(AddTool("bin", "uv"), "--version", "uv 0.9.28");

        var (record, error) = (await CheckAsync(Scanner())).Single();

        await Assert.That(error).IsFalse();
        await Assert.That(record.CheckFailed).IsTrue();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private IScanner Scanner() => new StandaloneCliScanner(_runner, NullLogger<StandaloneCliScanner>.Instance)
    {
        PathDirectories = [Path.Combine(_root, "missing"), Path.Combine(_root, "bin")],
        BrewIndexPath = Path.Combine(_root, "index.json"),
    };

    private string AddTool(string folder, string name)
    {
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, folder)).FullName, name);
        File.WriteAllText(path, string.Empty);
        return path;
    }

    private static async Task<List<DiscoveredApp>> ScanAsync(IScanner scanner)
    {
        var found = new List<DiscoveredApp>();
        await foreach (var app in scanner.ScanAsync())
        {
            found.Add(app);
        }

        return found;
    }

    private static async Task<List<(AppRecord App, bool Error)>> CheckAsync(IScanner scanner)
    {
        var records = (await ScanAsync(scanner)).Select(a => new AppRecord(a)).ToArray();
        var results = new List<(AppRecord App, bool Error)>();
        await foreach (var result in scanner.CheckAsync(records))
        {
            scanner.ClassifyResult(result.App, result.Error);
            results.Add(result);
        }

        return results;
    }
}
