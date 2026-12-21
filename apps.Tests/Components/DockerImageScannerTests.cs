using System.Net;
using System.Runtime.InteropServices;

using apps.Components.Docker;
using apps.Tests.Fakes;

using Microsoft.Extensions.Logging.Abstractions;

namespace apps.Tests.Components;

/// <summary>
/// Covers <see cref="DockerImageScanner"/>: image-reference parsing into Docker Hub
/// namespace/repository/tag, and the <c>CheckAsync</c> digest-comparison flow against a
/// stubbed Docker Hub registry.
/// </summary>
public sealed class DockerImageScannerTests
{
    private const string LocalDigest = "sha256:1111111111111111111111111111111111111111111111111111111111111111";
    private const string RemoteDigest = "sha256:2222222222222222222222222222222222222222222222222222222222222222";
    private const string PlatformDigest = "sha256:4444444444444444444444444444444444444444444444444444444444444444";

    private static readonly string Arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "amd64";

    [Test]
    [Arguments("nginx", "library", "nginx", "latest")]
    [Arguments("nginx:1.27", "library", "nginx", "1.27")]
    [Arguments("grafana/grafana", "grafana", "grafana", "latest")]
    [Arguments("grafana/grafana:10.4.0", "grafana", "grafana", "10.4.0")]
    [Arguments("library/redis:7", "library", "redis", "7")]
    public async Task TryParseImageRef_SplitsNamespaceRepoAndTag(
        string imageRef,
        string expectedNs,
        string expectedRepo,
        string expectedTag)
    {
        var ok = DockerImageScanner.TryParseImageRef(imageRef, out var ns, out var repo, out var tag);

        await Assert.That(ok).IsTrue();
        await Assert.That(ns).IsEqualTo(expectedNs);
        await Assert.That(repo).IsEqualTo(expectedRepo);
        await Assert.That(tag).IsEqualTo(expectedTag);
    }

    [Test]
    [Arguments("ghcr.io/owner/app:1.0")]
    [Arguments("registry.example.com/team/app")]
    [Arguments("localhost:5000/app:dev")]
    public async Task TryParseImageRef_PrivateRegistryHost_ReturnsFalse(string imageRef)
    {
        var ok = DockerImageScanner.TryParseImageRef(imageRef, out var ns, out var repo, out var tag);

        await Assert.That(ok).IsFalse();
        await Assert.That(ns).IsEqualTo(string.Empty);
        await Assert.That(repo).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task TryParseImageRef_EmptyInput_ReturnsFalse()
    {
        var ok = DockerImageScanner.TryParseImageRef(string.Empty, out _, out var repo, out var tag);

        await Assert.That(ok).IsFalse();
        await Assert.That(repo).IsEqualTo(string.Empty);
        await Assert.That(tag).IsEqualTo("latest");
    }

    [Test]
    public async Task CheckAsync_WhenRemoteDigestDiffers_SetsLatestVersion()
    {
        var handler = new StubHttpMessageHandler()
            .WithJson("/v2/repositories/library/nginx/tags/latest", $$"""{ "name": "latest", "digest": "{{RemoteDigest}}" }""");
        var scanner = CreateScanner(handler);
        var record = ImageRecord(scanner, imageRef: "nginx:latest", localDigest: LocalDigest);

        var results = await Check(scanner, record);

        await Assert.That(results.Count).IsEqualTo(1);
        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo(RemoteDigest);
    }

    [Test]
    public async Task CheckAsync_WhenRemoteDigestDiffers_LabelsLatestWithTheMatchingTag()
    {
        // Breaks if the digest is replaced (the outdated check needs it) or the matching tag is not looked up.
        var handler = new StubHttpMessageHandler()
            .WithJson("/v2/repositories/library/postgres/tags/16", $$"""{ "name": "16", "digest": "{{RemoteDigest}}" }""")
            .WithJson(
                "/v2/repositories/library/postgres/tags",
                $$"""
                  {
                    "results": [
                      { "name": "17.8", "digest": "sha256:3333" },
                      { "name": "16.16-trixie", "digest": "{{RemoteDigest}}" },
                      { "name": "16.16", "digest": "{{RemoteDigest}}" },
                      { "name": "16", "digest": "{{RemoteDigest}}" }
                    ]
                  }
                  """);
        var scanner = CreateScanner(handler);
        var record = ImageRecord(scanner, imageRef: "postgres:16", localDigest: LocalDigest);

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo(RemoteDigest);
        await Assert.That(record.App.LatestVersionLabel).IsEqualTo("16.16");
    }

    [Test]
    [Arguments("16", "16.16-trixie,16.16,16-trixie,16", "16.16")]
    [Arguments("16-alpine", "16.16-alpine3.25,16.16-alpine,16-alpine3.25,16-alpine", "16.16-alpine")]
    [Arguments("latest", "latest,trixie,8.12.2-trixie,8.12.2,8.12-trixie,8.12,8-trixie,8", "8.12.2")]
    [Arguments("24.04", "noble-20261214,noble,24.04", "noble-20261214")]
    [Arguments("16", "16", null)]
    public async Task PickReadableTag_PrefersTheMostSpecificVersionWithTheSameVariant(string current, string matching, string? expected)
    {
        // Breaks if a different variant (16.16-trixie for 16) or a less specific tag (8.12 for latest) is picked.
        var tag = DockerImageScanner.PickReadableTag(current, matching.Split(','));

        await Assert.That(tag).IsEqualTo(expected);
    }

    [Test]
    [Arguments(PlatformDigest, false)]
    [Arguments("sha256:5555555555555555555555555555555555555555555555555555555555555555", true)]
    public async Task CheckAsync_IndexChanged_ComparesTheImageForThisPlatform(string localPlatformDigest, bool expectUpdate)
    {
        // Breaks if a new multi-arch index alone (same image for this CPU, as with ubuntu:24.04) counts as an update.
        var handler = new StubHttpMessageHandler()
            .WithJson(
                "/v2/repositories/library/ubuntu/tags/24.04",
                $$"""
                  {
                    "name": "24.04",
                    "digest": "{{RemoteDigest}}",
                    "images": [
                      { "os": "linux", "architecture": "amd64", "digest": "{{PlatformDigest}}" },
                      { "os": "linux", "architecture": "arm64", "digest": "{{PlatformDigest}}" }
                    ]
                  }
                  """);
        var runner = new FakeProcessRunner().WithSuccess(string.Empty, InspectArgs("ubuntu:24.04"), localPlatformDigest + "\n");
        var scanner = CreateScanner(handler, runner);
        var record = ImageRecord(scanner, imageRef: "ubuntu:24.04", localDigest: LocalDigest);

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo(expectUpdate ? RemoteDigest : null);
    }

    [Test]
    public async Task CheckAsync_RegistryIndexChangedButImageSame_ReportsNoUpdate()
    {
        // Breaks if an image on another registry skips the per-platform comparison.
        var handler = new StubHttpMessageHandler()
            .WithResponder("/v2/dotnet/aspnet/manifests/8.0", request => request.Method == HttpMethod.Head
                ? Manifest(RemoteDigest)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""
                          {
                            "manifests": [
                              { "digest": "sha256:6666666666666666666666666666666666666666666666666666666666666666", "platform": { "os": "linux", "architecture": "arm" } },
                              { "digest": "{{PlatformDigest}}", "platform": { "os": "linux", "architecture": "{{Arch}}" } }
                            ]
                          }
                          """),
                });
        var runner = new FakeProcessRunner().WithSuccess(string.Empty, InspectArgs("mcr.microsoft.com/dotnet/aspnet:8.0"), PlatformDigest);
        var scanner = CreateScanner(handler, runner);
        var record = ImageRecord(scanner, imageRef: "mcr.microsoft.com/dotnet/aspnet:8.0", localDigest: LocalDigest);

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.CheckFailed).IsFalse();
        await Assert.That(record.App.LatestVersion).IsNull();
    }

    [Test]
    [Arguments(LocalDigest, "latest (8.10.1)")]
    [Arguments("sha256:7777777777777777777777777777777777777777777777777777777777777777", null)]
    public async Task CheckAsync_Outdated_LabelsTheInstalledVersionWhenItsTagHasTheLocalDigest(string candidateDigest, string? expected)
    {
        // Breaks if the version from the image is shown without proof that its tag still has the local digest.
        var handler = new StubHttpMessageHandler()
            .WithJson("/v2/repositories/library/redis/tags/latest", $$"""{ "name": "latest", "digest": "{{RemoteDigest}}" }""")
            .WithJson("/v2/repositories/library/redis/tags/8.10.1", $$"""{ "name": "8.10.1", "digest": "{{candidateDigest}}" }""");
        var runner = new FakeProcessRunner()
            .WithSuccess(string.Empty, ConfigArgs("redis:latest"), """{"Env":["PATH=/usr/local/bin","REDIS_VERSION=8.10.1"],"Labels":null}""");
        var scanner = CreateScanner(handler, runner);
        var record = ImageRecord(scanner, imageRef: "redis:latest", localDigest: LocalDigest);

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo(RemoteDigest);
        await Assert.That(record.App.InstalledVersionLabel).IsEqualTo(expected);
    }

    [Test]
    public async Task CheckAsync_RegistryOutdated_LabelsTheInstalledVersionWhenItsTagHasTheLocalDigest()
    {
        // Breaks if images on other registries skip the installed-version lookup.
        var handler = new StubHttpMessageHandler()
            .WithResponder("/v2/dotnet/aspnet/manifests/8.0", _ => Manifest(RemoteDigest))
            .WithResponder("/v2/dotnet/aspnet/manifests/8.0.22", _ => Manifest(LocalDigest));
        var runner = new FakeProcessRunner()
            .WithSuccess(string.Empty, ConfigArgs("mcr.microsoft.com/dotnet/aspnet:8.0"), """{"Env":["DOTNET_VERSION=8.0.22","ASPNET_VERSION=8.0.22"]}""");
        var scanner = CreateScanner(handler, runner);
        var record = ImageRecord(scanner, imageRef: "mcr.microsoft.com/dotnet/aspnet:8.0", localDigest: LocalDigest);

        await Check(scanner, record);

        await Assert.That(record.App.InstalledVersionLabel).IsEqualTo("8.0 (8.0.22)");
    }

    [Test]
    [Arguments("latest", "PATH=/usr/bin|REDIS_VERSION=8.10.1", "", "8.10.1")]
    [Arguments("16", "PG_MAJOR=16|PG_VERSION=16.11-1.pgdg13+1", "", "16.11")]
    [Arguments("16-alpine", "PG_VERSION=16.11", "", "16.11-alpine")]
    [Arguments("8.0", "DOTNET_SDK_VERSION=8.0.428|DOTNET_VERSION=8.0.22", "", "8.0.428,8.0.22")]
    [Arguments("latest", "PATH=/usr/bin", "1.1.0", "1.1.0")]
    [Arguments("24.04", "PATH=/usr/bin", "24.04", "")]
    [Arguments("16", "PYTHON_VERSION=3.13.1", "", "")]
    public async Task InstalledVersionCandidates_BuildsMoreSpecificTagsOfTheSameVariant(string current, string env, string label, string expected)
    {
        // Breaks if a version that cannot be this tag (3.13.1 for postgres:16) or the tag itself becomes a candidate.
        var labels = label.Length > 0 ? new Dictionary<string, string> { ["org.opencontainers.image.version"] = label } : null;

        var candidates = DockerImageScanner.InstalledVersionCandidates(current, env.Split('|'), labels);

        await Assert.That(string.Join(',', candidates)).IsEqualTo(expected);
    }

    [Test]
    public async Task CheckAsync_WhenRemoteDigestMatchesLocal_LeavesLatestUnset()
    {
        var handler = new StubHttpMessageHandler()
            .WithJson("/v2/repositories/library/nginx/tags/latest", $$"""{ "name": "latest", "digest": "{{LocalDigest}}" }""");
        var scanner = CreateScanner(handler);
        var record = ImageRecord(scanner, imageRef: "nginx:latest", localDigest: LocalDigest);

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsNull();
    }

    [Test]
    public async Task CheckAsync_WhenManifestDigestMissing_FallsBackToArchImageDigest()
    {
        var handler = new StubHttpMessageHandler()
            .WithJson(
                "/v2/repositories/library/nginx/tags/latest",
                $$"""
                  {
                    "name": "latest",
                    "images": [
                      { "os": "linux", "architecture": "amd64", "digest": "{{RemoteDigest}}" },
                      { "os": "linux", "architecture": "arm64", "digest": "{{RemoteDigest}}" }
                    ]
                  }
                  """);
        var scanner = CreateScanner(handler);
        var record = ImageRecord(scanner, imageRef: "nginx:latest", localDigest: LocalDigest);

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo(RemoteDigest);
    }

    [Test]
    public async Task CheckAsync_WhenNoRemoteDigest_LeavesLatestUnsetWithoutError()
    {
        var handler = new StubHttpMessageHandler()
            .WithJson("/v2/repositories/library/nginx/tags/latest", """{ "name": "latest" }""");
        var scanner = CreateScanner(handler);
        var record = ImageRecord(scanner, imageRef: "nginx:latest", localDigest: LocalDigest);

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsNull();
    }

    [Test]
    public async Task CheckAsync_TagNotOnDockerHub_LabelsItInsteadOfMarkingUnchecked()
    {
        // Breaks if a tag Docker Hub does not have (a local build) still counts as unchecked or loses its label.
        var handler = new StubHttpMessageHandler()
            .WithStatus("/v2/repositories/library/ghost/tags/latest", HttpStatusCode.NotFound);
        var scanner = CreateScanner(handler);
        var record = ImageRecord(scanner, imageRef: "ghost:latest", localDigest: LocalDigest);

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.CheckFailed).IsFalse();
        await Assert.That(record.NoSourceReason).IsEqualTo("not on Docker Hub");
        await Assert.That(record.App.LatestVersion).IsNull();
    }

    [Test]
    public async Task CheckAsync_RegistryHasNoSuchImage_MarksUncheckedWithoutError()
    {
        var handler = new StubHttpMessageHandler();
        var scanner = CreateScanner(handler);
        var record = ImageRecord(scanner, imageRef: "ghcr.io/owner/app:1.0", localDigest: LocalDigest);

        var results = await Check(scanner, record);

        await Assert.That(results.Count).IsEqualTo(1);
        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.CheckFailed).IsTrue();
        await Assert.That(handler.Requests[0].AbsoluteUri).IsEqualTo("https://ghcr.io/v2/owner/app/manifests/1.0");
        await Assert.That(record.App.LatestVersion).IsNull();
    }

    [Test]
    public async Task CheckAsync_WithoutUpdateInfo_PassesThroughWithoutHttpCall()
    {
        var handler = new StubHttpMessageHandler();
        var scanner = CreateScanner(handler);
        var app = new DiscoveredApp(scanner, "nginx:latest", new AppIdentifier("Docker", "Docker", "Image"), AppKind.DevTool)
        {
            InstalledVersion = "latest",
            Digest = LocalDigest,
            Attribute = AppAttribute.DevTool | AppAttribute.Image,
            UpdateInfo = null,
        };
        var record = new AppRecord(app);

        var results = await Check(scanner, record);

        await Assert.That(results.Count).IsEqualTo(1);
        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(handler.Requests).IsEmpty();
    }

    [Test]
    public async Task CheckAsync_EmptyInput_YieldsNothing()
    {
        var scanner = CreateScanner(new StubHttpMessageHandler());

        var results = await Check(scanner);

        await Assert.That(results).IsEmpty();
    }

    [Test]
    [Arguments("realm=\"https://ghcr.io/token\",service=\"ghcr.io\",scope=\"repository:pgedge/postgres-mcp:pull\"", "https://ghcr.io/token?service=ghcr.io&scope=repository%3Apgedge%2Fpostgres-mcp%3Apull")]
    [Arguments("realm=\"https://quay.io/v2/auth\",service=\"quay.io\"", "https://quay.io/v2/auth?service=quay.io&scope=repository%3Aowner%2Fapp%3Apull")]
    public async Task BuildTokenUri_HttpsRealm_AsksForPullScope(string challenge, string expected)
    {
        var uri = DockerImageScanner.BuildTokenUri(challenge, "owner/app");

        await Assert.That(uri?.AbsoluteUri).IsEqualTo(expected);
    }

    [Test]
    [Arguments("realm=\"http://registry.example.com/token\",service=\"registry.example.com\"")]
    [Arguments("service=\"registry.example.com\"")]
    [Arguments("realm=\"not a url\"")]
    public async Task BuildTokenUri_RealmNotHttps_ReturnsNull(string challenge)
    {
        // Breaks if a token is asked for over plain HTTP or from a realm that is not a URL.
        await Assert.That(DockerImageScanner.BuildTokenUri(challenge, "owner/app")).IsNull();
    }

    [Test]
    public async Task CheckAsync_RegistryHostImage_ComparesManifestDigest()
    {
        // Breaks if an image on another registry is still marked unchecked instead of asking that registry.
        var handler = new StubHttpMessageHandler()
            .WithResponder("/v2/dotnet/aspnet/manifests/8.0", _ => Manifest(RemoteDigest));
        var scanner = CreateScanner(handler);
        var record = ImageRecord(scanner, imageRef: "mcr.microsoft.com/dotnet/aspnet:8.0", localDigest: LocalDigest);

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.CheckFailed).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo(RemoteDigest);
        await Assert.That(handler.Requests[0].AbsoluteUri).IsEqualTo("https://mcr.microsoft.com/v2/dotnet/aspnet/manifests/8.0");
    }

    [Test]
    public async Task CheckAsync_RegistryAsksForToken_RetriesWithAnonymousToken()
    {
        // Breaks if the Bearer challenge is ignored: GitHub's registry answers 401 until a token is sent.
        var handler = new StubHttpMessageHandler()
            .WithJson("/token", """{ "token": "anon-token" }""")
            .WithResponder("/v2/pgedge/postgres-mcp/manifests/latest", request =>
                request.Headers.Authorization?.ToString() == "Bearer anon-token" ? Manifest(LocalDigest) : Challenge("https://ghcr.io/token"));
        var scanner = CreateScanner(handler);
        var record = ImageRecord(scanner, imageRef: "ghcr.io/pgedge/postgres-mcp:latest", localDigest: LocalDigest);

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.CheckFailed).IsFalse();
        await Assert.That(record.App.LatestVersion).IsNull();
        await Assert.That(handler.Requests.Select(u => u.AbsoluteUri)).Contains("https://ghcr.io/token?service=ghcr.io&scope=repository%3Apgedge%2Fpostgres-mcp%3Apull");
    }

    [Test]
    public async Task CheckAsync_RegistryDigestDiffers_LabelsLatestWithTheMatchingTag()
    {
        // Breaks if the tag list or the candidate HEADs skip the anonymous token, or a tag with another digest is shown.
        const string OtherDigest = "sha256:3333333333333333333333333333333333333333333333333333333333333333";
        var handler = new StubHttpMessageHandler()
            .WithJson("/token", """{ "token": "anon-token" }""")
            .WithResponder("/v2/pgedge/postgres-mcp/manifests/latest", request => Authorized(request, () => Manifest(RemoteDigest)))
            .WithResponder("/v2/pgedge/postgres-mcp/tags/list", request => Authorized(request, () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{ "tags": ["1.1.0", "1.2.0-rc2", "1.3.0", "1.2.0", "sha-afc2928", "latest"] }"""),
            }))
            .WithResponder("/v2/pgedge/postgres-mcp/manifests/1.3.0", request => Authorized(request, () => Manifest(OtherDigest)))
            .WithResponder("/v2/pgedge/postgres-mcp/manifests/1.2.0", request => Authorized(request, () => Manifest(RemoteDigest)));
        var scanner = CreateScanner(handler);
        var record = ImageRecord(scanner, imageRef: "ghcr.io/pgedge/postgres-mcp:latest", localDigest: LocalDigest);

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo(RemoteDigest);
        await Assert.That(record.App.LatestVersionLabel).IsEqualTo("1.2.0");
    }

    [Test]
    [Arguments("8.0", "8.0,8.0.33,8.0-bookworm-slim,8.0.34,8.0.34-bookworm-slim,10.0.1", "8.0.34,8.0.33")]
    [Arguments("latest", "latest,1.1,1.2.0,1.2,1.2.0-rc2,sha-11ab734", "1.2.0,1.2,1.1")]
    [Arguments("16-alpine", "16-alpine,16.9-alpine,16.10-alpine,16.10", "16.10-alpine,16.9-alpine")]
    public async Task RankCandidateTags_OrdersMoreSpecificVersionsOfTheSameVariantNewestFirst(string current, string tags, string expected)
    {
        // Breaks if versions sort as text (16.9 before 16.10), or another variant or a pre-release is a candidate.
        var ranked = DockerImageScanner.RankCandidateTags(current, tags.Split(','));

        await Assert.That(string.Join(',', ranked)).IsEqualTo(expected);
    }

    [Test]
    public async Task CheckAsync_RegistryNeedsLogin_MarksUncheckedWithoutError()
    {
        // Breaks if a private image (401 even with an anonymous token) is reported as an error or as current.
        var handler = new StubHttpMessageHandler()
            .WithJson("/token", """{ "token": "anon-token" }""")
            .WithResponder("/v2/team/app/manifests/1.0", _ => Challenge("https://registry.example.com/token"));
        var scanner = CreateScanner(handler);
        var record = ImageRecord(scanner, imageRef: "registry.example.com/team/app:1.0", localDigest: LocalDigest);

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.CheckFailed).IsTrue();
        await Assert.That(handler.Requests.Count).IsEqualTo(3);
    }

    [Test]
    [Arguments("trixie")]
    [Arguments("1.27")]
    public async Task CheckAsync_WhenRemoteDigestDiffers_ReportsAnUpdateForAnyTag(string tag)
    {
        // Breaks if the tag and the digest are compared as text: "trixie" sorts after "sha256:…".
        var handler = new StubHttpMessageHandler()
            .WithJson($"/v2/repositories/library/debian/tags/{tag}", $$"""{ "name": "{{tag}}", "digest": "{{RemoteDigest}}" }""");
        var scanner = CreateScanner(handler);
        var record = ImageRecord(scanner, imageRef: $"debian:{tag}", localDigest: LocalDigest);

        await Check(scanner, record);

        await Assert.That(record.UpdateAvailable).IsTrue();
    }

    private static HttpResponseMessage Manifest(string digest)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.Add("Docker-Content-Digest", digest);
        return response;
    }

    private static HttpResponseMessage Authorized(HttpRequestMessage request, Func<HttpResponseMessage> respond) =>
        request.Headers.Authorization?.ToString() == "Bearer anon-token" ? respond() : Challenge("https://ghcr.io/token");

    private static HttpResponseMessage Challenge(string realm)
    {
        var host = new Uri(realm).Host;
        var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ParseAdd($"Bearer realm=\"{realm}\",service=\"{host}\"");
        return response;
    }

    private static DockerImageScanner CreateScanner(StubHttpMessageHandler handler, FakeProcessRunner? runner = null) =>
        new(runner ?? new FakeProcessRunner(), new StubHttpClientFactory(handler), NullLogger<DockerImageScanner>.Instance);

    // The scanner's docker path is null until IsAvailable runs, so the fake sees the bare arguments.
    private static string ConfigArgs(string imageRef) => $"image inspect {imageRef} --format \"{{{{json .Config}}}}\"";

    private static string InspectArgs(string imageRef) => $"image inspect --platform linux/{Arch} {imageRef} --format {{{{.Descriptor.Digest}}}}";

    private static AppRecord ImageRecord(DockerImageScanner scanner, string imageRef, string localDigest)
    {
        var app = new DiscoveredApp(scanner, imageRef, new AppIdentifier("Docker", "Docker", "Image"), AppKind.DevTool)
        {
            InstalledVersion = imageRef.Contains(':') ? imageRef[(imageRef.LastIndexOf(':') + 1)..] : "latest",
            Digest = localDigest,
            Attribute = AppAttribute.DevTool | AppAttribute.Image,
            UpdateInfo = imageRef,
        };
        return new AppRecord(app);
    }

    private static async Task<List<(AppRecord App, bool Error)>> Check(DockerImageScanner scanner, params AppRecord[] records)
    {
        var results = new List<(AppRecord App, bool Error)>();
        await foreach (var item in scanner.CheckAsync(records))
        {
            results.Add(item);
        }

        return results;
    }
}
