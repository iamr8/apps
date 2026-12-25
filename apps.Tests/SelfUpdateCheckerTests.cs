using apps.Tests.Fakes;

namespace apps.Tests;

public class SelfUpdateCheckerTests
{
    // Releases as "tag:kind", kind s = stable, p = pre-release, d = draft.
    private const string Published = "v0.1.0:s,v0.2.0-beta.1:p,v0.2.0-beta.2:p";

    [Test]
    [Arguments("0.0.9", false, Published, "0.1.0", "0.2.0-beta.2")]
    [Arguments("0.1.0", false, Published, null, "0.2.0-beta.2")]
    [Arguments("0.1.0", true, Published, "0.2.0-beta.2", null)]
    [Arguments("0.2.0-beta.1", false, Published, "0.2.0-beta.2", null)]
    [Arguments("0.2.0-beta.2", false, Published + ",v0.2.0:s", "0.2.0", null)]
    [Arguments("0.2.0-beta.2", false, Published, null, null)]
    [Arguments("0.1.0", false, "v0.1.0:s,v0.3.0:d,v0.4.0-beta.1:d", null, null)]
    [Arguments("0.1.0", false, "v0.3.0-beta.1:p,v0.3.0:s", "0.3.0", null)]
    [Arguments("0.1.0", false, ":s,v0.2.0:s", "0.2.0", null)]
    public async Task SelectRelease_PicksByTrack(
        string current,
        bool pre,
        string published,
        string? expectedTarget,
        string? expectedHint)
    {
        // Breaks if a stable build is offered a pre-release, a beta build leaves its track, a draft or an
        // empty tag is taken, or a newer pre-release is not mentioned to a stable user.
        var releases = published.Split(',').Select(r =>
        {
            var (tag, kind) = (r.Split(':')[0], r.Split(':')[1]);
            return new SelfUpdateRelease(tag, null, [], Prerelease: kind == "p", Draft: kind == "d");
        });

        var (target, hint) = SelfUpdateChecker.SelectRelease(releases, current, pre);

        await Assert.That(target?.TagName?.TrimStart('v')).IsEqualTo(expectedTarget);
        await Assert.That(hint).IsEqualTo(expectedHint);
    }

    [Test]
    public async Task FetchLatestReleaseAsync_AsksForNoStore()
    {
        // Breaks if the release list may come from a file on disk: it names the download that --upgrade
        // installs with sudo, and any program of the user can change that file.
        var noStore = false;
        var handler = new StubHttpMessageHandler().WithResponder("/repos/iamr8/apps/releases", request =>
        {
            noStore = request.Headers.CacheControl?.NoStore == true;
            return new HttpResponseMessage { Content = new StringContent("[]") };
        });

        await SelfUpdateChecker.FetchLatestReleaseAsync(new StubHttpClientFactory(handler), "1.0.0", includePrerelease: false, CancellationToken.None);

        await Assert.That(noStore).IsTrue();
    }

    [Test]
    public async Task FetchLatestReleaseAsync_ReadsReleaseListWithPrereleaseFlags()
    {
        // Breaks if the lookup still reads /releases/latest (which never returns a pre-release) or the
        // prerelease and draft flags are not read.
        const string json = """
            [
              { "tag_name": "v3.0.0", "draft": true, "prerelease": false, "assets": [] },
              { "tag_name": "v2.1.0-beta.1", "draft": false, "prerelease": true, "assets": [] },
              { "tag_name": "v2.0.0", "draft": false, "prerelease": false, "body": "notes",
                "assets": [ { "name": "apps-osx-arm64.tar.gz", "browser_download_url": "https://example.test/a" } ] }
            ]
            """;
        var handler = new StubHttpMessageHandler().WithJson("/repos/iamr8/apps/releases", json);

        var stable = await SelfUpdateChecker.FetchLatestReleaseAsync(new StubHttpClientFactory(handler), "1.0.0", includePrerelease: false, CancellationToken.None);
        var pre = await SelfUpdateChecker.FetchLatestReleaseAsync(new StubHttpClientFactory(handler), "1.0.0", includePrerelease: true, CancellationToken.None);

        await Assert.That(stable.Result).IsEqualTo(SelfUpdateResult.UpdateAvailable);
        await Assert.That(stable.LatestVersion).IsEqualTo("2.0.0");
        await Assert.That(stable.Assets.Count).IsEqualTo(1);
        await Assert.That(stable.Changelog).IsEqualTo("notes");
        await Assert.That(stable.NewerPrerelease).IsEqualTo("2.1.0-beta.1");
        await Assert.That(pre.LatestVersion).IsEqualTo("2.1.0-beta.1");
        await Assert.That(pre.NewerPrerelease).IsNull();
    }
}
