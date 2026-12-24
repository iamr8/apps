using apps.Components.AgentPlugins;
using apps.Tests.Fakes;

using Microsoft.Extensions.Logging.Abstractions;

using static apps.Tests.Components.PluginScans;

namespace apps.Tests.Components;

/// <summary>Covers <see cref="CopilotPluginScanner"/>: the installed plugin folders and their marketplaces.</summary>
public sealed class CopilotPluginScannerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("apps-copilot-").FullName;
    private readonly StubHttpMessageHandler _http = new();

    [Test]
    public async Task CheckAsync_ReadsBothVersionsFromTheManifestCopilotUses()
    {
        // Breaks if the installed or the latest version comes from another agent's manifest.
        await InstallAsync("market/tool/.github/plugin/plugin.json", "1.0.0");
        await InstallAsync("market/tool/.claude-plugin/plugin.json", "3.0.0");
        _http.WithJson("/acme/market/HEAD/.github/plugin/marketplace.json", """{ "plugins": [{ "name": "tool", "source": { "source": "github", "repo": "acme/tool" } }] }""");
        _http.WithJson("/acme/tool/HEAD/.github/plugin/plugin.json", """{ "version": "1.1.0" }""");
        _http.WithJson("/acme/tool/HEAD/.claude-plugin/plugin.json", """{ "version": "3.1.0" }""");

        var (record, error) = (await CheckAsync(Scanner())).Single();

        await Assert.That(error).IsFalse();
        await Assert.That((record.App.Name, record.App.InstalledVersion, record.App.LatestVersion))
            .IsEqualTo(("tool@market", "1.0.0", "1.1.0"));
    }

    [Test]
    public async Task CheckAsync_PluginInstalledWithoutAKnownMarketplace_IsUncheckedAndSendsNothing()
    {
        await InstallAsync("_direct/acme-tool/plugin.json", "1.0.0");

        var (record, error) = (await CheckAsync(Scanner())).Single();

        await Assert.That(error).IsFalse();
        await Assert.That(record.CheckFailed).IsTrue();
        await Assert.That(_http.Requests).IsEmpty();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private CopilotPluginScanner Scanner() =>
        new(new StubHttpClientFactory(_http), NullLogger<CopilotPluginScanner>.Instance) { CopilotPath = _root };

    private async Task InstallAsync(string manifestPath, string version)
    {
        var path = Path.Join(_root, "installed-plugins", manifestPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, $$"""{ "name": "tool", "version": "{{version}}" }""");
        await File.WriteAllTextAsync(Path.Join(_root, "settings.json"), """
            { "extraKnownMarketplaces": { "market": { "source": { "source": "github", "repo": "acme/market" } } } }
            """);
    }
}
