using System.Net;

using apps.Components;
using apps.Components.Python;
using apps.Tests.Fakes;

using Microsoft.Extensions.Logging.Abstractions;

namespace apps.Tests.Components;

/// <summary>
/// Covers <see cref="PythonScanner"/>: interpreters and requested packages found on disk, and their
/// update checks against stubbed python.org, endoflife.date and PyPI responses.
/// </summary>
public sealed class PythonScannerTests : IDisposable
{
    private const string PythonOrgPath = "/api/v2/downloads/release_file/";
    private const string EndOfLifePath = "/api/v1/products/python/";

    private readonly string _root = Directory.CreateTempSubdirectory("apps-python-").FullName;
    private readonly StubHttpMessageHandler _http = new();

    [Test]
    public async Task ScanAsync_ReadsPythonOrgVersionFromInfoPlist()
    {
        AddFramework("3.12", "3.12.5");
        Directory.CreateSymbolicLink(Path.Combine(_root, "framework", "Current"), Path.Combine(_root, "framework", "3.12"));

        var found = await ScanAsync();

        await Assert.That(found.Select(a => (a.Name, a.InstalledVersion))).IsEquivalentTo([("Python 3.12 (python.org)", (string?)"3.12.5")]);
    }

    [Test]
    public async Task ScanAsync_Uv_ReportsNewestPatchOfEachMinorOnce()
    {
        AddUv("cpython-3.13.9-macos-aarch64-none");
        AddUv("cpython-3.13.11-macos-aarch64-none");
        AddUv("cpython-3.12.1-macos-aarch64-none");
        AddUv("cpython-3.14.2+freethreaded-macos-aarch64-none");
        AddUv("cpython-3.15.0rc1-macos-aarch64-none");
        AddUv("pypy-3.11.13-macos-aarch64-none");
        Directory.CreateSymbolicLink(Path.Combine(_root, "uv", "cpython-3.13-macos-aarch64-none"), Path.Combine(_root, "uv", "cpython-3.13.11-macos-aarch64-none"));

        var found = await ScanAsync();

        await Assert.That(found.Select(a => (a.Name, a.InstalledVersion)))
            .IsEquivalentTo([("Python 3.13 (uv)", (string?)"3.13.11"), ("Python 3.12 (uv)", "3.12.1")]);
    }

    [Test]
    public async Task ScanAsync_ListsOnlyRequestedPackagesFromAnIndex()
    {
        AddUserPackage("3.9", "construct", "2.10.69");
        AddUserPackage("3.9", "arrow", "1.3.0", requested: false);
        AddUserPackage("3.9", "local-tool", "0.1.0", directUrl: true);

        var found = await ScanAsync();

        await Assert.That(found.Select(a => (a.Name, a.InstalledVersion))).IsEquivalentTo([("construct (3.9)", (string?)"2.10.69")]);
    }

    [Test]
    public async Task ScanAsync_SamePackageInTwoPythons_StaysTwoItems()
    {
        AddFramework("3.12", "3.12.5");
        AddUserPackage("3.9", "pip", "24.0");
        AddPackage(FrameworkSitePackages("3.12"), "pip", "24.2");

        var found = await ScanAsync();

        await Assert.That(found.Where(a => a.Name.StartsWith("pip", StringComparison.Ordinal)).Select(a => (a.Name, a.InstalledVersion)))
            .IsEquivalentTo([("pip (3.9)", (string?)"24.0"), ("pip (3.12)", "24.2")]);
    }

    [Test]
    public async Task ScanAsync_UserPackageHidesTheFrameworkCopy()
    {
        AddFramework("3.12", "3.12.5");
        AddUserPackage("3.12", "PyYAML", "6.0.3");
        AddPackage(FrameworkSitePackages("3.12"), "pyyaml", "6.0.1");

        var found = await ScanAsync();

        await Assert.That(found.Where(a => !a.Name.StartsWith("Python", StringComparison.Ordinal)).Select(a => (a.Name, a.InstalledVersion)))
            .IsEquivalentTo([("PyYAML (3.12)", (string?)"6.0.3")]);
    }

    [Test]
    public async Task ScanAsync_BrokenPackage_DoesNotStopTheOthers()
    {
        AddUserPackage("3.9", "construct", "2.10.69");
        var broken = Path.Combine(UserSitePackages("3.9"), "broken-1.0.dist-info");
        Directory.CreateDirectory(broken);
        await File.WriteAllTextAsync(Path.Combine(broken, "REQUESTED"), string.Empty);

        var found = await ScanAsync();

        await Assert.That(found.Select(a => a.Name)).IsEquivalentTo(["construct (3.9)"]);
    }

    [Test]
    public async Task IsAvailable_IsFalseWithoutAnyPython()
    {
        await Assert.That(Scanner().IsAvailable()).IsFalse();

        AddUserPackage("3.9", "pip", "24.0");

        await Assert.That(Scanner().IsAvailable()).IsTrue();
    }

    [Test]
    public async Task CheckAsync_PythonOrg_IgnoresPatchesWithoutInstallerPreReleasesAndOtherMinors()
    {
        AddFramework("3.12", "3.12.5");
        _http.WithJson(PythonOrgPath, """
                                      [
                                        { "url": "https://www.python.org/ftp/python/3.12.9/python-3.12.9-macos11.pkg" },
                                        { "url": "https://www.python.org/ftp/python/3.12.10/python-3.12.10-macos11.pkg" },
                                        { "url": "https://www.python.org/ftp/python/3.12.16/Python-3.12.16.tgz" },
                                        { "url": "https://www.python.org/ftp/python/3.13.17/python-3.13.17-macos11.pkg" },
                                        { "url": "https://www.python.org/ftp/python/3.12.0/python-3.12.0rc3-macos11.pkg" }
                                      ]
                                      """);

        var results = await CheckAsync();

        await Assert.That(results.Select(r => (r.App.App.LatestVersion, r.Error))).IsEquivalentTo([((string?)"3.12.10", false)]);
    }

    [Test]
    public async Task CheckAsync_Uv_UsesTheNewestPatchOfTheSameMinor()
    {
        AddUv("cpython-3.13.11-macos-aarch64-none");
        WithEndOfLife();

        var results = await CheckAsync();

        await Assert.That(results.Select(r => (r.App.App.LatestVersion, r.Error))).IsEquivalentTo([((string?)"3.13.18", false)]);
    }

    [Test]
    public async Task CheckAsync_Package_LatestDependsOnThePythonVersion()
    {
        AddUserPackage("3.9", "pip", "24.0");
        AddUserPackage("3.12", "pip", "24.2");
        _http.WithJson("/pypi/pip/json", """
                                         {
                                           "releases": {
                                             "26.0.1": [{ "requires_python": ">=3.9", "yanked": false }],
                                             "26.3.1": [{ "requires_python": ">=3.10", "yanked": false }]
                                           }
                                         }
                                         """);

        var results = await CheckAsync();

        await Assert.That(results.Select(r => (r.App.App.Name, r.App.App.LatestVersion)))
            .IsEquivalentTo([("pip (3.9)", (string?)"26.0.1"), ("pip (3.12)", "26.3.1")]);
    }

    [Test]
    public async Task CheckAsync_Package_AsksPyPiForTheNormalizedName()
    {
        AddUserPackage("3.9", "Typing_Extensions", "4.9.0");
        _http.WithJson("/pypi/typing-extensions/json", """{ "releases": { "4.15.0": [{ "requires_python": ">=3.9" }] } }""");

        var results = await CheckAsync();

        await Assert.That(results.Single().App.App.LatestVersion).IsEqualTo("4.15.0");
    }

    [Test]
    public async Task CheckAsync_OneFailedSource_DoesNotStopTheOthers()
    {
        AddUv("cpython-3.13.11-macos-aarch64-none");
        AddUserPackage("3.9", "pip", "24.0");
        WithEndOfLife();
        _http.WithStatus("/pypi/pip/json", HttpStatusCode.InternalServerError);

        var results = await CheckAsync();

        await Assert.That(results.Select(r => (r.App.App.Name, r.App.App.LatestVersion, r.Error)))
            .IsEquivalentTo([("Python 3.13 (uv)", (string?)"3.13.18", false), ("pip (3.9)", null, true)]);
    }

    [Test]
    public async Task PackageMissingOnPyPi_IsUncheckedNotAnError()
    {
        AddUserPackage("3.9", "private-tool", "1.0.0");

        var (record, error) = (await CheckAsync()).Single();
        Scanner().ClassifyResult(record, error);

        await Assert.That(error).IsFalse();
        await Assert.That(record.CheckFailed).IsTrue();
    }

    [Test]
    [Arguments("2.9.0.post0", "2.10.0", true)]
    [Arguments("2.9.0", "2.10.0", false)]
    public async Task ClassifyResult_InstalledVersionThatCannotBeCompared_IsUnchecked(string installed, string latest, bool isUnchecked)
    {
        AddUserPackage("3.9", "python-dateutil", installed);
        var record = new AppRecord((await ScanAsync()).Single()) { App = { LatestVersion = latest } };

        Scanner().ClassifyResult(record, error: false);

        await Assert.That(record.CheckFailed).IsEqualTo(isUnchecked);
        await Assert.That(record.HasUpdate).IsEqualTo(!isUnchecked);
    }

    [Test]
    public async Task GetCacheKey_SeparatesSourcesAndPythonVersions()
    {
        AddFramework("3.12", "3.12.5");
        AddUv("cpython-3.12.1-macos-aarch64-none");
        AddUserPackage("3.9", "uv", "0.9.0");
        AddUserPackage("3.12", "uv", "0.9.1");
        IScanner scanner = Scanner();

        var keys = (await ScanAsync()).Select(a => scanner.GetCacheKey(new AppRecord(a)) ?? string.Empty);

        await Assert.That(keys).IsEquivalentTo(["python.org|3.12", "uv|3.12", "pypi|uv|3.9", "pypi|uv|3.12"]);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private PythonScanner Scanner() =>
        new(new StubHttpClientFactory(_http), NullLogger<PythonScanner>.Instance)
        {
            FrameworkVersionsPath = Path.Combine(_root, "framework"),
            UvPythonPath = Path.Combine(_root, "uv"),
            UserLibraryPath = Path.Combine(_root, "user"),
        };

    private async Task<List<DiscoveredApp>> ScanAsync()
    {
        var found = new List<DiscoveredApp>();
        await foreach (var app in Scanner().ScanAsync())
        {
            found.Add(app);
        }

        return found;
    }

    private async Task<List<(AppRecord App, bool Error)>> CheckAsync()
    {
        var records = (await ScanAsync()).Select(a => new AppRecord(a)).ToArray();
        var results = new List<(AppRecord App, bool Error)>();
        await foreach (var result in Scanner().CheckAsync(records))
        {
            results.Add(result);
        }

        return results;
    }

    private void WithEndOfLife() =>
        _http.WithJson(EndOfLifePath, """
                                      { "result": { "releases": [
                                        { "name": "3.14", "latest": { "name": "3.14.11" } },
                                        { "name": "3.13", "latest": { "name": "3.13.18" } },
                                        { "name": "3.1", "latest": { "name": "3.1.5" } }
                                      ] } }
                                      """);

    private string UserSitePackages(string minor) => Path.Combine(_root, "user", minor, "lib", "python", "site-packages");

    private string FrameworkSitePackages(string minor) => Path.Combine(_root, "framework", minor, "lib", $"python{minor}", "site-packages");

    private void AddUv(string folder) => Directory.CreateDirectory(Path.Combine(_root, "uv", folder));

    private void AddFramework(string minor, string version)
    {
        var resources = Directory.CreateDirectory(Path.Combine(_root, "framework", minor, "Resources")).FullName;
        File.WriteAllText(Path.Combine(resources, "Info.plist"), $"""
                                                                  <?xml version="1.0" encoding="UTF-8"?>
                                                                  <plist version="0.9">
                                                                  <dict>
                                                                  	<key>CFBundleShortVersionString</key>
                                                                  	<string>{version}, (c) 2001-2023 Python Software Foundation.</string>
                                                                  	<key>CFBundleVersion</key>
                                                                  	<string>{version}</string>
                                                                  </dict>
                                                                  </plist>
                                                                  """);
    }

    private void AddUserPackage(string minor, string name, string version, bool requested = true, bool directUrl = false) =>
        AddPackage(UserSitePackages(minor), name, version, requested, directUrl);

    private static void AddPackage(string sitePackages, string name, string version, bool requested = true, bool directUrl = false)
    {
        var distInfo = Directory.CreateDirectory(Path.Combine(sitePackages, $"{name}-{version}.dist-info")).FullName;
        File.WriteAllText(Path.Combine(distInfo, "METADATA"), $"Metadata-Version: 2.1\nName: {name}\nVersion: {version}\nSummary: test\n\nName: not a header\n");
        if (requested)
        {
            File.WriteAllText(Path.Combine(distInfo, "REQUESTED"), string.Empty);
        }

        if (directUrl)
        {
            File.WriteAllText(Path.Combine(distInfo, "direct_url.json"), "{}");
        }
    }
}
