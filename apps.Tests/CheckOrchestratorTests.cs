using apps.Tests.Fakes;

using Microsoft.Extensions.Logging.Abstractions;

namespace apps.Tests;

/// <summary>
/// Covers <see cref="CheckOrchestrator"/>: grouping records by their owning scanner and
/// tallying the (total, updates, errors) summary as checks complete.
/// </summary>
public sealed class CheckOrchestratorTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task CheckAsync_TalliesTotalUpdatesAndErrors()
    {
        var scanner = new FakeScanner
        {
            Name = "S",
            Kind = AppKind.App,
            OnCheck = record =>
            {
                if (record.App.Name == "bad")
                {
                    return (record, true);
                }

                record.App.LatestVersion = "2.0.0";
                return (record, false);
            },
        };

        var records = new[]
        {
            Record(scanner, "outdated", "1.0.0"), // becomes update (latest 2.0.0)
            Record(scanner, "current", "2.0.0"), // latest set to 2.0.0 → no update
            Record(scanner, "bad", "1.0.0"), // error
        };

        var (total, updates, errors) = await BuildOrchestrator(scanner).CheckAsync(records);

        await Assert.That(total).IsEqualTo(3);
        await Assert.That(updates).IsEqualTo(1);
        await Assert.That(errors).IsEqualTo(1);
    }

    [Test]
    public async Task CheckAsync_AppliesLatestVersionBackToRecord()
    {
        var scanner = new FakeScanner
        {
            Name = "S",
            Kind = AppKind.App,
            OnCheck = record =>
            {
                record.App.LatestVersion = "9.9.9";
                return (record, false);
            },
        };
        var record = Record(scanner, "thing", "1.0.0");

        await BuildOrchestrator(scanner).CheckAsync([record]);

        await Assert.That(record.App.LatestVersion).IsEqualTo("9.9.9");
        await Assert.That(record.UpdateAvailable).IsTrue();
    }

    [Test]
    public async Task CheckAsync_RecordsWithoutMatchingScanner_AreNotChecked()
    {
        var present = new FakeScanner { Name = "Present", Kind = AppKind.App };
        var orphanSource = new FakeScanner { Name = "Absent", Kind = AppKind.App };
        var orphan = Record(orphanSource, "lonely", "1.0.0");

        var (total, updates, errors) = await BuildOrchestrator(present).CheckAsync([orphan]);

        await Assert.That(total).IsEqualTo(0);
        await Assert.That(updates).IsEqualTo(0);
        await Assert.That(errors).IsEqualTo(0);
    }

    // Breaks if the orchestrator passes disabled records to the scanner's CheckAsync.
    [Test]
    public async Task CheckAsync_DisabledRecords_AreNotChecked()
    {
        var scanner = new FakeScanner
        {
            Name = "S",
            Kind = AppKind.App,
            OnCheck = record =>
            {
                record.App.LatestVersion = "2.0.0";
                return (record, false);
            },
        };
        var disabled = Record(scanner, "off", "1.0.0");
        disabled.App.IsDisabled = true;

        var (total, updates, errors) = await BuildOrchestrator(scanner).CheckAsync([disabled]);

        await Assert.That(total).IsEqualTo(0);
        await Assert.That(updates).IsEqualTo(0);
        await Assert.That(errors).IsEqualTo(0);
        await Assert.That(disabled.App.LatestVersion).IsNull();
        await Assert.That(disabled.CheckFailed).IsFalse();
    }

    [Test]
    public async Task CheckAsync_OnlyChecksRecordsMatchingScannerKind()
    {
        var scanner = new FakeScanner { Name = "S", Kind = AppKind.App };
        // Record's kind is DevTool, scanner only handles App → excluded from the group.
        var record = Record(scanner, "tool", "1.0.0", AppKind.DevTool);

        var (total, _, _) = await BuildOrchestrator(scanner).CheckAsync([record]);

        await Assert.That(total).IsEqualTo(0);
    }

    [Test]
    public async Task CheckAsync_FreshCacheHit_SkipsScannerAndComparesWithScannedVersion()
    {
        // Breaks if a fresh entry still goes to the scanner, or if the cached verdict is reused
        // instead of comparing the cached latest with the installed version scanned now.
        var clock = new FakeTimeProvider(Start);
        var cache = NewCache(clock);
        cache.Record("S|app", "1.1", null, null);
        clock.Now = Start.AddMinutes(5);
        var scanner = CachingScanner(record =>
        {
            record.App.LatestVersion = "9.9";
            return (record, false);
        });
        var record = Record(scanner, "app", "1.1");

        var (total, updates, errors) = await BuildOrchestrator(cache, scanner).CheckAsync([record]);

        await Assert.That(scanner.CheckedNames).IsEmpty();
        await Assert.That(record.App.LatestVersion).IsEqualTo("1.1");
        await Assert.That(record.UpdateAvailable).IsFalse();
        await Assert.That(record.CheckedAt).IsEqualTo(Start);
        await Assert.That((total, updates, errors)).IsEqualTo((1, 0, 0));
    }

    [Test]
    public async Task CheckAsync_FreshCacheHit_IsStillClassifiedByScanner()
    {
        // Breaks if only results from the network reach ClassifyResult: a cached "not found" would then look up to date.
        var clock = new FakeTimeProvider(Start);
        var cache = NewCache(clock);
        cache.Record("S|app", null, null, null);
        var classified = new List<(string Name, bool Error)>();
        var scanner = new FakeScanner
        {
            Name = "S",
            Kind = AppKind.App,
            CacheKey = record => record.App.Name,
            OnClassify = (record, error) =>
            {
                classified.Add((record.App.Name, error));
                record.CheckFailed = true;
            },
        };
        var record = Record(scanner, "app", "1.0");

        await BuildOrchestrator(cache, scanner).CheckAsync([record]);

        await Assert.That(scanner.CheckedNames).IsEmpty();
        await Assert.That(classified).IsEquivalentTo(new[] { ("app", false) });
        await Assert.That(record.CheckFailed).IsTrue();
    }

    [Test]
    public async Task CheckAsync_ResultMarkedUncheckedByClassify_IsStillCached()
    {
        // Breaks if ClassifyResult runs before the result is cached: "not found" would then be looked up on every run.
        var cache = NewCache(new FakeTimeProvider(Start));
        var scanner = new FakeScanner
        {
            Name = "S",
            Kind = AppKind.App,
            CacheKey = record => record.App.Name,
            OnClassify = (record, _) => record.CheckFailed = true,
        };
        var record = Record(scanner, "app", "1.0");

        await BuildOrchestrator(cache, scanner).CheckAsync([record]);

        await Assert.That(cache.Lookup("S|app").State).IsEqualTo(CacheState.Fresh);
        await Assert.That(record.CheckFailed).IsTrue();
    }

    [Test]
    public async Task CheckAsync_ResultMarkedUncheckedByClassify_IsNotCountedAsFailure()
    {
        // Breaks if the checklist is told an unchecked result failed: the row then says "1 failure"
        // although the check raised no error.
        var scanner = new FakeScanner
        {
            Name = "S",
            Kind = AppKind.App,
            OnClassify = (record, _) => record.CheckFailed = true,
        };
        var renderer = new LiveProgressRenderer([scanner]);
        renderer.StartScan([scanner]);
        var orchestrator = new CheckOrchestrator([scanner], NewCache(new FakeTimeProvider(Start)), renderer, NullLogger<CheckOrchestrator>.Instance);

        await orchestrator.CheckAsync([Record(scanner, "app", "1.0")]);

        var snapshot = renderer.GetChecklistSnapshot("S");
        await Assert.That(snapshot.Failures).IsEqualTo(0);
        await Assert.That(snapshot.State).IsEqualTo(ChecklistProgressState.Completed);
    }

    [Test]
    public async Task CheckAsync_CacheMiss_ChecksAndRecordsResult()
    {
        var cache = NewCache(new FakeTimeProvider(Start));
        var scanner = CachingScanner(record =>
        {
            record.App.LatestVersion = "2.0";
            return (record, false);
        });
        var record = Record(scanner, "app", "1.0");

        await BuildOrchestrator(cache, scanner).CheckAsync([record]);

        await Assert.That(scanner.CheckedNames).IsEquivalentTo(new[] { "app" });
        await Assert.That(record.CheckedAt).IsNull();
        var (state, entry) = cache.Lookup("S|app");
        await Assert.That(state).IsEqualTo(CacheState.Fresh);
        await Assert.That(entry!.Latest).IsEqualTo("2.0");
    }

    [Test]
    public async Task CheckAsync_UncheckedResult_IsNotCached()
    {
        // Breaks if a result the scanner marks as unchecked is recorded: a fresh hit cannot restore that mark.
        var cache = NewCache(new FakeTimeProvider(Start));
        var scanner = CachingScanner(record =>
        {
            record.CheckFailed = true;
            return (record, false);
        });
        var record = Record(scanner, "app", "1.0");

        await BuildOrchestrator(cache, scanner).CheckAsync([record]);

        await Assert.That(cache.Lookup("S|app").State).IsEqualTo(CacheState.Missing);
    }

    [Test]
    public async Task CheckAsync_ResultMarkedSkipCache_IsNotCached()
    {
        // Breaks if a result that hides a failed lookup is recorded as a real answer.
        var cache = NewCache(new FakeTimeProvider(Start));
        var scanner = CachingScanner(record =>
        {
            record.SkipCache = true;
            return (record, false);
        });
        var record = Record(scanner, "app", "1.0");

        await BuildOrchestrator(cache, scanner).CheckAsync([record]);

        await Assert.That(cache.Lookup("S|app").State).IsEqualTo(CacheState.Missing);
    }

    [Test]
    public async Task CheckAsync_ErrorWithStaleEntry_UsesStaleValueAndKeepsItsTime()
    {
        // Breaks if a failed check drops the stale fallback, hides the error, or stamps a new time.
        var clock = new FakeTimeProvider(Start);
        var cache = NewCache(clock);
        cache.Record("S|app", "2.0", null, null);
        clock.Now = Start.AddHours(13);
        var scanner = CachingScanner(record => (record, true));
        var record = Record(scanner, "app", "1.0");

        var (_, updates, errors) = await BuildOrchestrator(cache, scanner).CheckAsync([record]);

        await Assert.That(scanner.CheckedNames).IsEquivalentTo(new[] { "app" });
        await Assert.That(record.App.LatestVersion).IsEqualTo("2.0");
        await Assert.That(record.IsStale).IsTrue();
        await Assert.That(record.CheckedAt).IsEqualTo(Start);
        await Assert.That((updates, errors)).IsEqualTo((1, 1));
        await Assert.That(cache.Lookup("S|app").Entry!.CheckedAt).IsEqualTo(Start);
    }

    [Test]
    public async Task CheckAsync_AgingEntry_UsesTheNewAnswerWhenItArrivesInTime()
    {
        // Breaks if an entry older than 10 min is shown without asking the source: a new release then stays hidden.
        var clock = new FakeTimeProvider(Start);
        var cache = NewCache(clock);
        cache.Record("S|app", "6.12.15", null, null);
        clock.Now = Start.AddHours(1);
        var scanner = CachingScanner(record =>
        {
            record.App.LatestVersion = "6.12.16";
            return (record, false);
        });
        var record = Record(scanner, "app", "6.12.15");

        var (_, updates, _) = await BuildOrchestrator(cache, Timeout.InfiniteTimeSpan, scanner).CheckAsync([record]);

        await Assert.That(updates).IsEqualTo(1);
        await Assert.That(record.CheckedAt).IsNull();
        await Assert.That(cache.Lookup("S|app").Entry).IsEqualTo(new CachedCheck("6.12.16", null, null, Start.AddHours(1)));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CheckAsync_AgingEntry_UsesTheSavedValueWhenTheSourceIsLate(bool reportsCancelAsError)
    {
        // Breaks if a late source blocks the run, counts as a failed check, or gets a new check time.
        var clock = new FakeTimeProvider(Start);
        var cache = NewCache(clock);
        cache.Record("S|app", "2.0", null, null);
        clock.Now = Start.AddHours(1);
        var scanner = new FakeScanner
        {
            Name = "S",
            Kind = AppKind.App,
            CacheKey = record => record.App.Name,
            OnCheckAsync = async (record, token) =>
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                catch (OperationCanceledException) when (reportsCancelAsError)
                {
                }

                return (record, true);
            },
        };
        var record = Record(scanner, "app", "1.0");

        var result = await BuildOrchestrator(cache, TimeSpan.FromMilliseconds(20), scanner).CheckAsync([record]);

        await Assert.That(result).IsEqualTo((1, 1, 0));
        await Assert.That(record.App.LatestVersion).IsEqualTo("2.0");
        await Assert.That(record.CheckedAt).IsEqualTo(Start);
        await Assert.That(record.IsStale).IsFalse();
        await Assert.That(cache.Lookup("S|app").Entry!.CheckedAt).IsEqualTo(Start);
    }

    [Test]
    public async Task CheckAsync_StaleAndNewItems_AreWaitedForAfterTheLimit()
    {
        // Breaks if the limit also cuts items with no usable saved value. "aging" is cut first, and only then can the others finish.
        var clock = new FakeTimeProvider(Start);
        var cache = NewCache(clock);
        cache.Record("S|stale", "2.0", null, null);
        clock.Now = Start.AddHours(6);
        cache.Record("S|aging", "2.0", null, null);
        clock.Now = Start.AddHours(7);
        var limitReached = new TaskCompletionSource();
        var scanner = new FakeScanner
        {
            Name = "S",
            Kind = AppKind.App,
            CacheKey = record => record.App.Name,
            OnCheckAsync = async (record, token) =>
            {
                if (record.App.Name == "aging")
                {
                    await using var registration = token.Register(() => limitReached.TrySetResult());
                    await Task.Delay(Timeout.Infinite, token);
                }

                await limitReached.Task.WaitAsync(token);
                record.App.LatestVersion = "3.0";
                return (record, false);
            },
        };
        var records = new[] { Record(scanner, "stale", "1.0"), Record(scanner, "new", "1.0"), Record(scanner, "aging", "1.0") };

        var result = await BuildOrchestrator(cache, TimeSpan.FromMilliseconds(20), scanner).CheckAsync(records);

        await Assert.That(result).IsEqualTo((3, 3, 0));
        await Assert.That(string.Join(", ", records.Select(r => r.App.LatestVersion))).IsEqualTo("3.0, 3.0, 2.0");
    }

    [Test]
    public async Task CheckAsync_CancelledRun_Throws()
    {
        // Breaks if a user's Ctrl+C is taken for the limit and the run goes on with saved values.
        var clock = new FakeTimeProvider(Start);
        var cache = NewCache(clock);
        cache.Record("S|app", "2.0", null, null);
        clock.Now = Start.AddHours(1);
        using var cts = new CancellationTokenSource();
        var scanner = new FakeScanner
        {
            Name = "S",
            Kind = AppKind.App,
            CacheKey = record => record.App.Name,
            OnCheckAsync = async (record, token) =>
            {
                await cts.CancelAsync();
                token.ThrowIfCancellationRequested();
                return (record, false);
            },
        };

        await Assert.That(async () => await BuildOrchestrator(cache, Timeout.InfiniteTimeSpan, scanner).CheckAsync([Record(scanner, "app", "1.0")], cancellationToken: cts.Token))
            .Throws<OperationCanceledException>();
    }

    [Test]
    [Arguments("not on Marketplace", null, 0)]
    [Arguments(null, "2.0", 1)]
    public async Task CheckAsync_UncacheableResult_UsesTheSavedValueOnlyWhenTheLookupFailed(
        string? noSourceReason,
        string? expectedLatest,
        int expectedUpdates)
    {
        // Breaks if an extension that left its marketplace still shows the update saved before that, or if a
        // hidden lookup failure (no reason set) stops using the saved value.
        var clock = new FakeTimeProvider(Start);
        var cache = NewCache(clock);
        cache.Record("S|app", "2.0", null, null);
        clock.Now = Start.AddHours(1);
        var scanner = CachingScanner(record =>
        {
            record.NoSourceReason = noSourceReason;
            record.SkipCache = true;
            return (record, false);
        });
        var record = Record(scanner, "app", "1.0");

        var (_, updates, _) = await BuildOrchestrator(cache, Timeout.InfiniteTimeSpan, scanner).CheckAsync([record]);

        await Assert.That(record.App.LatestVersion).IsEqualTo(expectedLatest);
        await Assert.That(updates).IsEqualTo(expectedUpdates);
    }

    [Test]
    public async Task CheckAsync_Refresh_IgnoresFreshEntryAndRewritesIt()
    {
        var clock = new FakeTimeProvider(Start);
        var cache = NewCache(clock);
        cache.Record("S|app", "2.0", null, null);
        clock.Now = Start.AddMinutes(5);
        var scanner = CachingScanner(record =>
        {
            record.App.LatestVersion = "3.0";
            return (record, false);
        });
        var record = Record(scanner, "app", "1.0");

        await BuildOrchestrator(cache, scanner).CheckAsync([record], refresh: true);

        await Assert.That(scanner.CheckedNames).IsEquivalentTo(new[] { "app" });
        await Assert.That(record.App.LatestVersion).IsEqualTo("3.0");
        var entry = cache.Lookup("S|app").Entry!;
        await Assert.That(entry.Latest).IsEqualTo("3.0");
        await Assert.That(entry.CheckedAt).IsEqualTo(Start.AddMinutes(5));
    }

    [Test]
    public async Task CheckAsync_AppWithoutKey_IsCheckedEveryRun()
    {
        // Breaks if apps whose scanner gives no key are cached anyway; the keyed app proves caching works.
        var cache = NewCache(new FakeTimeProvider(Start));
        var scanner = new FakeScanner
        {
            Name = "S",
            Kind = AppKind.App,
            CacheKey = record => record.App.Name == "keyed" ? "keyed" : null,
            OnCheck = record =>
            {
                record.App.LatestVersion = "2.0";
                return (record, false);
            },
        };
        var orchestrator = BuildOrchestrator(cache, scanner);

        await orchestrator.CheckAsync([Record(scanner, "keyed", "1.0"), Record(scanner, "plain", "1.0")]);
        await orchestrator.CheckAsync([Record(scanner, "keyed", "1.0"), Record(scanner, "plain", "1.0")]);

        await Assert.That(scanner.CheckedNames.Count(n => n == "keyed")).IsEqualTo(1);
        await Assert.That(scanner.CheckedNames.Count(n => n == "plain")).IsEqualTo(2);
    }

    private static AppRecord Record(
        FakeScanner source,
        string name,
        string installed,
        AppKind kind = AppKind.App)
    {
        var app = new DiscoveredApp(source, name, new AppIdentifier(source.Name, source.DisplayName), kind)
        {
            InstalledVersion = installed,
            Attribute = AppAttribute.App,
        };
        return new AppRecord(app);
    }

    private static CheckOrchestrator BuildOrchestrator(params IScanner[] scanners) =>
        BuildOrchestrator(NewCache(new FakeTimeProvider(Start)), scanners);

    private static CheckOrchestrator BuildOrchestrator(CheckCache cache, params IScanner[] scanners) =>
        new(scanners, cache, new LiveProgressRenderer(scanners), NullLogger<CheckOrchestrator>.Instance);

    private static CheckOrchestrator BuildOrchestrator(
        CheckCache cache,
        TimeSpan agingLimit,
        params IScanner[] scanners) =>
        new(scanners, cache, new LiveProgressRenderer(scanners), NullLogger<CheckOrchestrator>.Instance) { AgingLimit = agingLimit };

    // Never loaded or saved: the file path only has to be unique.
    private static CheckCache NewCache(TimeProvider clock) =>
        new(Path.Combine(Path.GetTempPath(), $"apps-cache-{Guid.NewGuid():N}.json"), "1.0.0", clock);

    private static FakeScanner CachingScanner(Func<AppRecord, (AppRecord App, bool Error)> onCheck) =>
        new()
        {
            Name = "S",
            Kind = AppKind.App,
            CacheKey = record => record.App.Name,
            OnCheck = onCheck,
        };
}
