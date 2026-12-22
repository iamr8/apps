using System.Net;
using System.Text;

using apps.Components.MacOs;
using apps.Tests.Fakes;

using Microsoft.Extensions.Logging.Abstractions;

namespace apps.Tests.Components;

/// <summary>
/// Covers <see cref="CaskBundleIndex"/>: reading the Homebrew cask catalog, picking the cask that owns a
/// bundle id, and keeping the index on disk.
/// </summary>
public sealed class CaskBundleIndexTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private const string Catalog = """
                                   [
                                     { "token": "grammarly-desktop", "artifacts": [
                                       { "uninstall": [ { "launchctl": [ "com.grammarly.ProjectLlama.LoginHelper", "com.grammarly.ProjectLlama.Shepherd" ] } ] },
                                       { "app": [ "Grammarly Installer.app", { "target": "Grammarly Desktop.app" } ], "target": "/Applications/Grammarly Desktop.app" } ] },
                                     { "token": "google-chrome", "artifacts": [
                                       { "app": [ "Google Chrome.app" ] },
                                       { "uninstall": [ { "launchctl": [ "com.google.keystone.agent" ], "quit": "com.google.Chrome" } ] },
                                       { "zap": [ { "trash": "~/Library/Preferences/com.example.Other.plist" } ] } ] },
                                     { "token": "wondershare-uniconverter", "artifacts": [
                                       { "uninstall": [ { "quit": [ "com.google.Chrome", "com.Wondershare.UniConverter18" ] } ] } ] },
                                     { "token": "logi-options+", "artifacts": [
                                       { "uninstall": [ {
                                         "quit": [ "com.logi.optionsplus", "com.logitech.FirmwareUpdateTool" ],
                                         "launchctl": [ "com.logitech.LogiRightSight" ],
                                         "signal": [ [ "TERM", "com.logi.cp-dev-mgr" ] ],
                                         "delete": [ "/Applications/logioptionsplus.app" ] } ] } ] },
                                     { "token": "zap-only", "artifacts": [
                                       { "zap": [ { "trash": "~/Library/Preferences/com.example.Other.plist" } ] } ] }
                                   ]
                                   """;

    [Test]
    public async Task ParseCatalogAsync_KeepsUninstallIdsAndAppNames()
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Catalog));

        var casks = await CaskBundleIndex.ParseCatalogAsync(stream, CancellationToken.None);

        await Assert.That(casks.Keys).IsEquivalentTo(["grammarly-desktop", "google-chrome", "wondershare-uniconverter", "logi-options+"]);
        await Assert.That(casks["logi-options+"].Ids)
            .IsEquivalentTo(["com.logi.optionsplus", "com.logitech.FirmwareUpdateTool", "com.logitech.LogiRightSight", "com.logi.cp-dev-mgr"]);
        await Assert.That(casks["logi-options+"].AppNames).IsEquivalentTo(["logioptionsplus.app"]);
        await Assert.That(casks["grammarly-desktop"].AppNames).IsEquivalentTo(["grammarly installer.app", "grammarly desktop.app"]);
        await Assert.That(casks["google-chrome"].Ids).IsEquivalentTo(["com.google.keystone.agent", "com.google.Chrome"]);
    }

    [Test]
    [Arguments("com.google.Chrome", "Google Chrome.app", "google-chrome")]
    [Arguments("com.grammarly.ProjectLlama", "Superhuman Go.app", "grammarly-desktop")]
    [Arguments("com.logi.optionsplus", "logioptionsplus.app", "logi-options+")]
    [Arguments("com.example.Other", "Other.app", null)]
    [Arguments("com.apple.Safari", "Safari.app", null)]
    public async Task MatchCask_PicksTheCaskThatOwnsTheBundleId(string bundleId, string appFileName, string? expected)
    {
        // Breaks if a cask that only quits another vendor's app (wondershare quits Chrome) can claim it,
        // if an id listed only as a prefix (Grammarly's helpers) is not found, if a cask that names the app
        // file but mixes vendors (Logi) is dropped, or if a zap-only id matches.
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Catalog));
        var casks = await CaskBundleIndex.ParseCatalogAsync(stream, CancellationToken.None);

        await Assert.That(CaskBundleIndex.MatchCask(casks, bundleId, appFileName)).IsEqualTo(expected);
    }

    [Test]
    public async Task MatchCask_OnlyACaskOfAnotherVendor_ReturnsNull()
    {
        var casks = new Dictionary<string, CaskIdentity>
        {
            ["wondershare-uniconverter"] = new(["com.google.Chrome", "com.Wondershare.UniConverter18"], []),
        };

        await Assert.That(CaskBundleIndex.MatchCask(casks, "com.google.Chrome", "Google Chrome.app")).IsNull();
    }

    [Test]
    public async Task MatchCask_TwoOwningCasks_ReturnsNull()
    {
        var casks = new Dictionary<string, CaskIdentity>
        {
            ["foo"] = new(["com.foo.App"], []),
            ["foo@beta"] = new(["com.foo.App"], []),
        };

        await Assert.That(CaskBundleIndex.MatchCask(casks, "com.foo.App", "Foo.app")).IsNull();
    }

    [Test]
    public async Task FindCaskAsync_NoStoredIndex_DownloadsAndStoresIt()
    {
        var path = TempPath();
        try
        {
            var handler = new StubHttpMessageHandler().WithJson("/api/cask.json", Catalog);

            var token = await CreateIndex(handler, path).FindCaskAsync("com.google.Chrome", "Google Chrome.app", CancellationToken.None);

            await Assert.That(token).IsEqualTo("google-chrome");
            await Assert.That(File.Exists(path)).IsTrue();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task FindCaskAsync_StoredIndexYoungerThanADay_DoesNotDownload()
    {
        // Breaks if the catalog is downloaded on every run instead of once a day.
        var path = TempPath();
        try
        {
            await CreateIndex(new StubHttpMessageHandler().WithJson("/api/cask.json", Catalog), path)
                .FindCaskAsync("com.google.Chrome", "Google Chrome.app", CancellationToken.None);

            var handler = new StubHttpMessageHandler();
            var token = await CreateIndex(handler, path, Now.AddHours(23))
                .FindCaskAsync("com.google.Chrome", "Google Chrome.app", CancellationToken.None);

            await Assert.That(token).IsEqualTo("google-chrome");
            await Assert.That(handler.Requests).IsEmpty();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task FindCaskAsync_StaleIndexNotModified_KeepsStoredIndex()
    {
        // Breaks if the stored ETag is not sent, or if a 304 drops the stored index.
        var path = TempPath();
        try
        {
            var first = new StubHttpMessageHandler().WithResponder("/api/cask.json", _ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Catalog) };
                response.Headers.ETag = new("\"v1\"");
                return response;
            });
            await CreateIndex(first, path).FindCaskAsync("com.google.Chrome", "Google Chrome.app", CancellationToken.None);

            string? sentETag = null;
            var second = new StubHttpMessageHandler().WithResponder("/api/cask.json", request =>
            {
                sentETag = request.Headers.IfNoneMatch.FirstOrDefault()?.Tag;
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            });
            var token = await CreateIndex(second, path, Now.AddDays(2))
                .FindCaskAsync("com.google.Chrome", "Google Chrome.app", CancellationToken.None);

            await Assert.That(sentETag).IsEqualTo("\"v1\"");
            await Assert.That(token).IsEqualTo("google-chrome");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task FindCaskAsync_DownloadFails_ReturnsNullWithoutThrowing()
    {
        var path = TempPath();
        var handler = new StubHttpMessageHandler().WithStatus("/api/cask.json", HttpStatusCode.InternalServerError);

        var token = await CreateIndex(handler, path).FindCaskAsync("com.google.Chrome", "Google Chrome.app", CancellationToken.None);

        await Assert.That(token).IsNull();
        await Assert.That(File.Exists(path)).IsFalse();
    }

    [Test]
    public async Task FindCaskAsync_ConcurrentLookups_DownloadOnce()
    {
        // Breaks if lookups that run at the same time each download the catalog.
        var path = TempPath();
        try
        {
            var release = new TaskCompletionSource();
            var handler = new StubHttpMessageHandler()
                .WithJson("/api/cask.json", Catalog)
                .WithHeld("/api/cask.json", release.Task);
            var index = CreateIndex(handler, path);

            var lookups = new[]
            {
                Task.Run(() => index.FindCaskAsync("com.google.Chrome", "Google Chrome.app", CancellationToken.None)),
                Task.Run(() => index.FindCaskAsync("com.logi.optionsplus", "logioptionsplus.app", CancellationToken.None)),
                Task.Run(() => index.FindCaskAsync("com.grammarly.ProjectLlama", "Superhuman Go.app", CancellationToken.None)),
            };
            await Task.Delay(100);
            release.SetResult();
            await Task.WhenAll(lookups);

            await Assert.That(handler.Requests.Count).IsEqualTo(1);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static CaskBundleIndex CreateIndex(StubHttpMessageHandler handler, string path, DateTimeOffset? now = null) =>
        new(new StubHttpClientFactory(handler), path, new FakeTimeProvider(now ?? Now), NullLogger.Instance);

    private static string TempPath() => Path.Combine(Path.GetTempPath(), $"apps-cask-index-{Guid.NewGuid():N}.json");
}
