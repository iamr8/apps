using System.Net;

using apps.Components.MacOs;
using apps.Tests.Fakes;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace apps.Tests.Components;

/// <summary>
/// Covers <see cref="MacApplicationsScanner"/>: the pure parsing/normalization seams
/// (App Store page version extraction, Homebrew token derivation,
/// plist-string normalization, <c>brew info</c> JSON parsing) and the <c>CheckAsync</c>
/// update-check flow against stubbed iTunes, Sparkle, and Homebrew endpoints.
/// </summary>
public sealed class MacApplicationsScannerTests
{
    [Test]
    [Arguments("Visual Studio Code", "visual-studio-code")]
    [Arguments("1Password", "1password")]
    [Arguments("Google Chrome", "google-chrome")]
    [Arguments("Foo_Bar", "foo-bar")]
    [Arguments("Trailing Space ", "trailing-space")]
    public async Task CreateToken_NormalizesToHomebrewStyle(string appName, string expected)
    {
        await Assert.That(MacApplicationsScanner.CreateToken(appName)).IsEqualTo(expected);
    }

    [Test]
    public async Task CaskTokenCandidates_PrefersBundleFolderNameOverDisplayName()
    {
        // VS Code's display name "Code" derives the wrong token; the bundle folder "Visual Studio
        // Code" resolves the real cask, so it must be tried first.
        var candidates = MacApplicationsScanner.CaskTokenCandidates("Code", "/Applications/Visual Studio Code.app").ToArray();

        await Assert.That(candidates.Length).IsEqualTo(2);
        await Assert.That(candidates[0]).IsEqualTo("visual-studio-code");
        await Assert.That(candidates[1]).IsEqualTo("code");
    }

    [Test]
    public async Task CaskTokenCandidates_NamesAgree_YieldsSingleDistinctToken()
    {
        var candidates = MacApplicationsScanner.CaskTokenCandidates("Rider", "/Applications/Rider.app").ToArray();

        await Assert.That(candidates.Length).IsEqualTo(1);
        await Assert.That(candidates[0]).IsEqualTo("rider");
    }

    [Test]
    public async Task CaskTokenCandidates_NoPath_UsesDisplayNameOnly()
    {
        var candidates = MacApplicationsScanner.CaskTokenCandidates("Slack", null).ToArray();

        await Assert.That(candidates.Length).IsEqualTo(1);
        await Assert.That(candidates[0]).IsEqualTo("slack");
    }

    [Test]
    public async Task FuzzyCaskCandidates_VendorPrefix_ReturnsCatalogToken()
    {
        // "Gemini" derives "gemini" (a different app's cask); the real Google cask is "google-gemini".
        string[] names = ["gemini", "google-gemini", "supertuxkart"];

        var candidates = MacApplicationsScanner.FuzzyCaskCandidates(["gemini"], names, 6);

        await Assert.That(candidates.Length).IsEqualTo(1);
        await Assert.That(candidates[0]).IsEqualTo("google-gemini");
    }

    [Test]
    public async Task FuzzyCaskCandidates_SuffixVariants_RankClosestFirst()
    {
        string[] names = ["github", "github-copilot-app", "github-copilot-for-xcode"];

        var candidates = MacApplicationsScanner.FuzzyCaskCandidates(["github-copilot"], names, 6);

        await Assert.That(candidates.Length).IsEqualTo(2);
        await Assert.That(candidates[0]).IsEqualTo("github-copilot-app");
        await Assert.That(candidates[1]).IsEqualTo("github-copilot-for-xcode");
    }

    [Test]
    public async Task FuzzyCaskCandidates_SkipsPreReleaseChannelVariants()
    {
        // A "-beta" / "-insiders" cask is a separate channel that may share the stable bundle id;
        // fuzzy must not surface it, or a stable install would be reported outdated against the beta.
        string[] names = ["foo", "foo-beta", "visual-studio-code", "visual-studio-code-insiders"];

        var foo = MacApplicationsScanner.FuzzyCaskCandidates(["foo"], names, 6);
        var vsc = MacApplicationsScanner.FuzzyCaskCandidates(["visual-studio-code"], names, 6);

        await Assert.That(foo.Length).IsEqualTo(0);
        await Assert.That(vsc.Contains("visual-studio-code-insiders")).IsFalse();
    }

    [Test]
    public async Task FuzzyCaskCandidates_ExcludesExactAndNonSegmentMatches_RespectsCap()
    {
        string[] names = ["slack", "slackcat", "slack-cli", "slack-beta"];

        var candidates = MacApplicationsScanner.FuzzyCaskCandidates(["slack"], names, 1);

        await Assert.That(candidates.Length).IsEqualTo(1);
        await Assert.That(candidates.Contains("slack")).IsFalse();    // exact token already tried directly
        await Assert.That(candidates.Contains("slackcat")).IsFalse(); // "slack" is not a whole segment of "slackcat"
    }

    [Test]
    public async Task Normalize_TrimsAndStripsLeftToRightMark()
    {
        await Assert.That(MacApplicationsScanner.Normalize("  Pages‎  ")).IsEqualTo("Pages");
    }

    [Test]
    public async Task Normalize_Null_ReturnsNull()
    {
        await Assert.That(MacApplicationsScanner.Normalize(null)).IsNull();
    }

    [Test]
    public async Task ExtractMostRecentVersion_ReadsPrimarySubtitleVersion()
    {
        const string html = """
                            <html><body>
                            <script type="application/json" id="serialized-server-data">[{"data":{"primarySubtitle":"Version 4.2.1"}}]</script>
                            </body></html>
                            """;
        await Assert.That(MacApplicationsScanner.ExtractMostRecentVersion(html)).IsEqualTo("4.2.1");
    }

    [Test]
    public async Task ExtractMostRecentVersion_NoServerDataBlob_ReturnsNull()
    {
        await Assert.That(MacApplicationsScanner.ExtractMostRecentVersion("<html></html>")).IsNull();
    }

    [Test]
    public async Task ExtractMostRecentVersion_NoVersionInSubtitle_ReturnsNull()
    {
        const string html = """<script id="serialized-server-data">{"primarySubtitle":"Bug fixes"}</script>""";
        await Assert.That(MacApplicationsScanner.ExtractMostRecentVersion(html)).IsNull();
    }

    [Test]
    public async Task ParseBrewInfo_ReadsFormulaeAndCasks()
    {
        const string json = """
                            {
                              "formulae": [
                                {
                                  "name": "wget",
                                  "full_name": "wget",
                                  "desc": "Internet file retriever",
                                  "versions": { "stable": "1.25.0" },
                                  "installed": [ { "version": "1.24.5" } ]
                                }
                              ],
                              "casks": [
                                {
                                  "token": "chatgpt",
                                  "name": [ "ChatGPT" ],
                                  "desc": "OpenAI desktop app",
                                  "version": "1.2.0",
                                  "installed": "1.1.0"
                                }
                              ]
                            }
                            """;
        var info = MacApplicationsScanner.ParseBrewInfo(json, success: true);

        await Assert.That(info).IsNotNull();
        await Assert.That(info!.Formulae.Length).IsEqualTo(1);
        await Assert.That(info.Formulae[0].Name).IsEqualTo("wget");
        await Assert.That(info.Formulae[0].LatestVersion.StableVersion).IsEqualTo("1.25.0");
        await Assert.That(info.Formulae[0].IsOutdated).IsTrue();
        await Assert.That(info.Casks.Length).IsEqualTo(1);
        await Assert.That(info.Casks[0].Token).IsEqualTo("chatgpt");
        await Assert.That(info.Casks[0].LatestVersion).IsEqualTo("1.2.0");
    }

    [Test]
    public async Task ScanAsync_StartsBrewInfoWithoutWaitingForAppDiscovery()
    {
        // Breaks if brew info starts only after every app bundle is read: the wait inside the loop then times out.
        var root = Path.Combine(Path.GetTempPath(), $"apps-root-{Guid.NewGuid():N}");
        var contents = Directory.CreateDirectory(Path.Combine(root, "Slow.app", "Contents")).FullName;
        await File.WriteAllTextAsync(Path.Combine(contents, "Info.plist"), """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
              <key>CFBundleName</key><string>Slow</string>
              <key>CFBundleIdentifier</key><string>com.example.slow</string>
              <key>CFBundleShortVersionString</key><string>1.0</string>
            </dict></plist>
            """);
        var runner = new BrewInfoOrderRunner();
        var scanner = new MacApplicationsScanner(
            new PlistReader(NullLogger<PlistReader>.Instance),
            runner,
            new StubHttpClientFactory(new StubHttpMessageHandler()),
            NullLogger<MacApplicationsScanner>.Instance)
        {
            BrewExecutablePath = "/opt/homebrew/bin/brew",
            AppRoots = new Dictionary<string, bool> { [root] = false },
        };

        try
        {
            var sawApp = false;
            await foreach (var app in scanner.ScanAsync())
            {
                if (app.Name == "Slow")
                {
                    sawApp = true;
                    await runner.BrewInfoStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }

            await Assert.That(sawApp).IsTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task ParseBrewInfo_CommandFailed_ReturnsNull()
    {
        await Assert.That(MacApplicationsScanner.ParseBrewInfo("{}", success: false)).IsNull();
    }

    [Test]
    public async Task ParseBrewInfo_EmptyOutput_ReturnsNull()
    {
        await Assert.That(MacApplicationsScanner.ParseBrewInfo("   ", success: true)).IsNull();
    }

    [Test]
    public async Task ParseBrewInfo_MalformedJson_Throws()
    {
        await Assert.That(() => MacApplicationsScanner.ParseBrewInfo("not json", success: true))
            .Throws<System.Text.Json.JsonException>();
    }

    [Test]
    public async Task CheckAsync_AppStoreApp_NewerVersion_SetsLatestAndUpdateAvailable()
    {
        var handler = new StubHttpMessageHandler()
            .WithJson("/lookup", """{ "resultCount": 1, "results": [ { "kind": "mac-software", "version": "3.0.0" } ] }""");
        var scanner = CreateScanner(handler);
        var record = AppStoreRecord(scanner, "Numbers", bundleId: "com.apple.iWork.Numbers", installed: "2.0.0");

        var results = await Check(scanner, record);

        await Assert.That(results.Count).IsEqualTo(1);
        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo("3.0.0");
        await Assert.That(record.UpdateAvailable).IsTrue();
    }

    [Test]
    public async Task CheckAsync_AppStoreApp_UpToDate_NoUpdateAvailable()
    {
        var handler = new StubHttpMessageHandler()
            .WithJson("/lookup", """{ "resultCount": 1, "results": [ { "kind": "mac-software", "version": "2.0.0" } ] }""");
        var scanner = CreateScanner(handler);
        var record = AppStoreRecord(scanner, "Numbers", bundleId: "com.apple.iWork.Numbers", installed: "2.0.0");

        await Check(scanner, record);

        await Assert.That(record.App.LatestVersion).IsEqualTo("2.0.0");
        await Assert.That(record.UpdateAvailable).IsFalse();
    }

    [Test]
    public async Task CheckAsync_AppStoreApp_NoResults_LeavesLatestUnset()
    {
        var handler = new StubHttpMessageHandler()
            .WithJson("/lookup", """{ "resultCount": 0, "results": [] }""");
        var scanner = CreateScanner(handler);
        var record = AppStoreRecord(scanner, "Ghost", bundleId: "com.ghost.app", installed: "1.0.0");

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsNull();
        await Assert.That(record.UpdateAvailable).IsFalse();
    }

    [Test]
    public async Task CheckAsync_AppStoreApp_LookupFails_LooksUpToDateButIsNotCacheable()
    {
        // Breaks if a failed iTunes lookup becomes an error (e0e1764 keeps it quiet) or becomes cacheable.
        var handler = new StubHttpMessageHandler().WithStatus("/lookup", HttpStatusCode.ServiceUnavailable);
        var scanner = CreateScanner(handler);
        var record = AppStoreRecord(scanner, "Numbers", bundleId: "com.apple.iWork.Numbers", installed: "2.0.0");

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.SkipCache).IsTrue();
    }

    [Test]
    public async Task CheckAsync_IosOnlyApp_StorePageFails_IsNotCacheable()
    {
        // Breaks if a failed App Store page request is cached as "no Mac version".
        var handler = new StubHttpMessageHandler()
            .WithJson("/lookup", """{ "resultCount": 1, "results": [ { "kind": "software", "version": "5.0", "trackId": 123 } ] }""")
            .WithStatus("/us/app/id123", HttpStatusCode.ServiceUnavailable);
        var scanner = CreateScanner(handler);
        var record = AppStoreRecord(scanner, "Game", bundleId: "com.example.game", installed: "4.0");

        await Check(scanner, record);

        await Assert.That(record.SkipCache).IsTrue();
    }

    [Test]
    public async Task CheckAsync_AppStoreApp_NoResults_IsCacheable()
    {
        var handler = new StubHttpMessageHandler()
            .WithJson("/lookup", """{ "resultCount": 0, "results": [] }""");
        var scanner = CreateScanner(handler);
        var record = AppStoreRecord(scanner, "Ghost", bundleId: "com.ghost.app", installed: "1.0.0");

        await Check(scanner, record);

        await Assert.That(record.SkipCache).IsFalse();
    }

    [Test]
    public async Task CheckAsync_SparkleFeed_NewerVersion_SetsLatestAndBuild()
    {
        const string feed = """
                            <?xml version="1.0"?>
                            <rss xmlns:sparkle="http://www.andymatuschak.org/xml-namespaces/sparkle">
                              <channel>
                                <item>
                                  <enclosure url="https://x/y.zip" sparkle:shortVersionString="5.1" sparkle:version="510" />
                                </item>
                              </channel>
                            </rss>
                            """;
        var handler = new StubHttpMessageHandler().WithJson("/appcast.xml", feed);
        var scanner = CreateScanner(handler);
        var record = SparkleRecord(scanner, "Widget", "https://stub.test/appcast.xml", installed: "5.0");

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo("5.1");
        await Assert.That(record.App.LatestBuildNumber).IsEqualTo("510");
        await Assert.That(record.UpdateAvailable).IsTrue();
    }

    [Test]
    public async Task CheckAsync_SparkleFeed_HttpError_ReportsError()
    {
        var handler = new StubHttpMessageHandler().WithStatus("/appcast.xml", HttpStatusCode.InternalServerError);
        var scanner = CreateScanner(handler);
        var record = SparkleRecord(scanner, "Widget", "https://stub.test/appcast.xml", installed: "5.0");

        var results = await Check(scanner, record);

        await Assert.That(results.Any(r => r.App == record && r.Error)).IsTrue();
        await Assert.That(record.App.LatestVersion).IsNull();
    }

    [Test]
    public async Task CheckAsync_HomebrewCask_MatchesArtifactPath_SetsLatest()
    {
        const string caskJson = """
                               {
                                 "token": "chatgpt",
                                 "name": [ "ChatGPT" ],
                                 "desc": "OpenAI app",
                                 "version": "1.5.0",
                                 "artifacts": [ { "app": [ "ChatGPT.app" ], "target": "/Applications/ChatGPT.app" } ]
                               }
                               """;
        var handler = new StubHttpMessageHandler().WithJson("/api/cask/chatgpt.json", caskJson);
        var scanner = CreateScanner(handler);
        var record = CaskRecord(scanner, "ChatGPT", path: "/Applications/ChatGPT.app", installed: "1.4.0");

        var results = await Check(scanner, record);

        await Assert.That(results.Count).IsEqualTo(1);
        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo("1.5.0");
        await Assert.That(record.App.Description).IsEqualTo("OpenAI app");
        await Assert.That(record.UpdateAvailable).IsTrue();
    }

    [Test]
    public async Task CheckAsync_HomebrewCask_DoesNotWaitForSlowFirstPassOfOtherApps()
    {
        // Breaks if the Homebrew lookups start only after every app's first pass ends:
        // the cask result would then wait for the held Sparkle feed.
        const string caskJson = """
                               {
                                 "token": "chatgpt",
                                 "name": [ "ChatGPT" ],
                                 "desc": "OpenAI app",
                                 "version": "1.5.0",
                                 "artifacts": [ { "app": [ "ChatGPT.app" ], "target": "/Applications/ChatGPT.app" } ]
                               }
                               """;
        var release = new TaskCompletionSource();
        var handler = new StubHttpMessageHandler()
            .WithJson("/api/cask/chatgpt.json", caskJson)
            .WithHeld("/appcast.xml", release.Task);
        var scanner = CreateScanner(handler);
        var slow = SparkleRecord(scanner, "Widget", "https://stub.test/appcast.xml", installed: "5.0");
        var cask = CaskRecord(scanner, "ChatGPT", path: "/Applications/ChatGPT.app", installed: "1.4.0");

        var results = scanner.CheckAsync([slow, cask]).GetAsyncEnumerator();
        var next = results.MoveNextAsync().AsTask();
        try
        {
            var finished = await Task.WhenAny(next, Task.Delay(TimeSpan.FromSeconds(5)));

            await Assert.That(finished).IsSameReferenceAs(next);
            await Assert.That(results.Current.App).IsSameReferenceAs(cask);
            await Assert.That(cask.App.LatestVersion).IsEqualTo("1.5.0");
        }
        finally
        {
            release.TrySetResult();
            if (await next)
            {
                while (await results.MoveNextAsync())
                {
                }
            }

            await results.DisposeAsync();
        }
    }

    [Test]
    public async Task GetCacheKey_ElectronAppWithoutUpdateFeed_UsesItsOwnCaskKey()
    {
        // Breaks if Electron apps without a feed share one "electron|" key: the last app checked then
        // overwrites the cached latest version of all the others.
        var scanner = CreateScanner(new StubHttpMessageHandler());
        AppRecord Electron(string name, string bundleId) => new(new DiscoveredApp(scanner, name, new AppIdentifier("Application", "Application"), AppKind.App)
        {
            InstalledVersion = "1.0",
            Path = $"/Applications/{name}.app",
            BundleId = bundleId,
            Attribute = AppAttribute.App | AppAttribute.ElectronApp,
        });

        await Assert.That(scanner.GetCacheKey(Electron("ChatGPT", "com.openai.chat"))).IsEqualTo("cask|/Applications/ChatGPT.app|com.openai.chat");
        await Assert.That(scanner.GetCacheKey(Electron("Claude", "com.anthropic.claudefordesktop"))).IsEqualTo("cask|/Applications/Claude.app|com.anthropic.claudefordesktop");
    }

    [Test]
    public async Task GetCacheKey_NamesTheUpdateSourceOfEachCheckPath()
    {
        // Breaks if a key misses its source (two apps would share a result) or if an app already
        // resolved at scan time is cached.
        var scanner = CreateScanner(new StubHttpMessageHandler());
        IScanner keys = scanner;
        var sparkle = SparkleRecord(scanner, "Widget", "https://x.test/appcast.xml", installed: "5.0");
        var appStore = AppStoreRecord(scanner, "Pages", "com.apple.iWork.Pages", installed: "14.0");
        var cask = CaskRecord(scanner, "ChatGPT", path: "/Applications/ChatGPT.app", installed: "1.4.0");
        cask.App.BundleId = "com.openai.chat";
        var electron = new AppRecord(new DiscoveredApp(scanner, "Bruno", new AppIdentifier("Application", "Application"), AppKind.App)
        {
            InstalledVersion = "2.0",
            UpdateInfo = "github:usebruno/bruno",
            Attribute = AppAttribute.App | AppAttribute.ElectronApp,
        });
        var manual = new AppRecord(ScannedBundle(scanner, "Tool", path: "/Applications/Tool.app", installed: "1.0"));
        var brewFormula = new AppRecord(new DiscoveredApp(scanner, "jq", new AppIdentifier("Application", "Library", "Formula"), AppKind.Package)
        {
            InstalledVersion = "1.7",
            LatestVersion = "1.7.1",
            Attribute = AppAttribute.Library | AppAttribute.HomebrewFormula,
        });

        await Assert.That(keys.GetCacheKey(sparkle)).IsEqualTo("sparkle|https://x.test/appcast.xml");
        await Assert.That(keys.GetCacheKey(appStore)).IsEqualTo("itunes|com.apple.iWork.Pages");
        await Assert.That(keys.GetCacheKey(cask)).IsEqualTo("cask|/Applications/ChatGPT.app|com.openai.chat");
        await Assert.That(keys.GetCacheKey(electron)).IsEqualTo("electron|github:usebruno/bruno");
        await Assert.That(keys.GetCacheKey(manual)).IsEqualTo("cask|/Applications/Tool.app|");
        await Assert.That(keys.GetCacheKey(brewFormula)).IsNull();
    }

    [Test]
    public async Task CheckAsync_HomebrewCask_NotFound_LeavesUnresolvedWithoutError()
    {
        var handler = new StubHttpMessageHandler().WithStatus("/api/cask/ghostcask.json", HttpStatusCode.NotFound);
        var scanner = CreateScanner(handler);
        var record = CaskRecord(scanner, "GhostCask", path: "/Applications/GhostCask.app", installed: "1.0.0");

        var results = await Check(scanner, record);

        await Assert.That(results.Count).IsEqualTo(1);
        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsNull();
    }

    [Test]
    public async Task CheckAsync_HomebrewCask_ServerError_ReportsError()
    {
        // Breaks if a failed Homebrew request reads as "no cask", which the cache would keep for hours.
        var handler = new StubHttpMessageHandler().WithStatus("/api/cask/ghostcask.json", HttpStatusCode.ServiceUnavailable);
        var scanner = CreateScanner(handler);
        var record = CaskRecord(scanner, "GhostCask", path: "/Applications/GhostCask.app", installed: "1.0.0");

        var results = await Check(scanner, record);

        await Assert.That(results.Count).IsEqualTo(1);
        await Assert.That(results[0].Error).IsTrue();
    }

    [Test]
    public async Task CheckAsync_HomebrewCask_BundleTokenMisses_FallsBackToDisplayNameToken()
    {
        const string caskJson = """
                               {
                                 "token": "chatgpt",
                                 "name": [ "ChatGPT" ],
                                 "desc": "OpenAI app",
                                 "version": "1.5.0",
                                 "artifacts": [ { "app": [ "ChatGPT.app" ], "target": "/Applications/ChatGPT Beta.app" } ]
                               }
                               """;
        // Bundle folder "ChatGPT Beta" → chatgpt-beta (missing); display name "ChatGPT" → chatgpt (hits).
        var handler = new StubHttpMessageHandler()
            .WithStatus("/api/cask/chatgpt-beta.json", HttpStatusCode.NotFound)
            .WithJson("/api/cask/chatgpt.json", caskJson);
        var scanner = CreateScanner(handler);
        var record = CaskRecord(scanner, "ChatGPT", path: "/Applications/ChatGPT Beta.app", installed: "1.4.0");

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo("1.5.0");
    }

    [Test]
    public async Task CheckAsync_HomebrewCask_TokenResolvesToUnrelatedApp_StaysUnresolved()
    {
        // The "gemini" cask is a different app (MacPaw's "Gemini 2"); its artifacts do not resolve
        // to our Google Gemini bundle, so the version must be rejected rather than misreported.
        const string caskJson = """
                               {
                                 "token": "gemini",
                                 "name": [ "Gemini" ],
                                 "desc": "Duplicate file finder",
                                 "version": "2.10.1",
                                 "artifacts": [ { "app": [ "Gemini 2.app" ], "target": "/Applications/Gemini 2.app" } ]
                               }
                               """;
        var handler = new StubHttpMessageHandler().WithJson("/api/cask/gemini.json", caskJson);
        var scanner = CreateScanner(handler);
        var record = CaskRecord(scanner, "Gemini", path: "/Applications/Gemini.app", installed: "1.0.0");

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsNull();
    }

    [Test]
    public async Task CheckAsync_HomebrewCask_FuzzyResolvesVendorPrefixedToken()
    {
        // Derived token "gemini" fetches an unrelated cask (MacPaw's Gemini 2) that fails verification;
        // fuzzy matching against the cask-name list finds "google-gemini", confirmed by the bundle path.
        const string wrongCask = """
                                {
                                  "token": "gemini",
                                  "name": [ "Gemini" ],
                                  "desc": "Duplicate file finder",
                                  "version": "2.10.1",
                                  "artifacts": [ { "app": [ "Gemini 2.app" ], "target": "/Applications/Gemini 2.app" } ]
                                }
                                """;
        const string googleCask = """
                                {
                                  "token": "google-gemini",
                                  "name": [ "Google Gemini" ],
                                  "desc": "Google Gemini desktop",
                                  "version": "1.111.1.839",
                                  "artifacts": [ { "app": [ "Gemini.app" ], "target": "/Applications/Gemini.app" } ]
                                }
                                """;
        var handler = new StubHttpMessageHandler()
            .WithJson("/api/cask/gemini.json", wrongCask)
            .WithJson("/api/cask/google-gemini.json", googleCask);
        var scanner = CreateScanner(handler, caskTokenNames: ["gemini", "google-gemini", "supertuxkart"]);
        var record = CaskRecord(scanner, "Gemini", path: "/Applications/Gemini.app", installed: "1.0.0");

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo("1.111.1.839");
    }

    [Test]
    public async Task CheckAsync_AlreadyResolved_PassesThroughWithoutHttpCall()
    {
        var handler = new StubHttpMessageHandler();
        var scanner = CreateScanner(handler);
        var app = new DiscoveredApp(scanner, "Resolved", new AppIdentifier("Application", "Application", "Homebrew"), AppKind.App)
        {
            InstalledVersion = "1.0.0",
            LatestVersion = "2.0.0",
            Attribute = AppAttribute.None,
        };
        var record = new AppRecord(app);

        var results = await Check(scanner, record);

        await Assert.That(results.Count).IsEqualTo(1);
        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(handler.Requests).IsEmpty();
        await Assert.That(record.App.LatestVersion).IsEqualTo("2.0.0");
    }

    [Test]
    public async Task CheckAsync_ManuallyInstalledApp_NoUpdateMethod_IsUnresolved()
    {
        var handler = new StubHttpMessageHandler();
        var scanner = CreateScanner(handler);
        var app = new DiscoveredApp(scanner, "Manual", new AppIdentifier("Application", "Application"), AppKind.App)
        {
            InstalledVersion = "1.0.0",
            Path = "/Applications/Manual.app",
            Attribute = AppAttribute.App | AppAttribute.MacApp,
        };
        var record = new AppRecord(app);

        var results = await Check(scanner, record);

        await Assert.That(results.Count).IsEqualTo(1);
        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsNull();
    }

    [Test]
    [Arguments("com.apple.Safari", "macOS")]
    [Arguments("com.apple.appleseed.FeedbackAssistant", "macOS")]
    [Arguments("com.applesoft.tool", null)]
    [Arguments("com.example.app", null)]
    [Arguments(null, null)]
    public async Task ResolveManagedBy_ByBundleId(string? bundleId, string? expected)
    {
        await Assert.That(MacApplicationsScanner.ResolveManagedBy(bundleId, "/nonexistent/App.app")).IsEqualTo(expected);
    }

    [Test]
    public async Task ResolveManagedBy_OnlyExecutableLinksOutsideBundle_ReturnsLinkTarget()
    {
        var root = Directory.CreateTempSubdirectory("apps-shim-").FullName;
        try
        {
            var target = Path.Combine(root, "bin", "tool");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllTextAsync(target, "#!/bin/sh");
            var bundle = Path.Combine(root, "Tool.app");
            var macOs = Directory.CreateDirectory(Path.Combine(bundle, "Contents", "MacOS")).FullName;
            File.CreateSymbolicLink(Path.Combine(macOs, "tool"), target);

            await Assert.That(MacApplicationsScanner.ResolveManagedBy("com.example.tool", bundle)).IsEqualTo(target);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    [Arguments("inside")]
    [Arguments("regular")]
    [Arguments("two-entries")]
    public async Task ResolveManagedBy_ExecutableNotAShimToOutside_ReturnsNull(string layout)
    {
        var root = Directory.CreateTempSubdirectory("apps-shim-").FullName;
        try
        {
            var bundle = Path.Combine(root, "Tool.app");
            var contents = Path.Combine(bundle, "Contents");
            var macOs = Directory.CreateDirectory(Path.Combine(contents, "MacOS")).FullName;
            var outside = Path.Combine(root, "tool");
            await File.WriteAllTextAsync(outside, "#!/bin/sh");
            switch (layout)
            {
                case "inside":
                    var real = Path.Combine(contents, "Resources", "tool");
                    Directory.CreateDirectory(Path.GetDirectoryName(real)!);
                    await File.WriteAllTextAsync(real, "#!/bin/sh");
                    File.CreateSymbolicLink(Path.Combine(macOs, "tool"), real);
                    break;
                case "regular":
                    await File.WriteAllTextAsync(Path.Combine(macOs, "tool"), "#!/bin/sh");
                    break;
                default:
                    File.CreateSymbolicLink(Path.Combine(macOs, "a-tool"), outside);
                    await File.WriteAllTextAsync(Path.Combine(macOs, "z-helper"), "#!/bin/sh");
                    break;
            }

            await Assert.That(MacApplicationsScanner.ResolveManagedBy("com.example.tool", bundle)).IsNull();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task CheckAsync_AppNoNameLeadsTo_ResolvesThroughCaskThatListsItsBundleId()
    {
        // Breaks if an app whose name gives no cask token (Superhuman Go, installed by grammarly-desktop) is
        // not looked up by its bundle id.
        const string catalog = """
                               [ { "token": "grammarly-desktop", "artifacts": [
                                 { "uninstall": [ { "launchctl": [ "com.grammarly.ProjectLlama.LoginHelper" ] } ] },
                                 { "app": [ "Grammarly Installer.app", { "target": "Grammarly Desktop.app" } ] } ] } ]
                               """;
        var handler = new StubHttpMessageHandler()
            .WithJson("/api/cask.json", catalog)
            .WithJson("/api/cask/grammarly-desktop.json", """{ "version": "1.219.1.1", "desc": "Grammarly for desktop" }""");
        var scanner = CreateScanner(handler);
        var record = ManualRecord(scanner, "Superhuman Go", "com.grammarly.ProjectLlama");

        var results = await Check(scanner, record);

        await Assert.That(results[0].Error).IsFalse();
        await Assert.That(record.App.LatestVersion).IsEqualTo("1.219.1.1");
        await Assert.That(record.App.Description).IsEqualTo("Grammarly for desktop");
    }

    [Test]
    public async Task ClassifyResult_NoSourceFound_MarksUnchecked()
    {
        // Breaks if an app nothing could check keeps looking up to date.
        var scanner = CreateScanner(new StubHttpMessageHandler());
        var record = ManualRecord(scanner, "Rat", "com.imanmontajabi.Rat");

        scanner.ClassifyResult(record, error: false);

        await Assert.That(record.CheckFailed).IsTrue();
        await Assert.That(record.ManagedBy).IsNull();
    }

    [Test]
    public async Task ClassifyResult_AppleAppWithoutSource_IsManagedByMacOs()
    {
        var scanner = CreateScanner(new StubHttpMessageHandler());
        var record = ManualRecord(scanner, "Safari", "com.apple.Safari");

        scanner.ClassifyResult(record, error: false);

        await Assert.That(record.ManagedBy).IsEqualTo("macOS");
        await Assert.That(record.CheckFailed).IsFalse();
    }

    [Test]
    public async Task ClassifyResult_AppStoreAppWithoutResult_IsLabeledNotInMacAppStore()
    {
        // Breaks if an App Store app the lookup cannot find (the delisted Keynote 14) is labeled as updated by
        // macOS, or is left unchecked with no reason.
        var scanner = CreateScanner(new StubHttpMessageHandler());
        var record = ManualRecord(scanner, "Keynote", "com.apple.iWork.Keynote");
        record.App.Attribute |= AppAttribute.AppStoreApp;

        scanner.ClassifyResult(record, error: false);

        await Assert.That(record.ManagedBy).IsNull();
        await Assert.That(record.NoSourceReason).IsEqualTo("not in Mac App Store");
        await Assert.That(record.CheckFailed).IsFalse();
    }

    [Test]
    [Arguments("latest")]
    [Arguments("error")]
    [Arguments("skip-cache")]
    [Arguments("pwa")]
    [Arguments("sub-app")]
    public async Task ClassifyResult_ResolvedFailedOrNotCheckable_IsLeftAlone(string state)
    {
        // Breaks if a resolved app (directly or through a cask sub-app), a failed lookup (already an error or
        // kept looking normal) or a PWA is marked unchecked.
        var scanner = CreateScanner(new StubHttpMessageHandler());
        var record = ManualRecord(scanner, "Tool", "com.example.tool");
        record.App.LatestVersion = state == "latest" ? "2.0" : null;
        record.SkipCache = state == "skip-cache";
        if (state == "pwa")
        {
            record.App.Attribute |= AppAttribute.PwaApp;
        }

        if (state == "sub-app")
        {
            record.App.SubApps = [new DiscoveredApp(scanner, "Tool", new AppIdentifier("Application", "Application", "Cask"), AppKind.App) { InstalledVersion = "1.0", LatestVersion = "2.0", Attribute = AppAttribute.App | AppAttribute.HomebrewCask }];
        }

        scanner.ClassifyResult(record, error: state == "error");

        await Assert.That(record.CheckFailed).IsFalse();
        await Assert.That(record.ManagedBy).IsNull();
    }

    [Test]
    [Arguments(0.0, 6.0, false)]
    [Arguments(5.0, 6.0, false)]
    [Arguments(7.0, 6.0, true)]
    public async Task IsCacheStale_ComparesAgeAgainstMaxAge(double ageHours, double maxAgeHours, bool expected)
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var written = now.AddHours(-ageHours);

        await Assert.That(MacApplicationsScanner.IsCacheStale(written, now, TimeSpan.FromHours(maxAgeHours))).IsEqualTo(expected);
    }

    [Test]
    public async Task IsCacheStale_NeverWritten_IsStale()
    {
        await Assert.That(MacApplicationsScanner.IsCacheStale(null, DateTimeOffset.UtcNow, TimeSpan.FromHours(6))).IsTrue();
    }

    [Test]
    public async Task GetNewestApiCacheWriteUtc_ReturnsLatestJwsWriteAcrossSubdirectories()
    {
        var dir = CreateTempDir();
        try
        {
            var older = Path.Combine(dir, "formula.jws.json");
            var internalDir = Path.Combine(dir, "internal");
            Directory.CreateDirectory(internalDir);
            var newer = Path.Combine(internalDir, "packages.arm64.jws.json");
            await File.WriteAllTextAsync(older, "{}");
            await File.WriteAllTextAsync(newer, "{}");

            var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(older, t0);
            File.SetLastWriteTimeUtc(newer, t0.AddHours(3));

            var newest = MacApplicationsScanner.GetNewestApiCacheWriteUtc(dir);

            await Assert.That(newest).IsNotNull();
            await Assert.That(newest!.Value.UtcDateTime).IsEqualTo(t0.AddHours(3));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Test]
    public async Task GetNewestApiCacheWriteUtc_MissingDirectory_ReturnsNull()
    {
        var missing = Path.Combine(Path.GetTempPath(), "apps-missing-" + Guid.NewGuid().ToString("N"));

        await Assert.That(MacApplicationsScanner.GetNewestApiCacheWriteUtc(missing)).IsNull();
    }

    [Test]
    public async Task RefreshBrewApiCacheIfStaleAsync_StaleCache_RunsBrewUpdate()
    {
        var dir = CreateTempDir();
        try
        {
            var file = Path.Combine(dir, "packages.jws.json");
            await File.WriteAllTextAsync(file, "{}");
            var now = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);
            File.SetLastWriteTimeUtc(file, now.UtcDateTime.AddDays(-1));

            var runner = new FakeProcessRunner().WithSuccess("/opt/homebrew/bin/brew", "update --quiet", "Updated");
            var scanner = CreateScanner(new StubHttpMessageHandler(), runner);

            await scanner.RefreshBrewApiCacheIfStaleAsync("/opt/homebrew/bin/brew", dir, now, TimeSpan.FromHours(6), CancellationToken.None);

            await Assert.That(runner.Invocations).Contains("/opt/homebrew/bin/brew update --quiet");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Test]
    public async Task RefreshBrewApiCacheIfStaleAsync_DefaultMaxAge_RefreshesCacheOlderThanHomebrewWindow()
    {
        // Breaks if the default window grows past Homebrew's own 450 s: a 10-minute-old cache then
        // counts as fresh, and a release published since the last refresh is missed.
        var dir = CreateTempDir();
        try
        {
            var file = Path.Combine(dir, "packages.jws.json");
            await File.WriteAllTextAsync(file, "{}");
            var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            File.SetLastWriteTimeUtc(file, now.UtcDateTime.AddMinutes(-10));

            var runner = new FakeProcessRunner().WithSuccess("/opt/homebrew/bin/brew", "update --quiet", "Updated");
            var scanner = CreateScanner(new StubHttpMessageHandler(), runner);

            await scanner.RefreshBrewApiCacheIfStaleAsync("/opt/homebrew/bin/brew", dir, now, MacApplicationsScanner.DefaultBrewCacheMaxAge, CancellationToken.None);

            await Assert.That(runner.Invocations).Contains("/opt/homebrew/bin/brew update --quiet");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Test]
    [Arguments(1, true)]
    [Arguments(25, false)]
    [Arguments(null, false)]
    public async Task RefreshBrewApiCacheIfStaleAsync_LimitsDownloadOnlyWhenRecentDataExists(int? ageHours, bool limited)
    {
        // Breaks if a slow server can hold the scan while recent data exists, or if the limit also applies to
        // missing or day-old data, which would then never refresh on a slow connection.
        var dir = CreateTempDir();
        try
        {
            var now = new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero);
            if (ageHours is { } age)
            {
                var file = Path.Combine(dir, "packages.jws.json");
                await File.WriteAllTextAsync(file, "{}");
                File.SetLastWriteTimeUtc(file, now.UtcDateTime.AddHours(-age));
            }

            var runner = new FakeProcessRunner().WithSuccess("/opt/homebrew/bin/brew", "update --quiet", string.Empty);
            var scanner = CreateScanner(new StubHttpMessageHandler(), runner);

            await scanner.RefreshBrewApiCacheIfStaleAsync("/opt/homebrew/bin/brew", dir, now, TimeSpan.FromSeconds(450), CancellationToken.None);

            await Assert.That(runner.Invocations.Count).IsEqualTo(1);
            await Assert.That(runner.LastEnvironment.ContainsKey("HOMEBREW_CURLRC")).IsEqualTo(limited);
            if (limited)
            {
                await Assert.That(await File.ReadAllTextAsync(runner.LastEnvironment["HOMEBREW_CURLRC"])).IsEqualTo("max-time = 3\ndump-header = \"/dev/stderr\"\n");
                await Assert.That(runner.LastEnvironment["HOMEBREW_CURL_RETRIES"]).IsEqualTo("0");
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(true, false)]
    public async Task RefreshBrewApiCacheIfStaleAsync_FailedRefresh_SetsNoticeOnlyWhenDataIsStillOld(bool downloaded, bool notice)
    {
        // Breaks if old data is used without telling the user, or if a failure after a good download is reported as old data.
        var dir = CreateTempDir();
        try
        {
            var file = Path.Combine(dir, "packages.jws.json");
            await File.WriteAllTextAsync(file, "{}");
            var now = new DateTimeOffset(2026, 1, 3, 12, 0, 0, TimeSpan.Zero);
            File.SetLastWriteTimeUtc(file, now.UtcDateTime.AddHours(-1));

            var runner = new FakeProcessRunner().WithFailure("/opt/homebrew/bin/brew", "update --quiet", "Failed to download");
            runner.OnRun = () =>
            {
                if (downloaded)
                {
                    File.SetLastWriteTimeUtc(file, now.UtcDateTime);
                }
            };
            var scanner = CreateScanner(new StubHttpMessageHandler(), runner);

            await scanner.RefreshBrewApiCacheIfStaleAsync("/opt/homebrew/bin/brew", dir, now, TimeSpan.FromSeconds(450), CancellationToken.None);

            await Assert.That(scanner.Notice is not null).IsEqualTo(notice);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Test]
    public async Task RefreshBrewApiCacheIfStaleAsync_Success_LogsServerResponseHeaders()
    {
        // Breaks if a slow but successful refresh leaves no trace of which server answered.
        var dir = CreateTempDir();
        try
        {
            var logger = new RecordingLogger<MacApplicationsScanner>();
            var runner = new FakeProcessRunner().WithSuccess("/opt/homebrew/bin/brew", "update --quiet", string.Empty, "HTTP/2 200\r\nx-served-by: cache-fra-1\r\n\r\n");
            var scanner = CreateScanner(new StubHttpMessageHandler(), runner, logger: logger);

            await scanner.RefreshBrewApiCacheIfStaleAsync("/opt/homebrew/bin/brew", dir, DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(450), CancellationToken.None);

            await Assert.That(logger.Messages.Any(m => m.Contains("x-served-by: cache-fra-1", StringComparison.Ordinal))).IsTrue();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Test]
    public async Task RefreshBrewApiCacheIfStaleAsync_FreshCache_SkipsBrewUpdate()
    {
        var dir = CreateTempDir();
        try
        {
            var file = Path.Combine(dir, "packages.jws.json");
            await File.WriteAllTextAsync(file, "{}");
            var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            File.SetLastWriteTimeUtc(file, now.UtcDateTime.AddMinutes(-5));

            var runner = new FakeProcessRunner();
            var scanner = CreateScanner(new StubHttpMessageHandler(), runner);

            await scanner.RefreshBrewApiCacheIfStaleAsync("/opt/homebrew/bin/brew", dir, now, TimeSpan.FromHours(6), CancellationToken.None);

            await Assert.That(runner.Invocations).IsEmpty();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Test]
    public async Task ApplyCaskToScannedApp_SelfUpdatedSameBundle_SubAppUsesBundleVersion_UpToDate()
    {
        // OrbStack self-updated to 2.2.3; brew's receipt still says 2.2.2. The cask sub-app must
        // report the bundle's real version (2.2.3), not the stale receipt, so it is not falsely outdated.
        var scanner = CreateScanner(new StubHttpMessageHandler());
        var app = ScannedBundle(scanner, "OrbStack", path: "/Applications/OrbStack.app", installed: "2.2.3");
        var cask = OrbCask(installed: "2.2.2", latest: "2.2.3", target: "/Applications/OrbStack.app");

        scanner.ApplyCaskToScannedApp(app, cask);

        await Assert.That(app.SubApps!.Count).IsEqualTo(1);
        var sub = app.SubApps[0];
        await Assert.That(sub.InstalledVersion).IsEqualTo("2.2.3");
        await Assert.That(sub.LatestVersion).IsEqualTo("2.2.3");
        await Assert.That(sub.Attribute.HasFlag(AppAttribute.HomebrewCask)).IsTrue();
        await Assert.That(new AppRecord(sub).UpdateAvailable).IsFalse();
        await Assert.That(new AppRecord(app).HasUpdate).IsFalse();
    }

    [Test]
    [Arguments("1.219.1", "1.219.1.1", "1.219.1.1", false)]
    [Arguments("1.219.1", "1.219.1.1", "1.219.1.2", true)]
    [Arguments("1.219.1", "1.219.1.1", "1.220.0.1", true)]
    [Arguments("1.9", "2", "2", true)]
    [Arguments("1.9", null, "1.9.1", true)]
    public async Task ApplyCaskToScannedApp_LatestIsTheInstalledBuildNumber_UpToDate(
        string installed,
        string? build,
        string latest,
        bool outdated)
    {
        // Superhuman Go shows 1.219.1, but its build number is the full 1.219.1.1 that its cask uses. Breaks if that
        // counts as an update, or if a real update or an unrelated build counter is hidden.
        var scanner = CreateScanner(new StubHttpMessageHandler());
        var app = ScannedBundle(scanner, "OrbStack", path: "/Applications/OrbStack.app", installed: installed, build: build);
        var cask = OrbCask(installed: installed, latest: latest, target: "/Applications/OrbStack.app");

        scanner.ApplyCaskToScannedApp(app, cask);

        await Assert.That(new AppRecord(app).UpdateAvailable).IsEqualTo(outdated);
        await Assert.That(new AppRecord(app.SubApps![0]).UpdateAvailable).IsEqualTo(outdated);
        await Assert.That(new AppRecord(app).HasUpdate).IsEqualTo(outdated);
    }

    [Test]
    public async Task ApplyCaskToScannedApp_SameBundleGenuinelyOutdated_SubAppOutdated_ParentRollsUp()
    {
        var scanner = CreateScanner(new StubHttpMessageHandler());
        var app = ScannedBundle(scanner, "OrbStack", path: "/Applications/OrbStack.app", installed: "2.2.2");
        app.Attribute |= AppAttribute.SparkleFeed; // its own feed, not the cask, decides the parent's version
        var cask = OrbCask(installed: "2.2.2", latest: "2.2.3", target: "/Applications/OrbStack.app");

        scanner.ApplyCaskToScannedApp(app, cask);

        var sub = app.SubApps![0];
        await Assert.That(sub.InstalledVersion).IsEqualTo("2.2.2");
        await Assert.That(sub.LatestVersion).IsEqualTo("2.2.3");
        await Assert.That(new AppRecord(sub).UpdateAvailable).IsTrue();
        // Parent's own version is current, but it rolls up the sub-app so the default view still shows it.
        await Assert.That(new AppRecord(app).UpdateAvailable).IsFalse();
        await Assert.That(new AppRecord(app).HasUpdate).IsTrue();
    }

    [Test]
    public async Task ApplyCaskToScannedApp_AppWithoutOwnSource_TakesCaskVersionAndSkipsCache()
    {
        // Breaks if the app is looked up on its own: a cached answer then lags the cask's version, so Gemini
        // is listed as current above an outdated cask row.
        var scanner = CreateScanner(new StubHttpMessageHandler());
        var app = ScannedBundle(scanner, "Gemini", path: "/Applications/Gemini.app", installed: "1.159.4.1815");
        var cask = OrbCask(installed: "1.159.4.1815", latest: "1.159.5.1849", target: "/Applications/Gemini.app");

        scanner.ApplyCaskToScannedApp(app, cask);

        await Assert.That(app.LatestVersion).IsEqualTo("1.159.5.1849");
        await Assert.That(scanner.GetCacheKey(new AppRecord(app))).IsNull();
    }

    [Test]
    public async Task ApplyCaskToScannedApp_DifferentBundleSameName_SubAppKeepsCaskVersion()
    {
        // Cask manages a different bundle than the scanned app → not the same install, so the
        // sub-app keeps the cask's own recorded version rather than the parent's.
        var scanner = CreateScanner(new StubHttpMessageHandler());
        var app = ScannedBundle(scanner, "Foo", path: "/Applications/Foo.app", installed: "1.0");
        var cask = OrbCask(installed: "3.0", latest: "3.1", target: "/Applications/Bar.app");

        scanner.ApplyCaskToScannedApp(app, cask);

        var sub = app.SubApps![0];
        await Assert.That(sub.InstalledVersion).IsEqualTo("3.0");
        await Assert.That(sub.LatestVersion).IsEqualTo("3.1");
        await Assert.That(app.LatestVersion).IsNull();
        await Assert.That(app.Attribute.HasFlag(AppAttribute.HomebrewCask)).IsFalse();
        await Assert.That(new AppRecord(app).HasUpdate).IsTrue();
    }

    [Test]
    public async Task ApplyCaskToScannedApp_CaskWithoutExplicitTarget_MatchedByAppName_UsesBundleVersion()
    {
        var scanner = CreateScanner(new StubHttpMessageHandler());
        var app = ScannedBundle(scanner, "OrbStack", path: "/Applications/OrbStack.app", installed: "2.2.3");
        var cask = new BrewCaskRecord
        {
            Token = "orbstack",
            Name = ["OrbStack"],
            Description = "d",
            LatestVersion = "2.2.3",
            InstalledVersion = "2.2.2",
            Artifacts = [new BrewCaskArtifact { App = ["OrbStack.app"] }], // no Target, bare .app name
        };

        scanner.ApplyCaskToScannedApp(app, cask);

        await Assert.That(app.SubApps![0].InstalledVersion).IsEqualTo("2.2.3");
        await Assert.That(new AppRecord(app.SubApps[0]).UpdateAvailable).IsFalse();
    }

    [Test]
    public async Task ApplyCaskToScannedApp_MatchedByBundleId_UsesBundleVersion()
    {
        var scanner = CreateScanner(new StubHttpMessageHandler());
        var app = ScannedBundle(scanner, "Widget", path: "/Applications/Widget.app", installed: "5.0");
        app.BundleId = "com.acme.widget";
        var cask = new BrewCaskRecord
        {
            Token = "widget",
            Name = ["Widget"],
            Description = "d",
            LatestVersion = "5.0",
            InstalledVersion = "4.0",
            Artifacts = [new BrewCaskArtifact { App = ["com.acme.widget"] }],
        };

        scanner.ApplyCaskToScannedApp(app, cask);

        await Assert.That(app.SubApps![0].InstalledVersion).IsEqualTo("5.0");
        await Assert.That(new AppRecord(app.SubApps[0]).UpdateAvailable).IsFalse();
    }

    [Test]
    public async Task ApplyCaskToScannedApp_PathDiffersOnlyByCase_UsesBundleVersion()
    {
        var scanner = CreateScanner(new StubHttpMessageHandler());
        var app = ScannedBundle(scanner, "OrbStack", path: "/Applications/OrbStack.app", installed: "2.2.3");
        var cask = OrbCask(installed: "2.2.2", latest: "2.2.3", target: "/applications/orbstack.app/");

        scanner.ApplyCaskToScannedApp(app, cask);

        await Assert.That(app.SubApps![0].InstalledVersion).IsEqualTo("2.2.3");
    }

    [Test]
    public async Task ApplyCaskToScannedApp_NoArtifacts_TrustsNameMatch_UsesBundleVersion()
    {
        var scanner = CreateScanner(new StubHttpMessageHandler());
        var app = ScannedBundle(scanner, "OrbStack", path: "/Applications/OrbStack.app", installed: "2.2.3");
        var cask = new BrewCaskRecord
        {
            Token = "orbstack",
            Name = ["OrbStack"],
            Description = "d",
            LatestVersion = "2.2.3",
            InstalledVersion = "2.2.2",
            Artifacts = null,
        };

        scanner.ApplyCaskToScannedApp(app, cask);

        await Assert.That(app.SubApps![0].InstalledVersion).IsEqualTo("2.2.3");
        await Assert.That(new AppRecord(app.SubApps[0]).UpdateAvailable).IsFalse();
    }

    [Test]
    public async Task CaskArtifactMatchesApp_NameDiffers_ButPathMatches_ReturnsTrue()
    {
        // Manual bundle scanned under one display name; cask names it differently but its
        // artifact target/app resolves to the same bundle → cross-source dedup should collapse them.
        var scanner = CreateScanner(new StubHttpMessageHandler());
        var manual = ScannedBundle(scanner, "Visual Studio Code", path: "/Applications/Visual Studio Code.app", installed: "1.90");
        var cask = new BrewCaskRecord
        {
            Token = "visual-studio-code",
            Name = ["Microsoft Visual Studio Code"],
            Description = "d",
            LatestVersion = "1.95",
            InstalledVersion = "1.90",
            Artifacts = [new BrewCaskArtifact { App = ["Visual Studio Code.app"], Target = "/Applications/Visual Studio Code.app" }],
        };

        await Assert.That(MacApplicationsScanner.CaskArtifactMatchesApp(cask, manual)).IsTrue();
        // name-fallback must NOT fire across unrelated apps
        await Assert.That(MacApplicationsScanner.CaskArtifactMatchesApp(cask, ScannedBundle(scanner, "Other", "/Applications/Other.app", "1.0"))).IsFalse();
    }

    [Test]
    public async Task CaskInstallsApp_DifferentBundle_NoSignalMatches_ReturnsFalse()
    {
        var scanner = CreateScanner(new StubHttpMessageHandler());
        var app = ScannedBundle(scanner, "OrbStack", path: "/Applications/OrbStack.app", installed: "2.2.3");
        app.BundleId = "com.orbstack.OrbStack";
        var cask = new BrewCaskRecord
        {
            Token = "orbstack",
            Name = ["OrbStack"],
            Description = "d",
            LatestVersion = "9.1",
            InstalledVersion = "9.0",
            Artifacts = [new BrewCaskArtifact { App = ["OrbStackHelper.app"], Target = "/Applications/OrbStackHelper.app" }],
        };

        await Assert.That(MacApplicationsScanner.CaskInstallsApp(cask, app)).IsFalse();
    }

    private static DiscoveredApp ScannedBundle(
        MacApplicationsScanner scanner,
        string name,
        string path,
        string installed,
        bool appStore = false,
        string? build = null)
    {
        var attribute = AppAttribute.App | AppAttribute.MacApp | (appStore ? AppAttribute.AppStoreApp : AppAttribute.None);
        return new DiscoveredApp(scanner, name, new AppIdentifier("Application", "Application"), AppKind.App)
        {
            InstalledVersion = installed,
            InstalledBuildNumber = build,
            Path = path,
            Attribute = attribute,
        };
    }

    private static BrewCaskRecord OrbCask(string installed, string latest, string target) =>
        new()
        {
            Token = "orbstack",
            Name = ["OrbStack"],
            Description = "Fast Docker and Linux",
            LatestVersion = latest,
            InstalledVersion = installed,
            Artifacts = [new BrewCaskArtifact { App = ["OrbStack.app"], Target = target }],
        };

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "apps-brewcache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static MacApplicationsScanner CreateScanner(
        StubHttpMessageHandler handler,
        IProcessRunner? runner = null,
        string[]? caskTokenNames = null,
        ILogger<MacApplicationsScanner>? logger = null)
    {
        // Inject the cask-name list (empty by default) so tests never read the machine's real
        // Homebrew cache and the fuzzy fallback stays deterministic.
        return new MacApplicationsScanner(
            new PlistReader(NullLogger<PlistReader>.Instance),
            runner ?? new FakeProcessRunner(),
            new StubHttpClientFactory(handler),
            logger ?? NullLogger<MacApplicationsScanner>.Instance)
        {
            BrewCurlConfigPath = Path.Combine(Path.GetTempPath(), $"apps-brew-curlrc-{Guid.NewGuid():N}"),
            CaskTokenNames = new Lazy<string[]>(() => caskTokenNames ?? []),
            CaskIndex = new CaskBundleIndex(
                new StubHttpClientFactory(handler),
                Path.Combine(Path.GetTempPath(), $"apps-cask-index-{Guid.NewGuid():N}.json"),
                TimeProvider.System,
                NullLogger.Instance),
        };
    }

    private static AppRecord AppStoreRecord(
        MacApplicationsScanner scanner,
        string name,
        string bundleId,
        string installed)
    {
        var app = new DiscoveredApp(scanner, name, new AppIdentifier("Application", "Application", "App Store"), AppKind.App)
        {
            InstalledVersion = installed,
            BundleId = bundleId,
            Attribute = AppAttribute.App | AppAttribute.AppStoreApp,
        };
        return new AppRecord(app);
    }

    private static AppRecord SparkleRecord(
        MacApplicationsScanner scanner,
        string name,
        string feedUrl,
        string installed)
    {
        var app = new DiscoveredApp(scanner, name, new AppIdentifier("Application", "Application", "Sparkle"), AppKind.App)
        {
            InstalledVersion = installed,
            UpdateInfo = feedUrl,
            Attribute = AppAttribute.App | AppAttribute.SparkleFeed,
        };
        return new AppRecord(app);
    }

    private static AppRecord ManualRecord(MacApplicationsScanner scanner, string name, string bundleId)
    {
        var app = new DiscoveredApp(scanner, name, new AppIdentifier("Application", "Application"), AppKind.App)
        {
            InstalledVersion = "1.0",
            BundleId = bundleId,
            Path = $"/nonexistent/{name}.app",
            Attribute = AppAttribute.App | AppAttribute.MacApp,
        };
        return new AppRecord(app);
    }

    private static AppRecord CaskRecord(
        MacApplicationsScanner scanner,
        string name,
        string path,
        string installed)
    {
        var app = new DiscoveredApp(scanner, name, new AppIdentifier("Application", "Application", "Cask"), AppKind.App)
        {
            InstalledVersion = installed,
            Path = path,
            Attribute = AppAttribute.App | AppAttribute.MacApp | AppAttribute.HomebrewCask,
        };
        return new AppRecord(app);
    }

    private static async Task<List<(AppRecord App, bool Error)>> Check(MacApplicationsScanner scanner, params AppRecord[] records)
    {
        var results = new List<(AppRecord App, bool Error)>();
        await foreach (var item in scanner.CheckAsync(records))
        {
            results.Add(item);
        }

        return results;
    }

    /// <summary>
    /// Signals when <c>brew info</c> starts, so a scan that runs it only after the app scan fails
    /// with a timeout instead of passing.
    /// </summary>
    private sealed class BrewInfoOrderRunner : IProcessRunner
    {
        public TaskCompletionSource BrewInfoStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ProcessResult> RunAsync(string exe, string args, CancellationToken cancellationToken = default)
        {
            if (args.StartsWith("info ", StringComparison.Ordinal))
            {
                BrewInfoStarted.TrySetResult();
                return Task.FromResult(new ProcessResult(0, """{ "formulae": [], "casks": [] }""", string.Empty));
            }

            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
        }

        public Task<ProcessResult> RunAsync(
            string exe,
            string args,
            IReadOnlyDictionary<string, string> environment,
            CancellationToken cancellationToken = default) => RunAsync(exe, args, cancellationToken);

        public Task<ProcessResult> RunAsync(
            string exe,
            string args,
            TimeSpan timeout,
            CancellationToken cancellationToken = default) => RunAsync(exe, args, cancellationToken);

        public async Task<string> ReadOutputAsync(string exe, string args, CancellationToken cancellationToken = default) =>
            (await RunAsync(exe, args, cancellationToken)).StandardOutput;
    }
}
