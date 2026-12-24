using apps.Components;
using apps.Components.StandaloneCli;
using apps.Tests.Fakes;

using Microsoft.Extensions.Logging.Abstractions;

using static apps.Tests.Components.PluginScans;

namespace apps.Tests.Components;

/// <summary>Covers <see cref="StandaloneCliScanner"/>: commands no other scanner lists, matched to Homebrew formulae by name.</summary>
#pragma warning disable CA1416 // The scanner and its tests run on macOS only.
public sealed class StandaloneCliScannerTests : IDisposable
{
    private const string Commands = """
        bash-snippets:transfer todo
        git-lfs:git-lfs
        llama.cpp:llama llama-server
        powershell:pwsh
        todoman:todo
        uv:uv uvx
        """;

    private const string Index = """
        {"signature":"c2ln"}
        {
          "formulae": {
            "git-lfs": { "stable_version": "3.8.1" },
            "llama.cpp": { "stable_version": "1.2.0" },
            "uv": { "stable_version": "0.14.0" }
          }
        }
        """;

    internal const UnixFileMode Executable =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    private static readonly byte[] MachO = [0xCF, 0xFA, 0xED, 0xFE];

    private readonly string _root = Directory.CreateTempSubdirectory("apps-standalone-").FullName;
    private readonly FakeProcessRunner _runner = new();

    public StandaloneCliScannerTests()
    {
        File.WriteAllText(Path.Join(_root, "executables.txt"), Commands);
        File.WriteAllText(Path.Join(_root, "index.json"), Index);
    }

    [Test]
    [Arguments("git-lfs", "git-lfs/3.4.1 (GitHub; darwin arm64; go 1.20.10)\n", "", "3.4.1", "git-lfs")]
    [Arguments("pwsh", "PowerShell 7.6.1\n", "", "7.6.1", "powershell")]
    [Arguments("llama", "", "version: 1.1.0-dev (build 12970)\n", "1.1.0", "llama.cpp")]
    public async Task ScanAsync_NameInOneFormula_AsksTheToolForItsVersion(
        string command,
        string output,
        string error,
        string version,
        string formula)
    {
        // Breaks if a match needs a list of known tools, or if the row does not say what it is compared with.
        var path = AddTool("bin", command);
        _runner.WithSuccess(path, "--version", output, error);

        var tool = (await ScanAsync(Scanner())).Single();

        await Assert.That((tool.Name, tool.InstalledVersion, tool.Path)).IsEqualTo((command, version, path));
        await Assert.That(tool.Description).IsEqualTo($"Compared with Homebrew formula {formula}");
        await Assert.That(_runner.LastTimeout).IsEqualTo(TimeSpan.FromSeconds(5));
    }

    [Test]
    [Arguments("unknown-tool")]
    [Arguments("todo")]
    public async Task CheckAsync_NameInNoFormulaOrInSeveral_IsListedButNeverRun(string command)
    {
        // Breaks if a tool nobody knows is run or hidden, or if a name that two formulae share is compared with one of them.
        AddTool("bin", command);

        var record = (await CheckAsync(Scanner())).Single().App;

        await Assert.That((record.App.Name, record.App.LatestVersion, record.NoSourceReason)).IsEqualTo((command, null, "no update source"));
        await Assert.That(_runner.Invocations).IsEmpty();
    }

    [Test]
    [Arguments(false, Executable)]
    [Arguments(true, Executable | UnixFileMode.SetUser)]
    [Arguments(true, Executable | UnixFileMode.SetGroup)]
    public async Task CheckAsync_ScriptOrPrivilegedProgram_IsListedButNeverRun(bool compiled, UnixFileMode mode)
    {
        // Breaks if a script, or a program that runs with another user's rights, is started because its name matches.
        File.SetUnixFileMode(AddTool("bin", "uv", compiled ? MachO : "#!/bin/sh"u8.ToArray()), mode);

        var record = (await CheckAsync(Scanner())).Single().App;

        await Assert.That(record.NoSourceReason).IsEqualTo("no update source");
        await Assert.That(_runner.Invocations).IsEmpty();
    }

    [Test]
    [Arguments("Cellar/uv/0.14.0/bin")]
    [Arguments("Caskroom/uv/0.14.0")]
    [Arguments("lib/node_modules/uv/bin")]
    [Arguments("Uv.app/Contents/MacOS")]
    [Arguments("share/dotnet")]
    [Arguments(".dotnet/tools")]
    [Arguments("go/bin")]
    [Arguments("share/uv/versions/0.14.0")]
    public async Task ScanAsync_CommandAnotherScannerLists_IsSkipped(string folder)
    {
        // Breaks if a tool that already has a row appears twice.
        // The versioned layout links to the version itself, which can be a folder's name or a file's.
        var target = folder.Contains("/versions/", StringComparison.Ordinal)
            ? AddTool(Path.GetDirectoryName(folder)!, Path.GetFileName(folder))
            : AddTool(folder, "uv");
        Directory.CreateDirectory(Path.Join(_root, "bin"));
        File.CreateSymbolicLink(Path.Join(_root, "bin", "uv"), target);

        await Assert.That(await ScanAsync(Scanner())).IsEmpty();
        await Assert.That(_runner.Invocations).IsEmpty();
    }

    [Test]
    public async Task ScanAsync_SystemFolders_AreSkipped()
    {
        // Breaks if macOS's own commands are listed: git, less and rsync also have a formula.
        var scanner = new StandaloneCliScanner(_runner, NullLogger<StandaloneCliScanner>.Instance)
        {
            PathDirectories = ["/usr/bin", "/bin", "/usr/sbin/", "/sbin"],
            BrewCommandsPath = Path.Join(_root, "executables.txt"),
        };

        await Assert.That(await ScanAsync(scanner)).IsEmpty();
    }

    [Test]
    public async Task ScanAsync_NameInTwoFolders_UsesTheOneThatPathStarts()
    {
        // Breaks if a copy that never runs is reported instead of the one in use.
        var first = AddTool("bin", "uv");
        AddTool("later", "uv");
        _runner.WithSuccess(first, "--version", "uv 0.9.28");

        await Assert.That((await ScanAsync(Scanner())).Single().Path).IsEqualTo(first);
    }

    [Test]
    public async Task ScanAsync_FilesThatAreNotCommands_AreSkipped()
    {
        File.SetUnixFileMode(AddTool("bin", "notes.txt"), UnixFileMode.UserRead);
        AddTool("bin", ".hidden");
        Directory.CreateDirectory(Path.Join(_root, "bin", "folder"));
        File.CreateSymbolicLink(Path.Join(_root, "bin", "broken"), Path.Join(_root, "gone"));

        await Assert.That(await ScanAsync(Scanner())).IsEmpty();
    }

    [Test]
    [Arguments("uvx", "uv", "uv")]
    [Arguments("llama-server", "llama", "llama")]
    public async Task ScanAsync_CommandsOfOneFormula_ShareOneRow(string one, string other, string expected)
    {
        // Breaks if one tool with several commands is listed, and run, once for each command.
        AddTool("bin", one);
        AddTool("bin", other);
        _runner.WithSuccess(Path.Join(_root, "bin", expected), "--version", "1.0.0");

        await Assert.That((await ScanAsync(Scanner())).Select(a => a.Name)).IsEquivalentTo([expected]);
        await Assert.That(_runner.Invocations.Count).IsEqualTo(1);
    }

    [Test]
    public async Task CheckAsync_ReadsTheLatestVersionOfTheFormula()
    {
        _runner.WithSuccess(AddTool("bin", "git-lfs"), "--version", "git-lfs/3.4.1").WithSuccess(AddTool("bin", "llama"), "--version", "version: 1.1.0-dev");

        var results = await CheckAsync(Scanner());

        await Assert.That(results.Select(r => (r.App.App.Name, r.App.App.LatestVersion, r.App.CheckFailed, r.App.NoSourceReason)))
            .IsEquivalentTo([("git-lfs", (string?)"3.8.1", false, (string?)null), ("llama", "1.2.0", false, null)]);
    }

    [Test]
    public async Task CheckAsync_MatchedToolWithUnreadableVersion_IsUnchecked()
    {
        // Breaks if the tool is hidden, or if it looks up to date or without a source.
        _runner.WithFailure(AddTool("bin", "uv"), "--version", "dyld: needs macOS 14.0");

        var (record, error) = (await CheckAsync(Scanner())).Single();

        await Assert.That((error, record.CheckFailed, record.NoSourceReason, record.App.LatestVersion)).IsEqualTo((false, true, null, null));
    }

    [Test]
    public async Task CheckAsync_WithoutHomebrewIndex_LeavesTheToolUnchecked()
    {
        File.Delete(Path.Join(_root, "index.json"));
        _runner.WithSuccess(AddTool("bin", "uv"), "--version", "uv 0.9.28");

        var (record, error) = (await CheckAsync(Scanner())).Single();

        await Assert.That(error).IsFalse();
        await Assert.That(record.CheckFailed).IsTrue();
    }

    [Test]
    public async Task CheckAsync_WithoutHomebrewCommandList_StillListsTheTool()
    {
        File.Delete(Path.Join(_root, "executables.txt"));
        AddTool("bin", "uv");

        await Assert.That((await CheckAsync(Scanner())).Single().App.NoSourceReason).IsEqualTo("no update source");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private IScanner Scanner() => new StandaloneCliScanner(_runner, NullLogger<StandaloneCliScanner>.Instance)
    {
        PathDirectories = [Path.Join(_root, "missing"), Path.Join(_root, "bin"), Path.Join(_root, "later")],
        BrewCommandsPath = Path.Join(_root, "executables.txt"),
        BrewIndexPath = Path.Join(_root, "index.json"),
    };

    private string AddTool(string folder, string name, byte[]? content = null)
    {
        var path = Path.Join(Directory.CreateDirectory(Path.Join(_root, folder)).FullName, name);
        File.WriteAllBytes(path, content ?? MachO);
        File.SetUnixFileMode(path, Executable);
        return path;
    }
}
