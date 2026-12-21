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

        // Fan every scanner's CheckAsync out concurrently and merge the results through a single
        // bounded channel. A slow scanner (e.g. per-cask Homebrew lookups) no longer blocks the
        // others, and all mutation of the counters/list happens on the single reader below.
        await foreach (var (app, error) in appGroups.WhenAll<(IScanner Scanner, AppRecord[] Apps), (AppRecord App, bool Error)>(
                           onPublication: (group, writer, token) => RunCheckGroupAsync(group, refresh, writer, token),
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
            renderer.RenderCheckProgress(app.App.Source.Name, app.HasUpdate, error, app.CheckFailed && !error);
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
    /// Answers fresh cache hits without the scanner, checks the rest, records successful results,
    /// and falls back to a cached value when a check fails.
    /// </summary>
    private async Task RunCheckGroupAsync(
        (IScanner Scanner, AppRecord[] Apps) group,
        bool refresh,
        ChannelWriter<(AppRecord App, bool Error)> writer,
        CancellationToken cancellationToken)
    {
        renderer.RenderCheckActive(group.Scanner.Name);

        var keys = new Dictionary<AppRecord, string>();
        var misses = new List<AppRecord>(group.Apps.Length);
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

            misses.Add(app);
        }

        if (misses.Count == 0)
        {
            return;
        }

        await foreach (var (app, error) in group.Scanner.CheckAsync(misses.ToArray(), cancellationToken).ConfigureAwait(false))
        {
            if (keys.TryGetValue(app, out var key))
            {
                if (!error && !app.CheckFailed && !app.SkipCache)
                {
                    cache.Record(key, app.App.LatestVersion, app.App.LatestBuildNumber, app.App.Description);
                }
                else if (cache.Lookup(key).Entry is { } fallback)
                {
                    ApplyCached(app, fallback, stale: true);
                }
            }

            await writer.WriteAsync((app, error), cancellationToken).ConfigureAwait(false);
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