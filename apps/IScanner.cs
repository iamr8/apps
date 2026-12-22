namespace apps;

/// <summary>
/// A discovery plugin that finds installed applications, runtimes, or packages.
/// Each scanner is registered with DI and automatically picked up by ScanOrchestrator.
/// </summary>
public interface IScanner
{
    /// <summary>Human-readable name used for logging and --source filtering (e.g. "Homebrew", "AppStore").</summary>
    string Name { get; }

    /// <summary>Human-readable label shown in the <c>Source</c> output column (e.g. "App Store", ".NET").</summary>
    string DisplayName { get; }

    /// <summary>Human-readable category label shown in the progress checklist.</summary>
    string ProgressLabel => DisplayName;

    /// <summary>Singular name for an item reported by this scanner.</summary>
    string ProgressItemNoun => "item";

    OS SupportedOS { get; }
    AppKind Kind { get; }
    
    bool IsAvailable();

    /// <summary>
    /// When <see langword="true"/>, a colon-delimited version tag is stripped from the display
    /// name before rendering (e.g. Docker <c>repo:tag</c> → <c>repo</c>).
    /// </summary>
    bool StripTagFromDisplayName => false;

    /// <summary>
    /// Yields discovered apps as they are found.
    /// Implementations MUST be async-streaming — write to the channel and yield;
    /// do not buffer the entire result set before returning.
    /// </summary>
    IAsyncEnumerable<DiscoveredApp> ScanAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// A warning about this run's results, shown after the summary. <see langword="null"/> when there is none.
    /// </summary>
    string? Notice => null;

    IAsyncEnumerable<(AppRecord App, bool Error)> CheckAsync(AppRecord[] apps, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the key that names where <paramref name="record"/>'s latest version comes from, so its
    /// check result can be cached between runs. <see langword="null"/> means "do not cache this app".
    /// The key must never contain the installed version.
    /// </summary>
    string? GetCacheKey(AppRecord record) => null;

    /// <summary>
    /// Called for every checked app, whether its result came from the network or the cache, after the
    /// result was cached. Lets a scanner mark apps it could not resolve.
    /// </summary>
    void ClassifyResult(AppRecord record, bool error)
    {
    }
}