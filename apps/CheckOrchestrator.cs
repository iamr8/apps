using System.Threading.Channels;

using apps.Components;

using Microsoft.Extensions.Logging;

namespace apps;

/// <summary>
/// Stage 2 of the pipeline: groups apps by their resolved UpdateMethod,
/// starts all checker groups concurrently, and streams results through a
/// bounded channel. Each result is applied back to its <see cref="AppRecord"/>
/// in-memory so the caller can inspect update status after this stage.
///
/// Results print to the terminal as each check completes — no waiting for
/// the full batch.
/// </summary>
public sealed class CheckOrchestrator(
    IEnumerable<IScanner> scanners,
    CheckCache cache,
    LiveProgressRenderer renderer,
    ILogger<CheckOrchestrator> logger)
{
    /// <summary>
    /// How long the check stage waits for apps whose cached result is <see cref="CacheState.Aging"/>.
    /// After it, their cached result is used.
    /// </summary>
    internal TimeSpan AgingLimit { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Groups apps by update method, fans out all checkers concurrently, applies results
    /// back to the <see cref="AppRecord"/> objects in-memory, and streams progress to the terminal.
    /// Returns a (total, updates, errors) summary tuple. With <paramref name="refresh"/>, fresh cache
    /// entries are ignored and every cacheable app is checked over the network.
    /// </summary>
    public async Task<(int Total, int Updates, int Errors)> CheckAsync(
        IReadOnlyList<AppRecord> apps,
        bool refresh = false,
        CancellationToken cancellationToken = default)
    {
        var appGroups = new List<(IScanner Scanner, AppRecord[] Apps)>();
        foreach (var scanner in scanners)
        {
            var scannerApps = apps.Where(c => c.App.Source.Name == scanner.Name && !c.App.IsDisabled);
            var allApps = scannerApps
                .Concat(scannerApps.Where(c => c.SubApps?.Any() == true).SelectMany(c => c.SubApps!))
                .ToDictionary(c => c);
            var groupedByScanner = allApps.Where(c => scanner.Kind.HasFlag(c.Value.App.Kind)).Select(c => c.Value).ToArray();
            if (groupedByScanner.Length == 0)
            {
                continue;
            }

            appGroups.Add((scanner, groupedByScanner));
        }

        renderer.StartCheck(appGroups.Select(g => (g.Scanner, g.Apps.Length)).ToArray());

        // Periodic timer to animate the check checklist and refresh elapsed time.
        using var timerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timerTask = renderer.RunCheckTimerAsync(timerCts.Token);

        int total = 0, errors = 0;
        var checkedApps = new List<AppRecord>();

        // One limit for the whole stage, so aging apps never add more than AgingLimit to the run.
        using var agingCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        agingCts.CancelAfter(AgingLimit);

        // Fan every scanner's CheckAsync out concurrently and merge the results through a single
        // bounded channel. A slow scanner (e.g. per-cask Homebrew lookups) no longer blocks the
        // others, and all mutation of the counters/list happens on the single reader below.
        await foreach (var (app, error) in appGroups.WhenAll<(IScanner Scanner, AppRecord[] Apps), (AppRecord App, bool Error)>(
                           onPublication: (group, writer, token) => RunCheckGroupAsync(group, refresh, writer, agingCts.Token, token),
                           cancellationToken: cancellationToken))
        {
            total++;

            if (error)
            {
                errors++;
            }

            app.App.Source.ClassifyResult(app, error);
            app.CheckFailed = app.CheckFailed || error;
            checkedApps.Add(app);
            renderer.RenderCheckProgress(app.App.Source.Name, app.HasUpdate, error);
        }

        await timerCts.CancelAsync().ConfigureAwait(false);
        try
        {
            await timerTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timerCts.IsCancellationRequested)
        {
            logger.LogDebug("Check progress timer cancelled");
        }

        var updates = checkedApps.Count(c => c.HasUpdate);
        renderer.RenderCheckComplete();
        logger.LogInformation(
            "Check complete: {Total} checked, {Updates} updates, {Errors} errors",
            total, updates, errors);

        return (total, updates, errors);
    }

    /// <summary>
    /// Answers fresh cache hits without the scanner and checks the rest. Aging apps are checked
    /// separately, because only they have a cached value that is good enough to stop waiting for.
    /// </summary>
    private async Task RunCheckGroupAsync(
        (IScanner Scanner, AppRecord[] Apps) group,
        bool refresh,
        ChannelWriter<(AppRecord App, bool Error)> writer,
        CancellationToken agingToken,
        CancellationToken cancellationToken)
    {
        renderer.RenderCheckActive(group.Scanner.Name);

        var keys = new Dictionary<AppRecord, string>();
        var misses = new List<AppRecord>(group.Apps.Length);
        var aging = new Dictionary<AppRecord, CachedCheck>();
        foreach (var app in group.Apps)
        {
            var key = group.Scanner.GetCacheKey(app);
            if (key is null)
            {
                misses.Add(app);
                continue;
            }

            key = $"{group.Scanner.Name}|{key}";
            keys[app] = key;

            var (state, entry) = cache.Lookup(key);
            if (!refresh && state == CacheState.Fresh)
            {
                ApplyCached(app, entry!, stale: false);
                await writer.WriteAsync((app, false), cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!refresh && state == CacheState.Aging)
            {
                aging.Add(app, entry!);
                continue;
            }

            misses.Add(app);
        }

        await Task.WhenAll(
            CheckAndWaitAsync(group.Scanner, misses, keys, writer, cancellationToken),
            CheckAgingAsync(group.Scanner, aging, keys, writer, agingToken, cancellationToken)).ConfigureAwait(false);
    }

    private async Task CheckAndWaitAsync(
        IScanner scanner,
        List<AppRecord> apps,
        Dictionary<AppRecord, string> keys,
        ChannelWriter<(AppRecord App, bool Error)> writer,
        CancellationToken cancellationToken)
    {
        if (apps.Count == 0)
        {
            return;
        }

        await foreach (var (app, error) in scanner.CheckAsync(apps.ToArray(), cancellationToken).ConfigureAwait(false))
        {
            RecordOrFallBack(app, error, keys);
            await writer.WriteAsync((app, error), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Checks aging apps until <paramref name="agingToken"/> stops the check. Apps without an answer by
    /// then use their cached value and keep its check time, so a later run asks for them again.
    /// </summary>
    private async Task CheckAgingAsync(
        IScanner scanner,
        Dictionary<AppRecord, CachedCheck> apps,
        Dictionary<AppRecord, string> keys,
        ChannelWriter<(AppRecord App, bool Error)> writer,
        CancellationToken agingToken,
        CancellationToken cancellationToken)
    {
        if (apps.Count == 0)
        {
            return;
        }

        var late = apps.Keys.ToHashSet();
        try
        {
            await foreach (var (app, error) in scanner.CheckAsync(apps.Keys.ToArray(), agingToken).ConfigureAwait(false))
            {
                // A scanner may report the stopped request as a failed check. The app is late then.
                if (error && agingToken.IsCancellationRequested)
                {
                    continue;
                }

                late.Remove(app);
                RecordOrFallBack(app, error, keys);
                await writer.WriteAsync((app, error), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (agingToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug("{Scanner}: {Count} checks took too long, using their cached results", scanner.Name, late.Count);
        }

        if (!agingToken.IsCancellationRequested)
        {
            return;
        }

        foreach (var app in late)
        {
            ApplyCached(app, apps[app], stale: false);
            await writer.WriteAsync((app, false), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Records a successful result, or uses the cached value when the check failed. An app that is known to
    /// have no update source does not get it, because a version cached before it lost its source is wrong now.
    /// </summary>
    private void RecordOrFallBack(AppRecord app, bool error, Dictionary<AppRecord, string> keys)
    {
        if (!keys.TryGetValue(app, out var key))
        {
            return;
        }

        if (!error && !app.CheckFailed && !app.SkipCache)
        {
            cache.Record(key, app.App.LatestVersion, app.App.LatestBuildNumber, app.App.Description);
        }
        else if (app.NoSourceReason is null && cache.Lookup(key).Entry is { } fallback)
        {
            ApplyCached(app, fallback, stale: true);
        }
    }

    private static void ApplyCached(AppRecord app, CachedCheck entry, bool stale)
    {
        app.App.LatestVersion = entry.Latest;
        app.App.LatestBuildNumber = entry.LatestBuild;
        app.App.Description ??= entry.Description;
        app.CheckedAt = entry.CheckedAt;
        app.IsStale = stale;
    }
}