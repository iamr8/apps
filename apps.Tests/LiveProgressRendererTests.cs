using apps.Tests.Fakes;

namespace apps.Tests;

/// <summary>Covers checklist state transitions and per-scanner progress counts.</summary>
public sealed class LiveProgressRendererTests
{
    [Test]
    public async Task RenderSummary_NoVulnerabilityFound_DoesNotClaimAnAudit()
    {
        // Breaks if the footer says there are no vulnerabilities, although no run audits the packages.
        LiveProgressRenderer.RenderSummary(
            discovered: 3,
            @checked: 2,
            updatesAvailable: 1,
            pinned: 0,
            vulnerabilities: 0,
            errors: 0,
            @unchecked: 0,
            TimeSpan.FromSeconds(1));

        var output = TestContext.Current!.GetStandardOutput();
        await Assert.That(output).Contains("discovered");
        await Assert.That(output).DoesNotContain("vulnerab");
    }

    [Test]
    public async Task Checklist_TransitionsThroughScanAndCheckStates()
    {
        var scanner = new FakeScanner { Name = "JetBrains", Kind = AppKind.Extension };
        var renderer = new LiveProgressRenderer([scanner]);

        renderer.StartScan([scanner]);
        await AssertState(renderer, scanner.Name, ChecklistProgressState.Waiting);

        renderer.RenderScannerActive(scanner.Name);
        renderer.RenderScannerProgress(scanner.Name, 2);
        await AssertState(renderer, scanner.Name, ChecklistProgressState.Scanning);

        renderer.RenderScannerDone(scanner.Name);
        await AssertState(renderer, scanner.Name, ChecklistProgressState.Waiting);

        renderer.StartCheck([(scanner, 2)]);
        renderer.RenderCheckActive(scanner.Name);
        await AssertState(renderer, scanner.Name, ChecklistProgressState.Checking);

        renderer.RenderCheckProgress(scanner.Name, updateAvailable: false, failed: false);
        var checking = renderer.GetChecklistSnapshot(scanner.Name);
        await Assert.That(checking.Checked).IsEqualTo(1);
        await Assert.That(checking.State).IsEqualTo(ChecklistProgressState.Checking);

        renderer.RenderCheckProgress(scanner.Name, updateAvailable: true, failed: false);
        renderer.RenderCheckComplete();

        var completed = renderer.GetChecklistSnapshot(scanner.Name);
        await Assert.That(completed.State).IsEqualTo(ChecklistProgressState.Completed);
        await Assert.That(completed.Discovered).IsEqualTo(2);
        await Assert.That(completed.CheckTotal).IsEqualTo(2);
        await Assert.That(completed.Checked).IsEqualTo(2);
        await Assert.That(completed.Updates).IsEqualTo(1);
        await Assert.That(completed.Failures).IsEqualTo(0);
    }

    [Test]
    [Arguments(0, 30, false, "checked 30m ago")]
    [Arguments(3, 10, false, "checked 3h ago")]
    [Arguments(50, 0, false, "checked 2d ago")]
    [Arguments(50, 0, true, "stale, checked 2d ago")]
    public async Task FormatCacheAge_ShowsAgeOfCachedResult(int hours, int minutes, bool stale, string expected)
    {
        // Breaks if cached rows lose their age, or a stale fallback is not marked stale.
        var now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        var record = new AppRecord(new DiscoveredApp(new FakeScanner { Name = "S" }, "app", new AppIdentifier("S", "S"), AppKind.App) { Attribute = AppAttribute.App })
        {
            CheckedAt = now.AddHours(-hours).AddMinutes(-minutes),
            IsStale = stale,
        };

        await Assert.That(LiveProgressRenderer.FormatCacheAge(record, now)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(null, null)]
    [Arguments("macOS", "updated by macOS")]
    [Arguments("/Users/me/.local/bin/claude", "managed by claude")]
    public async Task FormatManagedBy_NamesWhatUpdatesTheApp(string? managedBy, string? expected)
    {
        // Breaks if the note is missing, or shows the whole path, which is too wide to fit beside the version.
        var record = new AppRecord(new DiscoveredApp(new FakeScanner { Name = "S" }, "app", new AppIdentifier("S", "S"), AppKind.App) { Attribute = AppAttribute.App })
        {
            ManagedBy = managedBy,
        };

        await Assert.That(LiveProgressRenderer.FormatManagedBy(record)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("19.9903.1", "19.28495.1,be6e82c9", true)]
    [Arguments("1.2,aaa", "1.2,bbb", false)]
    [Arguments("2.0", "1.9,ccc", false)]
    public async Task IsEffectivelyOutdated_IgnoresCaskBuildSuffix(string installed, string latest, bool expected)
    {
        // Breaks if the ",<build>" part Homebrew casks add is compared as text: 19.9903.1 then sorts after
        // 19.28495.1, so a real update is listed without its arrow.
        var record = new AppRecord(new DiscoveredApp(new FakeScanner { Name = "S" }, "app", new AppIdentifier("S", "S"), AppKind.App)
        {
            Attribute = AppAttribute.App,
            InstalledVersion = installed,
            LatestVersion = latest,
        });

        await Assert.That(LiveProgressRenderer.IsEffectivelyOutdated(record)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("26.1212.32238", "26.1212.42035", 36, "26.1212.32238 → 26.1212.42035")]
    [Arguments("2.1.347", "2.1.348", 36, "2.1.347 → 2.1.348     checked 5m ago")]
    [Arguments("159.0.8154.59", "159.0.8154.108", 36, "159.0.8154.59 → 159.0.8154.108")]
    [Arguments("19.9903.1", null, 36, "19.9903.1             checked 5m ago")]
    public async Task BuildVersionCell_DropsNoteRatherThanCutVersions(string installed, string? latest, int width, string expected)
    {
        // Breaks if the cached-age note is kept when it would cut a version short (26.1212.… → 26.1212.…).
        var now = DateTimeOffset.UtcNow;
        var record = new AppRecord(new DiscoveredApp(new FakeScanner { Name = "S" }, "app", new AppIdentifier("S", "S"), AppKind.App)
        {
            Attribute = AppAttribute.App,
            InstalledVersion = installed,
            LatestVersion = latest,
        })
        {
            CheckedAt = now.AddMinutes(-5),
        };

        var cell = LiveProgressRenderer.BuildVersionCell(record, width, outdated: latest is not null);

        await Assert.That(System.Text.RegularExpressions.Regex.Replace(cell, @"\e\[[0-9;]*m", "").TrimEnd()).IsEqualTo(expected);
    }

    [Test]
    public async Task BuildVersionCell_ShowsTheLatestLabelInsteadOfTheRawVersion()
    {
        // Breaks if the cell shows the digest when a readable label is known.
        var record = new AppRecord(new DiscoveredApp(new FakeScanner { Name = "S" }, "postgres:16", new AppIdentifier("S", "S"), AppKind.DevTool)
        {
            Attribute = AppAttribute.DevTool | AppAttribute.Image,
            InstalledVersion = "16",
            LatestVersion = "sha256:ecbbbb0453093dc78b6b392958709fe7a7c631c1e860f0123ef4938c2c5246ea",
            LatestVersionLabel = "16.16",
        });

        var cell = LiveProgressRenderer.BuildVersionCell(record, 36, outdated: true);

        await Assert.That(System.Text.RegularExpressions.Regex.Replace(cell, @"\e\[[0-9;]*m", "").TrimEnd()).IsEqualTo("16 → 16.16");
    }

    [Test]
    public async Task BuildVersionCell_ShowsTheInstalledLabelInsteadOfTheRawVersion()
    {
        // Breaks if the cell hides which version a moving tag such as latest holds.
        var record = new AppRecord(new DiscoveredApp(new FakeScanner { Name = "S" }, "redis:latest", new AppIdentifier("S", "S"), AppKind.DevTool)
        {
            Attribute = AppAttribute.DevTool | AppAttribute.Image,
            InstalledVersion = "latest",
            InstalledVersionLabel = "latest (8.10.1)",
            LatestVersion = "sha256:f0f308ce3b9a22a57e11df9e8d7fdfc48daf4351c3ca3d2c017a2fb0e9df071a",
            LatestVersionLabel = "8.12.2",
        });

        var cell = LiveProgressRenderer.BuildVersionCell(record, 40, outdated: true);

        await Assert.That(System.Text.RegularExpressions.Regex.Replace(cell, @"\e\[[0-9;]*m", "").TrimEnd()).IsEqualTo("latest (8.10.1) → 8.12.2");
    }

    [Test]
    public async Task BuildVersionCell_NoSourceReasonWinsOverAFullVersion()
    {
        // Breaks if the label is dropped to fit a long version: the row would then look up to date.
        var record = new AppRecord(new DiscoveredApp(new FakeScanner { Name = "S" }, "tbe-intellij-plugin", new AppIdentifier("S", "S"), AppKind.Extension)
        {
            Attribute = AppAttribute.JetBrainsPlugin,
            InstalledVersion = "2026.1.6.149-ij263",
        })
        {
            NoSourceReason = "not on Marketplace",
        };

        var cell = LiveProgressRenderer.BuildVersionCell(record, 36, outdated: false);

        await Assert.That(System.Text.RegularExpressions.Regex.Replace(cell, @"\e\[[0-9;]*m", "")).EndsWith(" not on Marketplace");
    }

    [Test]
    public async Task Checklist_ScanFailureRemainsFailedAfterCheckStage()
    {
        var scanner = new FakeScanner { Name = "Broken" };
        var renderer = new LiveProgressRenderer([scanner]);

        renderer.StartScan([scanner]);
        renderer.RenderScannerActive(scanner.Name);
        renderer.RenderScannerFailed(scanner.Name);
        renderer.StartCheck(Array.Empty<(IScanner Scanner, int Total)>());
        renderer.RenderCheckComplete();

        await AssertState(renderer, scanner.Name, ChecklistProgressState.Failed);
    }

    [Test]
    public async Task Checklist_CheckErrorCompletesAsFailed()
    {
        var scanner = new FakeScanner { Name = "Broken" };
        var renderer = new LiveProgressRenderer([scanner]);

        renderer.StartScan([scanner]);
        renderer.RenderScannerProgress(scanner.Name, 1);
        renderer.RenderScannerDone(scanner.Name);
        renderer.StartCheck([(scanner, 1)]);
        renderer.RenderCheckActive(scanner.Name);
        renderer.RenderCheckProgress(scanner.Name, updateAvailable: false, failed: true);
        renderer.RenderCheckComplete();

        var failed = renderer.GetChecklistSnapshot(scanner.Name);
        await Assert.That(failed.State).IsEqualTo(ChecklistProgressState.Failed);
        await Assert.That(failed.Failures).IsEqualTo(1);
    }

    [Test]
    public async Task Checklist_ItemWithNoSource_IsNotAFailure()
    {
        // Breaks if an item with no update source is counted as a failure again: the source then gets
        // a red row, while the footer calls the same item unchecked.
        var scanner = new FakeScanner { Name = "Apps" };
        var renderer = new LiveProgressRenderer([scanner]);

        renderer.StartScan([scanner]);
        renderer.RenderScannerProgress(scanner.Name, 2);
        renderer.RenderScannerDone(scanner.Name);
        renderer.StartCheck([(scanner, 2)]);
        renderer.RenderCheckActive(scanner.Name);
        renderer.RenderCheckProgress(scanner.Name, updateAvailable: true, failed: false);
        renderer.RenderCheckProgress(scanner.Name, updateAvailable: false, failed: false);
        renderer.RenderCheckComplete();

        var snapshot = renderer.GetChecklistSnapshot(scanner.Name);
        await Assert.That(snapshot.State).IsEqualTo(ChecklistProgressState.Completed);
        await Assert.That(snapshot.Failures).IsEqualTo(0);

        await Assert.That(renderer.BuildChecklistLines(int.MaxValue, TimeSpan.Zero).Length).IsEqualTo(1);
    }

    [Test]
    public async Task ChecklistLines_WhileRunning_AreOneLineWithTheTotalsOfEverySource()
    {
        // Breaks if a source gets its own row again, or if the line counts one source only.
        var (renderer, first, second) = StartScanOfTwo();
        renderer.RenderScannerProgress(first.Name, 3);
        renderer.RenderScannerProgress(second.Name, 4);

        await Assert.That(PlainLines(renderer, TimeSpan.Zero)).IsEqualTo("⠋ Scanning… 7 found [0.0s]");

        renderer.StartCheck([(first, 3), (second, 4)]);
        renderer.RenderCheckActive(first.Name);
        renderer.RenderCheckActive(second.Name);
        renderer.RenderCheckProgress(first.Name, updateAvailable: true, failed: false);
        renderer.RenderCheckProgress(second.Name, updateAvailable: false, failed: false);

        await Assert.That(PlainLines(renderer, TimeSpan.Zero)).IsEqualTo("⠋ Checking… 2/7 · 1 update [0.0s]");
    }

    [Test]
    [Arguments(4.9, "⠋ Checking… 0/7 [0.0s]")]
    [Arguments(5, "⠋ Checking… 0/7 · waiting for First, Second +1 [0.0s]")]
    public async Task ChecklistLines_SourceStillRunningAfterFiveSeconds_IsNamed(double seconds, string expected)
    {
        // Breaks if a slow source is not named, is named at once, or if the names have no limit.
        FakeScanner[] scanners = [new() { Name = "First" }, new() { Name = "Second" }, new() { Name = "Third" }, new() { Name = "Done" }];
        var renderer = new LiveProgressRenderer(scanners);
        renderer.StartScan(scanners);
        renderer.StartCheck([(scanners[0], 3), (scanners[1], 2), (scanners[2], 2)]);
        foreach (var scanner in scanners[..3])
        {
            renderer.RenderCheckActive(scanner.Name);
        }

        await Assert.That(PlainLines(renderer, TimeSpan.FromSeconds(seconds))).IsEqualTo(expected);
    }

    [Test]
    public async Task ChecklistLines_FailedSource_KeepsItsOwnRow()
    {
        // Breaks if a failure is lost in the totals, or if its row goes away while the source still runs.
        var (renderer, first, second) = StartScanOfTwo();
        renderer.RenderScannerProgress(first.Name, 1);
        renderer.RenderScannerFailed(first.Name);
        renderer.RenderScannerProgress(second.Name, 3);
        renderer.StartCheck([(first, 1), (second, 3)]);
        renderer.RenderCheckActive(first.Name);
        renderer.RenderCheckActive(second.Name);
        renderer.RenderCheckProgress(second.Name, updateAvailable: false, failed: true);

        const string rows = "\n[!] First: 1 item · scan failed\n[!] Second: 3 items · 1 failure";
        await Assert.That(PlainLines(renderer, TimeSpan.Zero)).IsEqualTo("⠋ Checking… 1/4 [0.0s]" + rows);

        renderer.RenderCheckProgress(first.Name, updateAvailable: false, failed: false);
        renderer.RenderCheckProgress(second.Name, updateAvailable: true, failed: false);
        renderer.RenderCheckProgress(second.Name, updateAvailable: false, failed: false);
        renderer.RenderCheckComplete();

        await Assert.That(PlainLines(renderer, TimeSpan.FromSeconds(9))).IsEqualTo("Completed [0.0s]" + rows);
    }

    [Test]
    public async Task Checklist_DryRunCompletesSuccessfulScanners()
    {
        var scanner = new FakeScanner { Name = "ScanOnly" };
        var renderer = new LiveProgressRenderer([scanner]);

        renderer.StartScan([scanner]);
        renderer.RenderScannerProgress(scanner.Name, 3);
        renderer.RenderScannerDone(scanner.Name);
        renderer.RenderDryRunComplete();

        var completed = renderer.GetChecklistSnapshot(scanner.Name);
        await Assert.That(completed.State).IsEqualTo(ChecklistProgressState.Completed);
        await Assert.That(completed.Discovered).IsEqualTo(3);
    }

    [Test]
    public async Task ChecklistFrame_FirstRenderWritesEveryLine()
    {
        // Breaks if the first frame moves the cursor up into earlier output.
        var frame = LiveProgressRenderer.BuildChecklistFrame([], ["Scanning [0.1s]", "", "[ ] Go"]);

        await Assert.That(frame).IsEqualTo("Scanning [0.1s]\e[K\n\e[K\n[ ] Go\e[K\n");
    }

    [Test]
    public async Task ChecklistFrame_RewritesOnlyChangedLines()
    {
        // Breaks if unchanged lines are erased or written again.
        var frame = LiveProgressRenderer.BuildChecklistFrame(
            ["Scanning [0.1s]", "", "[✓] Go: 3 modules"],
            ["Scanning [0.2s]", "", "[✓] Go: 3 modules"]);

        await Assert.That(frame).IsEqualTo("\e[3FScanning [0.2s]\e[K\n\n\n");
    }

    private static (LiveProgressRenderer Renderer, FakeScanner First, FakeScanner Second) StartScanOfTwo()
    {
        var first = new FakeScanner { Name = "First" };
        var second = new FakeScanner { Name = "Second" };
        var renderer = new LiveProgressRenderer([first, second]);
        renderer.StartScan([first, second]);
        return (renderer, first, second);
    }

    private static string PlainLines(LiveProgressRenderer renderer, TimeSpan phaseElapsed)
    {
        var lines = string.Join('\n', renderer.BuildChecklistLines(int.MaxValue, phaseElapsed));
        var plain = System.Text.RegularExpressions.Regex.Replace(lines, @"\e\[[0-9;]*m", "");
        return System.Text.RegularExpressions.Regex.Replace(plain, @"\[\d+\.\ds\]", "[0.0s]");
    }

    private static async Task AssertState(
        LiveProgressRenderer renderer,
        string scannerName,
        ChecklistProgressState expected)
    {
        var snapshot = renderer.GetChecklistSnapshot(scannerName);
        await Assert.That(snapshot.State).IsEqualTo(expected);
    }
}
