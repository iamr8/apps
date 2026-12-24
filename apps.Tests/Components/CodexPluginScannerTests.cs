using apps.Components.AgentPlugins;
using apps.Tests.Fakes;

using Microsoft.Extensions.Logging.Abstractions;

using static apps.Tests.Components.PluginScans;

namespace apps.Tests.Components;

/// <summary>Covers <see cref="CodexPluginScanner"/>: the plugins in <c>config.toml</c> and their marketplaces.</summary>
public sealed class CodexPluginScannerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("apps-codex-").FullName;
    private readonly StubHttpMessageHandler _http = new();

    [Test]
    public async Task ScanAsync_ListsConfiguredPluginsWithTheVersionCodexLoads()
    {
        // Breaks if a cached folder that is not installed gives a row, or if the "latest" link or an older folder
        // is taken for the installed version.
        Configure("""
            [plugins."tool@market"]
            enabled = false

            [plugins."tool@market".mcp_servers.extra]
            enabled = true

            [plugins."draft@market"]
            enabled = true

            [plugins."removed@market"]
            enabled = true
            """);
        Cache("market/tool/1.9.0");
        Cache("market/tool/1.10.0");
        Directory.CreateSymbolicLink(Path.Join(_root, "plugins/cache/market/tool/latest"), Path.Join(_root, "plugins/cache/market/tool/1.9.0"));
        Cache("market/draft/1.0.0");
        Cache("market/draft/local");
        Cache("market/not-installed/1.0.0");

        var found = await ScanAsync(Scanner());

        await Assert.That(found.Select(a => (a.Name, a.InstalledVersion)))
            .IsEquivalentTo([("tool@market", (string?)"1.10.0"), ("draft@market", "local")]);
    }

    [Test]
    public async Task CheckAsync_PrefersTheManifestMadeForCodex()
    {
        // Postman ships 1.5.0 for Codex and 2.5.0 for Claude Code in one folder. Breaks if the wrong one is read.
        Configure("""[plugins."tool@market"]""");
        Cache("market/tool/1.0.0");
        _http.WithJson("/acme/market/HEAD/.claude-plugin/marketplace.json", """{ "plugins": [{ "name": "tool", "source": "./plugins/tool" }] }""");
        _http.WithJson("/acme/market/HEAD/plugins/tool/.codex-plugin/plugin.json", """{ "version": "1.5.0" }""");
        _http.WithJson("/acme/market/HEAD/plugins/tool/.claude-plugin/plugin.json", """{ "version": "2.5.0" }""");

        var (record, error) = (await CheckAsync(Scanner())).Single();

        await Assert.That(error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo("1.5.0");
    }

    [Test]
    public async Task CheckAsync_ReadsTheMarketplaceMadeForCodex()
    {
        Configure("""[plugins."tool@market"]""");
        Cache("market/tool/1.0.0");
        _http.WithJson("/acme/market/HEAD/.agents/plugins/marketplace.json", """{ "plugins": [{ "name": "tool", "source": { "source": "local", "path": "./codex/tool" } }] }""");
        _http.WithJson("/acme/market/HEAD/.claude-plugin/marketplace.json", """{ "plugins": [{ "name": "tool", "version": "9.0.0", "source": "./plugins/tool" }] }""");
        _http.WithJson("/acme/market/HEAD/codex/tool/.claude-plugin/plugin.json", """{ "version": "1.2.0" }""");

        await Assert.That((await CheckAsync(Scanner())).Single().App.App.LatestVersion).IsEqualTo("1.2.0");
    }

    [Test]
    public async Task CheckAsync_LocalCloneOfAGitHubMarketplace_IsCheckedOnGitHub()
    {
        Configure("""[plugins."tool@clone"]""");
        Cache("clone/tool/1.0.0");
        Directory.CreateDirectory(Path.Join(_root, "clone", ".git"));
        await File.WriteAllTextAsync(Path.Join(_root, "clone", ".git", "config"), """
            [remote "fork"]
            	url = https://github.com/someone/fork.git
            [remote "origin"]
            	url = https://github.com/acme/market.git
            	fetch = +refs/heads/*:refs/remotes/origin/*
            """);
        _http.WithJson("/acme/market/HEAD/.claude-plugin/marketplace.json", """{ "plugins": [{ "name": "tool", "version": "1.1.0", "source": "./tool" }] }""");

        await Assert.That((await CheckAsync(Scanner())).Single().App.App.LatestVersion).IsEqualTo("1.1.0");
    }

    [Test]
    [Arguments("folder", "local marketplace", false)]
    [Arguments("openai-curated", "local marketplace", false)]
    [Arguments("private", null, true)]
    [Arguments("unknown", null, true)]
    public async Task CheckAsync_MarketplaceOutsideGitHub_SendsNothing(string marketplace, string? reason, bool isUnchecked)
    {
        Configure($"""[plugins."tool@{marketplace}"]""");
        Cache($"{marketplace}/tool/1.0.0");

        var (record, error) = (await CheckAsync(Scanner())).Single();

        await Assert.That(error).IsFalse();
        await Assert.That(record.NoSourceReason).IsEqualTo(reason);
        await Assert.That(record.CheckFailed).IsEqualTo(isUnchecked);
        await Assert.That(_http.Requests).IsEmpty();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private CodexPluginScanner Scanner() =>
        new(new StubHttpClientFactory(_http), NullLogger<CodexPluginScanner>.Instance) { CodexPath = _root };

    private void Cache(string path) => Directory.CreateDirectory(Path.Join(_root, "plugins", "cache", path));

    private void Configure(string plugins) => File.WriteAllText(Path.Join(_root, "config.toml"), $"""
        model = "some-model"

        [marketplaces.market]
        source_type = "git"
        source = "https://github.com/acme/market.git"

        [marketplaces."clone"]
        source_type = "local"
        source = "{_root}/clone"

        [marketplaces.folder]
        source = "{_root}/folder"
        source_type = "local"

        [marketplaces.private]
        source_type = "git"
        source = "https://git.company.test/acme/market.git"

        {plugins}
        """);
}
