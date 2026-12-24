using System.Net;

using apps.Components.Dotnet;
using apps.Tests.Fakes;

using Microsoft.Extensions.Logging.Abstractions;

namespace apps.Tests.Components;

/// <summary>
/// Covers <see cref="DotnetScanner"/>: the <c>--list-sdks</c> / <c>--list-runtimes</c> /
/// <c>tool list -g</c> parsers, NuGet stable-version selection, and the <c>CheckAsync</c>
/// update-check flow against a stubbed .NET releases index and NuGet registry.
/// </summary>
public sealed class DotnetScannerTests
{
    [Test]
    public async Task ParseSdks_ReadsLatestPerChannel()
    {
        const string output = """
                              6.0.428 [/usr/local/share/dotnet/sdk]
                              8.0.100 [/usr/local/share/dotnet/sdk]
                              8.0.405 [/usr/local/share/dotnet/sdk]
                              """;
        var sdks = DotnetScanner.ParseSdks(output);

        await Assert.That(sdks.Length).IsEqualTo(2);
        await Assert.That(sdks.Any(s => s is { Name: "6.0", Version: "6.0.428" })).IsTrue();
        await Assert.That(sdks.Any(s => s is { Name: "8.0", Version: "8.0.405" })).IsTrue();
    }

    [Test]
    public async Task ParseSdks_KeepsInstallPath()
    {
        var sdks = DotnetScanner.ParseSdks("8.0.405 [/usr/local/share/dotnet/sdk]");

        await Assert.That(sdks.Length).IsEqualTo(1);
        await Assert.That(sdks[0].Path).IsEqualTo("/usr/local/share/dotnet/sdk");
    }

    [Test]
    public async Task ParseSdks_EmptyOutput_ReturnsEmpty()
    {
        await Assert.That(DotnetScanner.ParseSdks("")).IsEmpty();
        await Assert.That(DotnetScanner.ParseSdks("   \n  ")).IsEmpty();
    }

    [Test]
    public async Task ParseRuntimes_GroupsByNameAndChannelKeepingLatest()
    {
        const string output = """
                              Microsoft.AspNetCore.App 8.0.1 [/usr/local/share/dotnet/shared/Microsoft.AspNetCore.App]
                              Microsoft.AspNetCore.App 8.0.4 [/usr/local/share/dotnet/shared/Microsoft.AspNetCore.App]
                              Microsoft.NETCore.App 8.0.4 [/usr/local/share/dotnet/shared/Microsoft.NETCore.App]
                              """;
        var runtimes = DotnetScanner.ParseRuntimes(output);

        await Assert.That(runtimes.Length).IsEqualTo(2);
        await Assert.That(runtimes.Any(r => r is { Name: "Microsoft.AspNetCore.App 8.0", Version: "8.0.4" })).IsTrue();
        await Assert.That(runtimes.Any(r => r is { Name: "Microsoft.NETCore.App 8.0", Version: "8.0.4" })).IsTrue();
    }

    [Test]
    public async Task ParseRuntimes_SeparatesDistinctChannels()
    {
        const string output = """
                              Microsoft.NETCore.App 6.0.36 [/share/Microsoft.NETCore.App]
                              Microsoft.NETCore.App 8.0.4 [/share/Microsoft.NETCore.App]
                              """;
        var runtimes = DotnetScanner.ParseRuntimes(output);

        await Assert.That(runtimes.Length).IsEqualTo(2);
    }

    [Test]
    public async Task ParseGlobalTools_SkipsTwoHeaderLinesAndReadsEntries()
    {
        const string output = """
                              Package Id      Version      Commands
                              -------------------------------------------
                              dotnet-ef       8.0.4        dotnet-ef
                              csharprepl      0.6.7        csharprepl
                              """;
        var tools = DotnetScanner.ParseGlobalTools(output);

        await Assert.That(tools.Length).IsEqualTo(2);
        await Assert.That(tools.Any(t => t is { Name: "dotnet-ef", Version: "8.0.4" })).IsTrue();
        await Assert.That(tools.Any(t => t is { Name: "csharprepl", Version: "0.6.7" })).IsTrue();
    }

    [Test]
    public async Task ParseGlobalTools_HeaderOnly_ReturnsEmpty()
    {
        const string output = """
                              Package Id      Version      Commands
                              -------------------------------------------
                              """;
        await Assert.That(DotnetScanner.ParseGlobalTools(output)).IsEmpty();
    }

    [Test]
    [Arguments(new[] { "1.0.0", "1.1.0", "2.0.0" }, "2.0.0")]
    [Arguments(new[] { "1.0.0", "2.0.0-preview.1", "2.0.0-rc.2" }, "1.0.0")]
    [Arguments(new[] { "1.0.0-alpha", "2.0.0-beta" }, "2.0.0-beta")]
    public async Task SelectLatestStableVersion_PrefersLatestStable(string[] versions, string expected)
    {
        await Assert.That(DotnetScanner.SelectLatestStableVersion(versions)).IsEqualTo(expected);
    }

    [Test]
    public async Task SelectLatestStableVersion_NullOrEmpty_ReturnsNull()
    {
        await Assert.That(DotnetScanner.SelectLatestStableVersion(null)).IsNull();
        await Assert.That(DotnetScanner.SelectLatestStableVersion([])).IsNull();
    }

    [Test]
    public async Task CheckAsync_GlobalTool_WhenNuGetHasNewerVersion_SetsLatestAndUpdateAvailable()
    {
        var handler = new StubHttpMessageHandler()
            .WithJson(ReleasesIndexPath, EmptyReleasesIndex)
            .WithJson("/v3-flatcontainer/dotnet-ef/index.json", """{ "versions": ["8.0.1", "8.0.4"] }""");
        var scanner = CreateScanner(handler);
        var record = ToolRecord("dotnet-ef", installed: "8.0.1");

        var results = await Check(scanner, record);

        await Assert.That(results.Count).IsEqualTo(1);
        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo("8.0.4");
        await Assert.That(record.UpdateAvailable).IsTrue();
    }

    [Test]
    public async Task CheckAsync_GlobalTool_WhenUpToDate_NoUpdateAvailable()
    {
        var handler = new StubHttpMessageHandler()
            .WithJson(ReleasesIndexPath, EmptyReleasesIndex)
            .WithJson("/v3-flatcontainer/dotnet-ef/index.json", """{ "versions": ["8.0.1", "8.0.4"] }""");
        var scanner = CreateScanner(handler);
        var record = ToolRecord("dotnet-ef", installed: "8.0.4");

        await Check(scanner, record);

        await Assert.That(record.App.LatestVersion).IsEqualTo("8.0.4");
        await Assert.That(record.UpdateAvailable).IsFalse();
    }

    [Test]
    public async Task CheckAsync_GlobalTool_WhenNuGetReturns404_LeavesLatestUnsetWithoutError()
    {
        var handler = new StubHttpMessageHandler()
            .WithJson(ReleasesIndexPath, EmptyReleasesIndex)
            .WithStatus("/v3-flatcontainer/ghost/index.json", HttpStatusCode.NotFound);
        var scanner = CreateScanner(handler);
        var record = ToolRecord("ghost", installed: "1.0.0");

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsNull();
        await Assert.That(record.UpdateAvailable).IsFalse();
    }

    [Test]
    public async Task CheckAsync_GlobalTool_LowercasesPackageIdInRequestPath()
    {
        var handler = new StubHttpMessageHandler()
            .WithJson(ReleasesIndexPath, EmptyReleasesIndex)
            .WithJson("/v3-flatcontainer/dotnet-ef/index.json", """{ "versions": ["9.0.0"] }""");
        var scanner = CreateScanner(handler);
        var record = ToolRecord("Dotnet-EF", installed: "8.0.0");

        await Check(scanner, record);

        await Assert.That(record.App.LatestVersion).IsEqualTo("9.0.0");
        await Assert.That(handler.Requests.Any(u => u.AbsolutePath == "/v3-flatcontainer/dotnet-ef/index.json")).IsTrue();
    }

    [Test]
    public async Task CheckAsync_Sdk_WhenChannelHasNewerVersion_SetsLatestSdk()
    {
        var handler = new StubHttpMessageHandler().WithJson(ReleasesIndexPath, """
            {
              "releases-index": [
                { "channel-version": "8.0", "latest-release": "8.0.4", "latest-sdk": "8.0.405", "latest-runtime": "8.0.4", "support-phase": "active", "releases.json": "x" }
              ]
            }
            """);
        var scanner = CreateScanner(handler);
        var record = SdkRecord("8.0.100");

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo("8.0.405");
        await Assert.That(record.UpdateAvailable).IsTrue();
    }

    [Test]
    public async Task CheckAsync_Runtime_UsesLatestRuntimeFromChannel()
    {
        var handler = new StubHttpMessageHandler().WithJson(ReleasesIndexPath, """
            {
              "releases-index": [
                { "channel-version": "8.0", "latest-release": "8.0.4", "latest-sdk": "8.0.405", "latest-runtime": "8.0.4", "support-phase": "active", "releases.json": "x" }
              ]
            }
            """);
        var scanner = CreateScanner(handler);
        var record = RuntimeRecord("8.0.1");

        await Check(scanner, record);

        await Assert.That(record.App.LatestVersion).IsEqualTo("8.0.4");
        await Assert.That(record.UpdateAvailable).IsTrue();
    }

    [Test]
    public async Task CheckAsync_Sdk_WhenChannelMissing_NoErrorAndLatestUnset()
    {
        var handler = new StubHttpMessageHandler().WithJson(ReleasesIndexPath, EmptyReleasesIndex);
        var scanner = CreateScanner(handler);
        var record = SdkRecord("8.0.100");

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsNull();
    }

    [Test]
    public async Task CheckAsync_Sdk_WhenReleasesIndexFetchFails_ReportsError()
    {
        var handler = new StubHttpMessageHandler().WithStatus(ReleasesIndexPath, HttpStatusCode.InternalServerError);
        var scanner = CreateScanner(handler);
        var record = SdkRecord("8.0.100");

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsTrue();
        await Assert.That(record.App.LatestVersion).IsNull();
    }

    [Test]
    public async Task CheckAsync_OnlyGlobalTools_DoesNotFetchReleasesIndex()
    {
        // Breaks if the releases index is fetched when no SDK or runtime needs it.
        var handler = new StubHttpMessageHandler()
            .WithJson(ReleasesIndexPath, EmptyReleasesIndex)
            .WithJson("/v3-flatcontainer/dotnet-ef/index.json", """{ "versions": ["9.0.0"] }""");
        var scanner = CreateScanner(handler);

        await Check(scanner, ToolRecord("dotnet-ef", installed: "8.0.0"));

        await Assert.That(handler.Requests.Select(u => u.AbsolutePath)).IsEquivalentTo(new[] { "/v3-flatcontainer/dotnet-ef/index.json" });
    }

    [Test]
    public async Task CheckAsync_GlobalTool_WhenNuGetFails_ReportsError()
    {
        // Breaks if a server error reads as "no such package", which the cache would keep for hours.
        var handler = new StubHttpMessageHandler()
            .WithStatus("/v3-flatcontainer/dotnet-ef/index.json", HttpStatusCode.ServiceUnavailable);
        var scanner = CreateScanner(handler);
        var record = ToolRecord("dotnet-ef", installed: "8.0.0");

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsTrue();
    }

    [Test]
    public async Task EnumerateTemplates_ListsPackagesFromNuGetOrg()
    {
        // Breaks if a template folder without a package id, or a package from a private feed, is sent to nuget.org.
        var found = await Templates("""
            {
              "Packages": [
                { "Details": { "PackageId": "Aspire.ProjectTemplates", "NuGetSource": "https://api.nuget.org/v3/index.json", "Version": "9.5.0" } },
                { "Details": { "PackageId": "Company.Templates", "NuGetSource": "https://nuget.company.test/v3/index.json", "Version": "1.0.0" } },
                { "MountPointUri": "/Users/me/my-template" },
                { "MountPointUri": "/Users/me/other-template", "Details": {} }
              ]
            }
            """);

        await Assert.That(found.Select(a => (a.Name, a.InstalledVersion))).IsEquivalentTo([("Aspire.ProjectTemplates", (string?)"9.5.0")]);
    }

    [Test]
    [Arguments(null)]
    [Arguments("not json")]
    [Arguments("{}")]
    public async Task EnumerateTemplates_WithoutReadableList_ReturnsNothing(string? json)
    {
        await Assert.That(await Templates(json)).IsEmpty();
    }

    [Test]
    public async Task CheckAsync_Template_AsksNuGetAndSharesTheToolCacheKey()
    {
        var scanner = CreateScanner(new StubHttpMessageHandler()
            .WithJson("/v3-flatcontainer/xunit.v3.templates/index.json", """{ "versions": ["4.0.0", "4.0.4", "5.0.0-pre.1"] }"""));
        var record = new AppRecord(new DiscoveredApp(scanner, "xunit.v3.templates", new AppIdentifier("Dotnet", ".NET", "Template"), AppKind.DevTool)
        {
            InstalledVersion = "4.0.0",
            Attribute = AppAttribute.DevTool,
        });

        await foreach (var (_, error) in scanner.CheckAsync([record]))
        {
            await Assert.That(error).IsFalse();
        }

        await Assert.That(record.App.LatestVersion).IsEqualTo("4.0.4");
        await Assert.That(((IScanner)scanner).GetCacheKey(record)).IsEqualTo("nuget|xunit.v3.templates");
    }

    private static async Task<List<DiscoveredApp>> Templates(string? json)
    {
        var path = Path.Combine(Path.GetTempPath(), $"apps-templates-{Guid.NewGuid():N}.json");
        try
        {
            if (json is not null)
            {
                await File.WriteAllTextAsync(path, json);
            }

            var scanner = new DotnetScanner(new StubHttpClientFactory(new StubHttpMessageHandler()), new FakeProcessRunner(), NullLogger<DotnetScanner>.Instance)
            {
                TemplatesPath = path,
            };
            var found = new List<DiscoveredApp>();
            await foreach (var app in scanner.EnumerateTemplates())
            {
                found.Add(app);
            }

            return found;
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task GetCacheKey_NamesTheChannelOrPackageOfEachRecord()
    {
        IScanner scanner = CreateScanner(new StubHttpMessageHandler());

        await Assert.That(scanner.GetCacheKey(SdkRecord("8.0.100"))).IsEqualTo("Sdk|8.0");
        await Assert.That(scanner.GetCacheKey(RuntimeRecord("8.0.1"))).IsEqualTo("Runtime|8.0");
        await Assert.That(scanner.GetCacheKey(ToolRecord("Dotnet-EF", installed: "8.0.0"))).IsEqualTo("nuget|dotnet-ef");
    }

    private const string ReleasesIndexPath = "/dotnet/release-metadata/releases-index.json";
    private const string EmptyReleasesIndex = """{ "releases-index": [] }""";

    private static DotnetScanner CreateScanner(StubHttpMessageHandler handler) =>
        new(new StubHttpClientFactory(handler), new FakeProcessRunner(), NullLogger<DotnetScanner>.Instance);

    private static AppRecord ToolRecord(string name, string installed)
    {
        var app = new DiscoveredApp(
            new FakeScanner { Name = "Dotnet" },
            name,
            new AppIdentifier("Dotnet", ".NET", "Global Tool"),
            AppKind.DevTool)
        {
            InstalledVersion = installed,
            Attribute = AppAttribute.DevTool,
        };
        return new AppRecord(app);
    }

    private static AppRecord SdkRecord(string installed)
    {
        var app = new DiscoveredApp(
            new FakeScanner { Name = "Dotnet" },
            $".NET {installed}",
            new AppIdentifier("Dotnet", ".NET", "Sdk"),
            AppKind.DevTool)
        {
            InstalledVersion = installed,
            Attribute = AppAttribute.DevTool | AppAttribute.Sdk,
        };
        return new AppRecord(app);
    }

    private static AppRecord RuntimeRecord(string installed)
    {
        var app = new DiscoveredApp(
            new FakeScanner { Name = "Dotnet" },
            "Microsoft.NETCore.App",
            new AppIdentifier("Dotnet", ".NET", "Runtime"),
            AppKind.DevTool)
        {
            InstalledVersion = installed,
            Attribute = AppAttribute.DevTool | AppAttribute.Sdk,
        };
        return new AppRecord(app);
    }

    private static async Task<List<(AppRecord App, bool Error)>> Check(DotnetScanner scanner, params AppRecord[] records)
    {
        var results = new List<(AppRecord App, bool Error)>();
        await foreach (var item in scanner.CheckAsync(records))
        {
            results.Add(item);
        }

        return results;
    }
}
