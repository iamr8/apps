using System.Net;

using apps.Components;
using apps.Components.GitHubCli;
using apps.Tests.Fakes;

using Microsoft.Extensions.Logging.Abstractions;

namespace apps.Tests.Components;

/// <summary>Covers <see cref="GitHubCliExtensionScanner"/>: extension manifests on disk and their GitHub releases.</summary>
public sealed class GitHubCliExtensionScannerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("apps-gh-").FullName;
    private readonly StubHttpMessageHandler _http = new();

    [Test]
    public async Task ScanAsync_ReadsTheManifestAndSkipsExtensionsWithoutOne()
    {
        // An extension without a manifest is a git clone: it has no release version.
        AddExtension("gh-stack", "v0.3.0");
        Directory.CreateDirectory(Path.Combine(_root, "gh-script"));

        var found = await ScanAsync(Scanner());

        await Assert.That(found.Select(a => (a.Name, a.InstalledVersion))).IsEquivalentTo([("gh-stack", (string?)"0.3.0")]);
    }

    [Test]
    public async Task CheckAsync_ReadsTheLatestRelease()
    {
        AddExtension("gh-stack", "v0.3.0");
        _http.WithJson("/repos/github/gh-stack/releases/latest", """{ "tag_name": "v0.4.0" }""");
        IScanner scanner = Scanner();

        var (record, error) = (await CheckAsync(scanner)).Single();

        await Assert.That(error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo("0.4.0");
        await Assert.That(record.HasUpdate).IsTrue();
        await Assert.That(scanner.GetCacheKey(record)).IsEqualTo("github/gh-stack");
    }

    [Test]
    public async Task CheckAsync_OtherHost_IsUncheckedAndNotSentToGitHub()
    {
        AddExtension("gh-internal", "v1.0.0", host: "github.company.test");

        var (record, error) = (await CheckAsync(Scanner())).Single();

        await Assert.That(error).IsFalse();
        await Assert.That(record.CheckFailed).IsTrue();
        await Assert.That(_http.Requests).IsEmpty();
    }

    [Test]
    public async Task CheckAsync_MissingReleaseIsUnchecked_ServerFailureIsAnError()
    {
        AddExtension("gh-gone", "v1.0.0");
        AddExtension("gh-down", "v1.0.0");
        _http.WithStatus("/repos/github/gh-down/releases/latest", HttpStatusCode.InternalServerError);

        var results = await CheckAsync(Scanner());

        await Assert.That(results.Select(r => (r.App.App.Name, r.Error, r.App.CheckFailed)))
            .IsEquivalentTo([("gh-gone", false, true), ("gh-down", true, false)]);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private GitHubCliExtensionScanner Scanner() =>
        new(new StubHttpClientFactory(_http), NullLogger<GitHubCliExtensionScanner>.Instance) { ExtensionsPath = _root };

    private void AddExtension(string name, string tag, string host = "github.com")
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        File.WriteAllText(Path.Combine(folder, "manifest.yml"), $"owner: github\nname: {name}\nhost: {host}\ntag: {tag}\nispinned: false\npath: {folder}/{name}\n");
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
