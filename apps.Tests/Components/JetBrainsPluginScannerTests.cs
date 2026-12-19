using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;

using apps.Components.JetBrains;
using apps.Tests.Fakes;

using Microsoft.Extensions.Logging.Abstractions;

namespace apps.Tests.Components;

/// <summary>
/// Covers <see cref="JetBrainsPluginScanner"/>: the <c>plugin.xml</c> descriptor parser and the
/// <c>CheckAsync</c> update-check flow against a stubbed JetBrains plugin repository.
/// </summary>
public sealed class JetBrainsPluginScannerTests
{
    [Test]
    public async Task ParsePluginXml_ReadsIdNameAndVersion()
    {
        const string xml = """
                           <idea-plugin>
                             <id>com.example.plugin</id>
                             <name>Example Plugin</name>
                             <version>1.2.3</version>
                           </idea-plugin>
                           """;
        var parsed = JetBrainsPluginScanner.ParsePluginXml(xml);

        await Assert.That(parsed.HasValue).IsTrue();
        await Assert.That(parsed!.Value.Id).IsEqualTo("com.example.plugin");
        await Assert.That(parsed.Value.Name).IsEqualTo("Example Plugin");
        await Assert.That(parsed.Value.Version).IsEqualTo("1.2.3");
        await Assert.That(parsed.Value.DisplayId).IsEqualTo("com.example.plugin");
    }

    [Test]
    public async Task ParsePluginXml_TrimsWhitespaceFromValues()
    {
        const string xml = """
                           <idea-plugin>
                             <id>  com.example.plugin  </id>
                             <name>
                               Example Plugin
                             </name>
                             <version>  4.5.6
                             </version>
                           </idea-plugin>
                           """;
        var parsed = JetBrainsPluginScanner.ParsePluginXml(xml);

        await Assert.That(parsed!.Value.Id).IsEqualTo("com.example.plugin");
        await Assert.That(parsed.Value.Name).IsEqualTo("Example Plugin");
        await Assert.That(parsed.Value.Version).IsEqualTo("4.5.6");
    }

    [Test]
    public async Task ParsePluginXml_MissingId_FallsBackToNameForDisplayId()
    {
        const string xml = """
                           <idea-plugin>
                             <name>Nameless Id Plugin</name>
                             <version>2.0.0</version>
                           </idea-plugin>
                           """;
        var parsed = JetBrainsPluginScanner.ParsePluginXml(xml);

        await Assert.That(parsed!.Value.Id).IsNull();
        await Assert.That(parsed.Value.Name).IsEqualTo("Nameless Id Plugin");
        await Assert.That(parsed.Value.DisplayId).IsEqualTo("Nameless Id Plugin");
    }

    [Test]
    public async Task ParsePluginXml_MissingVersion_YieldsNullVersion()
    {
        const string xml = """
                           <idea-plugin>
                             <id>com.example.plugin</id>
                           </idea-plugin>
                           """;
        var parsed = JetBrainsPluginScanner.ParsePluginXml(xml);

        await Assert.That(parsed!.Value.Version).IsNull();
        await Assert.That(parsed.Value.DisplayId).IsEqualTo("com.example.plugin");
    }

    [Test]
    public async Task ParsePluginXml_NeitherIdNorName_ReturnsNull()
    {
        const string xml = """
                           <idea-plugin>
                             <version>1.0.0</version>
                           </idea-plugin>
                           """;
        var parsed = JetBrainsPluginScanner.ParsePluginXml(xml);

        await Assert.That(parsed.HasValue).IsFalse();
    }

    [Test]
    public async Task ParsePluginXml_MalformedXml_Throws()
    {
        await Assert.That(() => JetBrainsPluginScanner.ParsePluginXml("not xml <"))
            .Throws<System.Xml.XmlException>();
    }

    [Test]
    [Arguments(OS.MacOS, Architecture.Arm64, "macOS", "ARM64")]
    [Arguments(OS.MacOS, Architecture.X64, "macOS", "X86_64")]
    [Arguments(OS.Windows, Architecture.Arm64, "Windows", "ARM64")]
    [Arguments(OS.Windows, Architecture.X64, "Windows", "X86_64")]
    [Arguments(OS.Windows, Architecture.X86, "Windows", "X86")]
    [Arguments(OS.Windows, Architecture.Arm, "Windows", "ARM32")]
    [Arguments(OS.Windows, Architecture.Armv6, "Windows", "ARM32")]
    [Arguments(OS.None, Architecture.Wasm, "Other", "OTHER")]
    public async Task CreateCompatibleUpdateRequest_MapsMarketplacePlatform(
        OS operatingSystem,
        Architecture architecture,
        string expectedOs,
        string expectedArchitecture)
    {
        var request = JetBrainsPluginScanner.CreateCompatibleUpdateRequest(
            "RD-262.9437.287",
            ["com.intellij.platform.daemon"],
            operatingSystem,
            architecture);

        await Assert.That(request.Os).IsEqualTo(expectedOs);
        await Assert.That(request.Arch).IsEqualTo(expectedArchitecture);
    }

    [Test]
    public async Task CreateCompatibleUpdateRequest_SerializesPlatformFilters()
    {
        var request = JetBrainsPluginScanner.CreateCompatibleUpdateRequest(
            "RD-262.9437.287",
            ["com.intellij.platform.daemon"],
            OS.MacOS,
            Architecture.Arm64);

        var json = JsonSerializer.Serialize(request, JetBrainsJsonContext.Default.JetBrainsCompatibleUpdateRequest);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        await Assert.That(root.GetProperty("build").GetString()).IsEqualTo("RD-262.9437.287");
        await Assert.That(root.GetProperty("pluginXMLIds")[0].GetString()).IsEqualTo("com.intellij.platform.daemon");
        await Assert.That(root.GetProperty("os").GetString()).IsEqualTo("macOS");
        await Assert.That(root.GetProperty("arch").GetString()).IsEqualTo("ARM64");
    }

    [Test]
    public async Task CheckAsync_NumericId_WhenRepoHasNewerVersion_SetsLatestAndUpdateAvailable()
    {
        var handler = new StubHttpMessageHandler()
            .WithJson("/api/plugins/1234/updates", """[ { "version": "2.0.0" } ]""");
        var scanner = CreateScanner(handler);
        var record = PluginRecord(scanner, name: "Example", xmlId: "1234", installed: "1.0.0");

        var results = await Check(scanner, record);

        await Assert.That(results.Count).IsEqualTo(1);
        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo("2.0.0");
        await Assert.That(record.UpdateAvailable).IsTrue();
    }

    [Test]
    public async Task CheckAsync_NumericId_DoesNotCallSearchEndpoint()
    {
        var handler = new StubHttpMessageHandler()
            .WithJson("/api/plugins/1234/updates", """[ { "version": "2.0.0" } ]""");
        var scanner = CreateScanner(handler);
        var record = PluginRecord(scanner, name: "Example", xmlId: "1234", installed: "1.0.0");

        await Check(scanner, record);

        await Assert.That(handler.Requests.Count).IsEqualTo(1);
        await Assert.That(handler.Requests[0].AbsolutePath).IsEqualTo("/api/plugins/1234/updates");
    }

    [Test]
    public async Task CheckAsync_WhenUpToDate_NoUpdateAvailable()
    {
        var handler = new StubHttpMessageHandler()
            .WithJson("/api/plugins/1234/updates", """[ { "version": "2.0.0" } ]""");
        var scanner = CreateScanner(handler);
        var record = PluginRecord(scanner, name: "Example", xmlId: "1234", installed: "2.0.0");

        await Check(scanner, record);

        await Assert.That(record.App.LatestVersion).IsEqualTo("2.0.0");
        await Assert.That(record.UpdateAvailable).IsFalse();
    }

    [Test]
    public async Task CheckAsync_XmlId_ResolvesNumericIdThenFetchesUpdates()
    {
        var handler = new StubHttpMessageHandler()
            .WithJson("/api/plugins", """{ "id": 1234 }""")
            .WithJson("/api/plugins/1234/updates", """[ { "version": "3.0.0" } ]""");
        var scanner = CreateScanner(handler);
        var record = PluginRecord(scanner, name: "Example", xmlId: "com.example.plugin", installed: "1.0.0");

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo("3.0.0");
        await Assert.That(record.UpdateAvailable).IsTrue();
    }

    [Test]
    public async Task CheckAsync_XmlId_NotFoundInSearch_LeavesLatestUnsetWithoutError()
    {
        var handler = new StubHttpMessageHandler()
            .WithJson("/api/plugins", "{ }");
        var scanner = CreateScanner(handler);
        var record = PluginRecord(scanner, name: "Example", xmlId: "com.example.plugin", installed: "1.0.0");

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsNull();
        await Assert.That(record.UpdateAvailable).IsFalse();
    }

    [Test]
    public async Task CheckAsync_XmlId_SearchReturns404_LeavesLatestUnsetWithoutError()
    {
        var handler = new StubHttpMessageHandler()
            .WithStatus("/api/plugins", HttpStatusCode.NotFound);
        var scanner = CreateScanner(handler);
        var record = PluginRecord(scanner, name: "Example", xmlId: "com.example.plugin", installed: "1.0.0");

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsNull();
    }

    [Test]
    public async Task CheckAsync_WhenUpdatesEndpointFails_ReportsError()
    {
        var handler = new StubHttpMessageHandler()
            .WithStatus("/api/plugins/1234/updates", HttpStatusCode.InternalServerError);
        var scanner = CreateScanner(handler);
        var record = PluginRecord(scanner, name: "Example", xmlId: "1234", installed: "1.0.0");

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsTrue();
        await Assert.That(record.App.LatestVersion).IsNull();
    }

    [Test]
    public async Task CheckAsync_MissingUpdateInfo_PassesThroughWithoutHttpCall()
    {
        var handler = new StubHttpMessageHandler();
        var scanner = CreateScanner(handler);
        var app = new DiscoveredApp(scanner, "Example", new AppIdentifier("JetBrains", "JetBrains", "Plugin"), AppKind.Extension)
        {
            InstalledVersion = "1.0.0",
            Attribute = AppAttribute.JetBrainsPlugin,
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
        var handler = new StubHttpMessageHandler();
        var scanner = CreateScanner(handler);

        var results = await Check(scanner);

        await Assert.That(results).IsEmpty();
        await Assert.That(handler.Requests).IsEmpty();
    }

    // Breaks if the reader skips the IDE's disabled_plugins.txt or keeps blank lines and padding.
    [Test]
    public async Task ReadDisabledPluginIds_ReadsOneIdPerLine()
    {
        var productDir = Directory.CreateTempSubdirectory("apps-jb-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(productDir, "disabled_plugins.txt"), "AngularJS\n  com.intellij.ml.llm  \n\ntslint\n");

            var ids = JetBrainsPluginScanner.ReadDisabledPluginIds(productDir);

            await Assert.That(ids.Count).IsEqualTo(3);
            await Assert.That(ids.Contains("com.intellij.ml.llm")).IsTrue();
            await Assert.That(ids.Contains("")).IsFalse();
        }
        finally
        {
            Directory.Delete(productDir, recursive: true);
        }
    }

    [Test]
    public async Task ReadDisabledPluginIds_NoFile_ReturnsEmpty()
    {
        var productDir = Directory.CreateTempSubdirectory("apps-jb-").FullName;
        try
        {
            var ids = JetBrainsPluginScanner.ReadDisabledPluginIds(productDir);

            await Assert.That(ids.Count).IsEqualTo(0);
        }
        finally
        {
            Directory.Delete(productDir, recursive: true);
        }
    }

    [Test]
    public async Task KeepInstalledProductDirs_DropsDirsWithNoInstalledIde()
    {
        var root = Path.Join("Users", "me", "Library", "Application Support", "JetBrains");
        string[] productDirs =
        [
            Path.Join(root, "Rider"),
            Path.Join(root, "Rider2026.2"),
            Path.Join(root, "Rider2026.3"),
            Path.Join(root, "Toolbox")
        ];
        var builds = new Dictionary<string, string> { ["Rider2026.3"] = "RD-263.7307.258" };

        var kept = JetBrainsPluginScanner.KeepInstalledProductDirs(productDirs, builds);

        await Assert.That(kept).IsEquivalentTo([Path.Join(root, "Rider2026.3")]);
    }

    [Test]
    public async Task KeepInstalledProductDirs_NoInstalledIdeFound_KeepsAllDirs()
    {
        var root = Path.Join("Users", "me", "Library", "Application Support", "JetBrains");
        string[] productDirs = [Path.Join(root, "Rider2026.2"), Path.Join(root, "Rider2026.3")];

        var kept = JetBrainsPluginScanner.KeepInstalledProductDirs(productDirs, new Dictionary<string, string>());

        await Assert.That(kept).IsEquivalentTo(productDirs);
    }

    [Test]
    public async Task GetCacheKey_IncludesTheOwningIdeBuild()
    {
        // Breaks if the key leaves out the build: after an IDE upgrade the old compatible version would be served.
        var scanner = new JetBrainsPluginScanner(new StubHttpClientFactory(new StubHttpMessageHandler()), NullLogger<JetBrainsPluginScanner>.Instance)
        {
            Builds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Rider2026.3"] = "RD-263.100" },
        };
        var owned = PluginRecord(scanner, name: "Example", xmlId: "org.example", installed: "1.0.0");
        owned.App.OwnerId = "Rider2026.3";
        var orphan = PluginRecord(scanner, name: "Example", xmlId: "org.example", installed: "1.0.0");
        IScanner keys = scanner;

        await Assert.That(keys.GetCacheKey(owned)).IsEqualTo("RD-263.100|org.example");
        await Assert.That(keys.GetCacheKey(orphan)).IsEqualTo("|org.example");
    }

    // Breaks if the scanner reports a user-dir copy that the IDE ignores because its own bundled copy is newer.
    [Test]
    public async Task ReadLoadedPluginAsync_BundledCopyIsNewer_ReportsBundledVersion()
    {
        var root = Directory.CreateTempSubdirectory("apps-jb-").FullName;
        try
        {
            var userDir = await WritePluginXml(Path.Join(root, "user", "clouds-docker-impl"), "Docker", "263.8311.42");
            var bundledDir = await WritePluginXml(Path.Join(root, "bundled", "clouds-docker-impl"), "Docker", "263.9005.99");

            var app = await CreateScanner(new StubHttpMessageHandler()).ReadLoadedPluginAsync(userDir, bundledDir);

            await Assert.That(app!.InstalledVersion).IsEqualTo("263.9005.99");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Breaks if the bundled copy always wins: a plugin updated from the marketplace overrides the bundled one.
    [Test]
    public async Task ReadLoadedPluginAsync_UserCopyIsNewer_ReportsUserVersion()
    {
        var root = Directory.CreateTempSubdirectory("apps-jb-").FullName;
        try
        {
            var userDir = await WritePluginXml(Path.Join(root, "user", "aspire-plugin"), "me.rafaelldi.aspire", "2.10.4");
            var bundledDir = await WritePluginXml(Path.Join(root, "bundled", "aspire-plugin"), "me.rafaelldi.aspire", "2.9.7");

            var app = await CreateScanner(new StubHttpMessageHandler()).ReadLoadedPluginAsync(userDir, bundledDir);

            await Assert.That(app!.InstalledVersion).IsEqualTo("2.10.4");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Breaks if a bundled plugin that only shares the folder name replaces the installed plugin.
    [Test]
    public async Task ReadLoadedPluginAsync_BundledCopyHasOtherId_ReportsUserPlugin()
    {
        var root = Directory.CreateTempSubdirectory("apps-jb-").FullName;
        try
        {
            var userDir = await WritePluginXml(Path.Join(root, "user", "markdown"), "com.example.markdown", "1.0.0");
            var bundledDir = await WritePluginXml(Path.Join(root, "bundled", "markdown"), "org.intellij.plugins.markdown", "263.9005.99");

            var app = await CreateScanner(new StubHttpMessageHandler()).ReadLoadedPluginAsync(userDir, bundledDir);

            await Assert.That(app!.UpdateInfo).IsEqualTo("com.example.markdown");
            await Assert.That(app.InstalledVersion).IsEqualTo("1.0.0");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task CheckAsync_PluginNotOnMarketplace_LabelsItAndSkipsCache()
    {
        // Breaks if a plugin the Marketplace does not know (404) still counts as unchecked, or if its
        // label is cached away: a cache hit would show it as up to date without the label.
        var handler = new StubHttpMessageHandler()
            .WithJson("/api/search/compatibleUpdates", "[]")
            .WithStatus("/api/plugins", HttpStatusCode.NotFound);
        var record = OwnedPluginRecord(handler, out var scanner);

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.CheckFailed).IsFalse();
        await Assert.That(record.SkipCache).IsTrue();
        await Assert.That(record.NoSourceReason).IsEqualTo("not on Marketplace");
    }

    [Test]
    public async Task CheckAsync_ListedPluginWithNoCompatibleVersion_StaysUnchecked()
    {
        // Breaks if a plugin the Marketplace lists is labelled as missing from it.
        var handler = new StubHttpMessageHandler()
            .WithJson("/api/search/compatibleUpdates", "[]")
            .WithJson("/api/plugins", """{ "id": 42 }""");
        var record = OwnedPluginRecord(handler, out var scanner);

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.CheckFailed).IsTrue();
        await Assert.That(record.NoSourceReason).IsNull();
    }

    private static async Task<string> WritePluginXml(string pluginDir, string id, string version)
    {
        Directory.CreateDirectory(Path.Join(pluginDir, "META-INF"));
        await File.WriteAllTextAsync(
            Path.Join(pluginDir, "META-INF", "plugin.xml"),
            $"<idea-plugin><id>{id}</id><version>{version}</version></idea-plugin>");
        return pluginDir;
    }

    private static AppRecord OwnedPluginRecord(StubHttpMessageHandler handler, out JetBrainsPluginScanner scanner)
    {
        scanner = new JetBrainsPluginScanner(new StubHttpClientFactory(handler), NullLogger<JetBrainsPluginScanner>.Instance)
        {
            Builds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Rider2026.3"] = "RD-263.100" },
        };
        var record = PluginRecord(scanner, name: "tbe-intellij-plugin", xmlId: "tbe-intellij-plugin", installed: "2026.1.6.149-ij263");
        record.App.OwnerId = "Rider2026.3";
        return record;
    }

    private static JetBrainsPluginScanner CreateScanner(StubHttpMessageHandler handler) =>
        new(new StubHttpClientFactory(handler), NullLogger<JetBrainsPluginScanner>.Instance);

    private static AppRecord PluginRecord(
        JetBrainsPluginScanner scanner,
        string name,
        string xmlId,
        string installed)
    {
        var app = new DiscoveredApp(scanner, name, new AppIdentifier("JetBrains", "JetBrains", "Plugin"), AppKind.Extension)
        {
            PackageId = xmlId,
            InstalledVersion = installed,
            Attribute = AppAttribute.JetBrainsPlugin,
            UpdateInfo = xmlId,
        };
        return new AppRecord(app);
    }

    private static async Task<List<(AppRecord App, bool Error)>> Check(
        JetBrainsPluginScanner scanner,
        params AppRecord[] records)
    {
        var results = new List<(AppRecord App, bool Error)>();
        await foreach (var item in scanner.CheckAsync(records))
        {
            results.Add(item);
        }

        return results;
    }
}
