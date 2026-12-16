using apps.Tests.Fakes;

namespace apps.Tests;

/// <summary>
/// Covers <see cref="CheckCache"/>: soft and hard TTL rules, the clock guard, and the load and
/// atomic save of the cache file. Each test uses its own temp folder and a fake clock.
/// </summary>
public sealed class CheckCacheTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private string _dir = null!;
    private string _file = null!;

    [Before(Test)]
    public void CreateTempDir()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"apps-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _file = Path.Combine(_dir, "cache.json");
    }

    [After(Test)]
    public void DeleteTempDir()
    {
        Directory.Delete(_dir, recursive: true);
    }

    [Test]
    public async Task Lookup_FoundEntryYoungerThan12Hours_IsFresh()
    {
        // Breaks if the soft TTL for found results is ignored or shorter than 12 h.
        var clock = new FakeTimeProvider(Start);
        var cache = new CheckCache(_file, "1.0.0", clock);
        cache.Record("k", "2.0", null, null);

        clock.Now = Start.AddHours(11);
        var (state, entry) = cache.Lookup("k");

        await Assert.That(state).IsEqualTo(CacheState.Fresh);
        await Assert.That(entry!.Latest).IsEqualTo("2.0");
    }

    [Test]
    public async Task Lookup_FoundEntry13HoursOld_IsStale()
    {
        var clock = new FakeTimeProvider(Start);
        var cache = new CheckCache(_file, "1.0.0", clock);
        cache.Record("k", "2.0", null, null);

        clock.Now = Start.AddHours(13);

        await Assert.That(cache.Lookup("k").State).IsEqualTo(CacheState.Stale);
    }

    [Test]
    public async Task Lookup_Entry8DaysOld_IsMissing()
    {
        // Breaks if the 7-day hard TTL is not applied.
        var clock = new FakeTimeProvider(Start);
        var cache = new CheckCache(_file, "1.0.0", clock);
        cache.Record("k", "2.0", null, null);

        clock.Now = Start.AddDays(6);
        await Assert.That(cache.Lookup("k").State).IsEqualTo(CacheState.Stale);

        clock.Now = Start.AddDays(8);
        await Assert.That(cache.Lookup("k").State).IsEqualTo(CacheState.Missing);
    }

    [Test]
    public async Task Lookup_NotFoundEntry7HoursOld_IsStale_WhileFoundEntryIsFresh()
    {
        // Breaks if "not found" entries share the 12 h soft TTL instead of 6 h.
        var clock = new FakeTimeProvider(Start);
        var cache = new CheckCache(_file, "1.0.0", clock);
        cache.Record("found", "2.0", null, null);
        cache.Record("missing", null, null, null);

        clock.Now = Start.AddHours(7);

        await Assert.That(cache.Lookup("missing").State).IsEqualTo(CacheState.Stale);
        await Assert.That(cache.Lookup("found").State).IsEqualTo(CacheState.Fresh);
    }

    [Test]
    public async Task Lookup_EntryDatedInTheFuture_IsMissing()
    {
        // Breaks if a clock moved backwards makes an entry look fresh forever.
        var clock = new FakeTimeProvider(Start);
        var cache = new CheckCache(_file, "1.0.0", clock);
        cache.Record("k", "2.0", null, null);
        await Assert.That(cache.Lookup("k").State).IsEqualTo(CacheState.Fresh);

        clock.Now = Start.AddHours(-1);
        await Assert.That(cache.Lookup("k").State).IsEqualTo(CacheState.Missing);
    }

    [Test]
    public async Task SaveThenLoad_KeepsEveryField()
    {
        var clock = new FakeTimeProvider(Start);
        var writer = new CheckCache(_file, "1.0.0", clock);
        writer.Record("k", "5.1", "510", "Widget app");
        await writer.SaveAsync();

        var reader = new CheckCache(_file, "1.0.0", clock);
        await reader.LoadAsync();
        var (state, entry) = reader.Lookup("k");

        await Assert.That(state).IsEqualTo(CacheState.Fresh);
        await Assert.That(entry).IsEqualTo(new CachedCheck("5.1", "510", "Widget app", Start));
    }

    [Test]
    [Arguments("{ not json")]
    [Arguments("""{ "schema": 99, "apps_version": "1.0.0", "entries": { "k": { "latest": "2.0", "checked_at": "2026-12-15T12:00:00+00:00" } } }""")]
    [Arguments("""{ "schema": 1, "apps_version": "0.9.0", "entries": { "k": { "latest": "2.0", "checked_at": "2026-12-15T12:00:00+00:00" } } }""")]
    public async Task LoadAsync_UnusableFile_StartsEmpty(string content)
    {
        // Breaks if a corrupt file throws, or if another schema or apps version is trusted.
        await File.WriteAllTextAsync(_file, content);
        var cache = new CheckCache(_file, "1.0.0", new FakeTimeProvider(Start));

        await cache.LoadAsync();

        await Assert.That(cache.Lookup("k").State).IsEqualTo(CacheState.Missing);
        cache.Record("other", "1.0", null, null);
        await Assert.That(cache.Lookup("other").State).IsEqualTo(CacheState.Fresh);
    }

    [Test]
    public async Task LoadAsync_SameSchemaAndVersion_ReadsEntries()
    {
        // Guards the test above: the same file with the matching schema and version must load.
        await File.WriteAllTextAsync(_file, """{ "schema": 1, "apps_version": "1.0.0", "entries": { "k": { "latest": "2.0", "checked_at": "2026-12-15T12:00:00+00:00" } } }""");
        var cache = new CheckCache(_file, "1.0.0", new FakeTimeProvider(Start));

        await cache.LoadAsync();

        await Assert.That(cache.Lookup("k").State).IsEqualTo(CacheState.Fresh);
    }

    [Test]
    public async Task SaveAsync_DropsEntriesOlderThanHardTtl()
    {
        var clock = new FakeTimeProvider(Start);
        var writer = new CheckCache(_file, "1.0.0", clock);
        writer.Record("old", "1.0", null, null);
        clock.Now = Start.AddDays(8);
        writer.Record("new", "2.0", null, null);
        await writer.SaveAsync();

        var content = await File.ReadAllTextAsync(_file);

        await Assert.That(content).DoesNotContain("\"old\"");
        await Assert.That(content).Contains("\"new\"");
    }

    [Test]
    public async Task SaveAsync_ReplacesFileAndLeavesNoTempFile()
    {
        // Breaks if the save writes beside the file and forgets the temp copy, or appends to the old file.
        await File.WriteAllTextAsync(_file, "old content");
        var cache = new CheckCache(_file, "1.0.0", new FakeTimeProvider(Start));
        cache.Record("k", "2.0", null, null);

        await cache.SaveAsync();

        await Assert.That(Directory.GetFiles(_dir)).IsEquivalentTo(new[] { _file });
        await Assert.That(await File.ReadAllTextAsync(_file)).DoesNotContain("old content");
    }

    [Test]
    public async Task RecordAndLookup_FromManyThreadsAtOnce_LoseNoEntry()
    {
        // Breaks if the entry map is touched without the lock: concurrent check groups record and look up together.
        const int threads = 16, keysPerThread = 500;
        var cache = new CheckCache(_file, "1.0.0", new FakeTimeProvider(Start));

        await Task.WhenAll(Enumerable.Range(0, threads).Select(t => Task.Run(() =>
        {
            for (var i = 0; i < keysPerThread; i++)
            {
                cache.Record($"t{t}-k{i}", $"{t}.{i}", null, null);
                cache.Lookup($"t{(t + 1) % threads}-k{i}");
            }
        })));

        var wrong = Enumerable.Range(0, threads)
            .SelectMany(t => Enumerable.Range(0, keysPerThread).Select(i => (Key: $"t{t}-k{i}", Expected: $"{t}.{i}")))
            .Count(k => cache.Lookup(k.Key) is not (CacheState.Fresh, { } entry) || entry.Latest != k.Expected);
        await Assert.That(wrong).IsEqualTo(0);
    }

    [Test]
    public async Task SaveAsync_FromManyRunsAtOnce_LeavesOneCompleteFile()
    {
        // Breaks if a save writes the file in place: parallel runs would leave a torn or mixed file.
        const int writers = 8, rounds = 20, entriesPerWriter = 200;
        var clock = new FakeTimeProvider(Start);

        for (var round = 0; round < rounds; round++)
        {
            await Task.WhenAll(Enumerable.Range(0, writers).Select(w => Task.Run(async () =>
            {
                var cache = new CheckCache(_file, "1.0.0", clock);
                for (var i = 0; i < entriesPerWriter; i++)
                {
                    cache.Record($"w{w}-k{i}", $"{round}.{i}", null, null);
                }

                await cache.SaveAsync();
            })));

            var reader = new CheckCache(_file, "1.0.0", clock);
            await reader.LoadAsync();
            var completeWriters = Enumerable.Range(0, writers)
                .Count(w => Enumerable.Range(0, entriesPerWriter).All(i => reader.Lookup($"w{w}-k{i}").State == CacheState.Fresh));
            await Assert.That(completeWriters).IsEqualTo(1);
        }

        await Assert.That(Directory.GetFiles(_dir)).IsEquivalentTo(new[] { _file });
    }
}
