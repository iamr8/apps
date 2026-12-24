using System.Net;

using apps.Components.Zed;
using apps.Tests.Fakes;

using Microsoft.Extensions.Logging.Abstractions;

using static apps.Tests.Components.PluginScans;

namespace apps.Tests.Components;

/// <summary>Covers <see cref="ZedExtensionScanner"/>: Zed's list of installed extensions and its registry.</summary>
public sealed class ZedExtensionScannerTests : IDisposable
{
    private const string RegistryPath = "/extensions/updates";

    private readonly string _root = Directory.CreateTempSubdirectory("apps-zed-").FullName;
    private readonly StubHttpMessageHandler _http = new();

    [Test]
    public async Task CheckAsync_ChecksEveryExtensionWithOneRequest()
    {
        Install("""
            "toml": { "manifest": { "name": "TOML", "version": "1.0.0" }, "dev": false },
            "html": { "manifest": { "name": "HTML", "version": "0.3.2" }, "dev": false },
            "gone": { "manifest": { "name": "Gone", "version": "1.0.0" }, "dev": false }
            """);
        _http.WithJson(RegistryPath, """{ "data": [{ "id": "html", "version": "0.3.2" }, { "id": "toml", "version": "1.1.0" }] }""");

        var results = await CheckAsync(Scanner());

        await Assert.That(results.Select(r => (r.App.App.Name, r.App.App.InstalledVersion, r.App.HasUpdate, r.App.CheckFailed)))
            .IsEquivalentTo([("TOML", (string?)"1.0.0", true, false), ("HTML", "0.3.2", false, false), ("Gone", "1.0.0", false, true)]);
        await Assert.That(results.Any(r => r.Error)).IsFalse();
        await Assert.That(_http.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task CheckAsync_LocalExtension_IsLabeledAndItsNameIsNotSent()
    {
        // Breaks if the name of a private extension reaches the registry, or if it counts as unchecked.
        Install(""" "my-theme": { "manifest": { "name": "My Theme", "version": "0.1.0" }, "dev": true } """);

        var (record, error) = (await CheckAsync(Scanner())).Single();

        await Assert.That(error).IsFalse();
        await Assert.That(record.NoSourceReason).IsEqualTo("local extension");
        await Assert.That(record.CheckFailed).IsFalse();
        await Assert.That(_http.Requests).IsEmpty();
    }

    [Test]
    public async Task CheckAsync_RegistryFails_ReportsAnErrorForRegistryExtensionsOnly()
    {
        Install("""
            "toml": { "manifest": { "name": "TOML", "version": "1.0.0" }, "dev": false },
            "my-theme": { "manifest": { "name": "My Theme", "version": "0.1.0" }, "dev": true }
            """);
        _http.WithStatus(RegistryPath, HttpStatusCode.InternalServerError);

        var results = await CheckAsync(Scanner());

        await Assert.That(results.Select(r => (r.App.App.Name, r.Error))).IsEquivalentTo([("TOML", true), ("My Theme", false)]);
    }

    [Test]
    public async Task ScanAsync_UnreadableList_ReturnsNothing()
    {
        await File.WriteAllTextAsync(Path.Join(_root, "index.json"), "not json");

        await Assert.That(await ScanAsync(Scanner())).IsEmpty();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private ZedExtensionScanner Scanner() =>
        new(new StubHttpClientFactory(_http), NullLogger<ZedExtensionScanner>.Instance) { IndexPath = Path.Join(_root, "index.json") };

    private void Install(string extensions) =>
        File.WriteAllText(Path.Join(_root, "index.json"), $$"""{ "extensions": { {{extensions}} }, "themes": {} }""");
}
