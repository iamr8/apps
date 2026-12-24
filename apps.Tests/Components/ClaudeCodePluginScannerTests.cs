using System.Net;

using apps.Components;
using apps.Components.ClaudeCode;
using apps.Tests.Fakes;

using Microsoft.Extensions.Logging.Abstractions;

namespace apps.Tests.Components;

/// <summary>Covers <see cref="ClaudeCodePluginScanner"/>: installed plugins on disk and their marketplaces on GitHub.</summary>
public sealed class ClaudeCodePluginScannerTests : IDisposable
{
    private const string MarketplacePath = "/acme/market/HEAD/.claude-plugin/marketplace.json";

    private readonly string _root = Directory.CreateTempSubdirectory("apps-claude-").FullName;
    private readonly StubHttpMessageHandler _http = new();

    [Test]
    public async Task ScanAsync_ListsEachPluginOnceWithItsOldestVersion()
    {
        // Breaks if a plugin installed in two projects gives two rows, or hides the copy that needs an update.
        Install("""{ "tool@market": [{ "version": "1.10.0" }, { "version": "1.9.0" }], "other@market": [{ "version": "2.0.0" }] }""");

        var found = await ScanAsync(Scanner());

        await Assert.That(found.Select(a => (a.Name, a.InstalledVersion)))
            .IsEquivalentTo([("tool@market", (string?)"1.9.0"), ("other@market", "2.0.0")]);
    }

    [Test]
    [Arguments("\"./plugins/tool\"", "/acme/market/HEAD/plugins/tool/.claude-plugin/plugin.json")]
    [Arguments("\"./\"", "/acme/market/HEAD/.claude-plugin/plugin.json")]
    [Arguments("""{ "source": "github", "repo": "acme/tool" }""", "/acme/tool/HEAD/.claude-plugin/plugin.json")]
    [Arguments("""{ "source": "github", "repo": "acme/tool", "ref": "stable" }""", "/acme/tool/stable/.claude-plugin/plugin.json")]
    [Arguments("""{ "source": "url", "url": "https://github.com/acme/tool.git", "sha": "d1f1cb9" }""", "/acme/tool/d1f1cb9/.claude-plugin/plugin.json")]
    [Arguments("""{ "source": "git-subdir", "url": "https://github.com/acme/mono.git", "path": "plugins/tool", "ref": "main", "sha": "abc123" }""", "/acme/mono/abc123/plugins/tool/.claude-plugin/plugin.json")]
    public async Task CheckAsync_ReadsTheVersionTheMarketplacePointsTo(string source, string manifestPath)
    {
        Install("""{ "tool@market": [{ "version": "1.0.0" }] }""");
        _http.WithJson(MarketplacePath, $$"""{ "plugins": [{ "name": "tool", "source": {{source}} }] }""");
        _http.WithJson(manifestPath, """{ "name": "tool", "version": "1.2.0" }""");

        var (record, error) = (await CheckAsync(Scanner())).Single();

        await Assert.That(error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo("1.2.0");
    }

    [Test]
    public async Task CheckAsync_WithoutPluginManifest_UsesTheMarketplaceVersion()
    {
        Install("""{ "tool@market": [{ "version": "1.0.0" }] }""");
        _http.WithJson(MarketplacePath, """{ "plugins": [{ "name": "tool", "version": "1.1.0", "source": "./plugins/tool" }] }""");

        await Assert.That((await CheckAsync(Scanner())).Single().App.App.LatestVersion).IsEqualTo("1.1.0");
    }

    [Test]
    [Arguments("""{ "source": "url", "url": "https://git.company.test/acme/tool.git" }""")]
    [Arguments("""{ "source": "npm", "package": "tool" }""")]
    public async Task CheckAsync_PluginOutsideGitHub_IsUnchecked(string source)
    {
        Install("""{ "tool@market": [{ "version": "1.0.0" }] }""");
        _http.WithJson(MarketplacePath, $$"""{ "plugins": [{ "name": "tool", "source": {{source}} }] }""");

        var (record, error) = (await CheckAsync(Scanner())).Single();

        await Assert.That(error).IsFalse();
        await Assert.That(record.CheckFailed).IsTrue();
        await Assert.That(_http.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task CheckAsync_LocalMarketplace_IsLabeledAndSendsNothing()
    {
        Install("""{ "rider@local": [{ "version": "263.1" }] }""");

        var (record, error) = (await CheckAsync(Scanner())).Single();

        await Assert.That(error).IsFalse();
        await Assert.That(record.CheckFailed).IsFalse();
        await Assert.That(record.NoSourceReason).IsEqualTo("local marketplace");
        await Assert.That(_http.Requests).IsEmpty();
    }

    [Test]
    public async Task CheckAsync_FailedMarketplace_DoesNotStopTheOthers()
    {
        Install("""{ "tool@market": [{ "version": "1.0.0" }], "extra@second": [{ "version": "1.0.0" }] }""");
        _http.WithStatus(MarketplacePath, HttpStatusCode.InternalServerError);
        _http.WithJson("/acme/second/HEAD/.claude-plugin/marketplace.json", """{ "plugins": [{ "name": "extra", "version": "3.0.0", "source": "./extra" }] }""");

        var results = await CheckAsync(Scanner());

        await Assert.That(results.Select(r => (r.App.App.Name, r.App.App.LatestVersion, r.Error)))
            .IsEquivalentTo([("tool@market", (string?)null, true), ("extra@second", "3.0.0", false)]);
    }

    [Test]
    public async Task ClassifyResult_InstalledCommitHash_IsUnchecked()
    {
        // Breaks if a plugin without a version, which Claude Code records as a commit hash, is compared as text.
        Install("""{ "tool@market": [{ "version": "e30768372b41" }] }""");
        _http.WithJson(MarketplacePath, """{ "plugins": [{ "name": "tool", "version": "1.1.0", "source": "./plugins/tool" }] }""");

        var (record, _) = (await CheckAsync(Scanner())).Single();

        await Assert.That(record.CheckFailed).IsTrue();
        await Assert.That(record.HasUpdate).IsFalse();
    }

    [Test]
    public async Task ScanAsync_UnreadableList_ReturnsNothing()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "installed_plugins.json"), "not json");

        await Assert.That(await ScanAsync(Scanner())).IsEmpty();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private ClaudeCodePluginScanner Scanner() =>
        new(new StubHttpClientFactory(_http), NullLogger<ClaudeCodePluginScanner>.Instance) { PluginsPath = _root };

    private void Install(string plugins)
    {
        File.WriteAllText(Path.Combine(_root, "installed_plugins.json"), $$"""{ "version": 2, "plugins": {{plugins}} }""");
        File.WriteAllText(Path.Combine(_root, "known_marketplaces.json"), """
            {
              "market": { "source": { "source": "github", "repo": "acme/market" } },
              "second": { "source": { "source": "github", "repo": "acme/second" } },
              "local": { "source": { "source": "directory", "path": "/Users/me/market" } }
            }
            """);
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
