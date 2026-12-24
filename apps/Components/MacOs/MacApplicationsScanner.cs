using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using System.Xml;

using Microsoft.Extensions.Logging;

namespace apps.Components.MacOs;

/// <summary>
/// Discovers GUI .app bundles by walking well-known macOS application directories at depth 1.
/// Reads each bundle's Info.plist to extract name, version, bundle ID, and Sparkle feed URL.
///
/// Apple / OS system apps — bundles whose <c>CFBundleIdentifier</c> starts with
/// <c>com.apple.</c>, or any bundle under <c>/System/Applications</c> — are tagged
/// <see cref="AppKind.SystemApp"/> with <c>SuggestedMethod = None</c> so they are
/// tracked for inventory but never subjected to update checks.
/// All other apps are tagged <see cref="AppKind.App"/>.
/// </summary>
public sealed partial class MacApplicationsScanner(
    PlistReader plistReader,
    IProcessRunner runner,
    IHttpClientFactory httpClientFactory,
    ILogger<MacApplicationsScanner> logger)
    : IScanner
{
    private Dictionary<string, bool> _appsExecutablePaths = [];
    private string? _brewExecutablePath;

    // Homebrew's own HOMEBREW_API_AUTO_UPDATE_SECS default, so a release is seen as soon as brew sees it.
    internal static readonly TimeSpan DefaultBrewCacheMaxAge = TimeSpan.FromSeconds(450);

    // The download normally takes about 0.5 s, so one that needs longer than this means a slow server.
    private const int BrewDownloadLimitSeconds = 3;

    // Older data waits for the full download, so a connection that is always slow still gets new releases.
    private static readonly TimeSpan BrewDownloadLimitMaxAge = TimeSpan.FromHours(24);

    private static readonly HashSet<string> ChannelMarkers = new(StringComparer.Ordinal)
    {
        "beta", "nightly", "insiders", "insider", "preview", "canary", "dev", "alpha", "rc"
    };

    private const int MaxFuzzyCaskCandidates = 6;

    /// <summary>
    /// The full Homebrew cask token list, used by the fuzzy fallback when a derived token does not
    /// equal the real cask token. Loaded lazily from the local Homebrew cache and empty when Homebrew
    /// is not installed. Overridable in tests.
    /// </summary>
    internal Lazy<string[]> CaskTokenNames { get; init; } = new(LoadCaskTokenNames);

    /// <summary>Finds the cask of an app that no name-derived token leads to. Settable in tests to isolate its file.</summary>
    internal CaskBundleIndex CaskIndex { get; init; } = new(httpClientFactory, CaskBundleIndex.DefaultPath, TimeProvider.System, logger);

    /// <summary>The Homebrew executable found by <see cref="IsAvailable"/>. Settable in tests to skip the filesystem probe.</summary>
    internal string? BrewExecutablePath
    {
        get => _brewExecutablePath;
        init => _brewExecutablePath = value;
    }

    /// <summary>The curl config that limits Homebrew's downloads. Settable in tests to isolate the file.</summary>
    internal string BrewCurlConfigPath { get; init; } = Path.Join(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".local", "share", "apps", "brew-curlrc");

    /// <summary>The app folders to scan, each flagged when it holds system apps. Settable in tests to skip the filesystem probe.</summary>
    internal Dictionary<string, bool> AppRoots
    {
        init => _appsExecutablePaths = value;
    }

    public string Name => "Application";

    /// <inheritdoc/>
    public string DisplayName => "Application";

    /// <inheritdoc/>
    public string ProgressLabel => "Applications";

    /// <inheritdoc/>
    public string ProgressItemNoun => "app";

    /// <inheritdoc/>
    public string? Notice { get; private set; }

    public OS SupportedOS => OS.MacOS;
    public AppKind Kind => AppKind.App | AppKind.Extension | AppKind.Package;

    private readonly ConcurrentDictionary<string, DiscoveredApp> _scannedApps = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc/>
    public bool IsAvailable()
    {
        var scanRoots = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            { "/Applications", false },
            { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications"), false },
            { "/Applications/Utilities", false },
            { "/System/Applications", true }
        };
        _appsExecutablePaths = scanRoots.Keys.Where(Directory.Exists).ToDictionary(path => path, path => scanRoots[path]);

        string[] candidates =
        [
            "/opt/homebrew/bin/brew",
            "/usr/local/bin/brew"
        ];
        _brewExecutablePath = candidates.FirstOrDefault(File.Exists);

        return _brewExecutablePath is not null || _appsExecutablePaths.Count > 0;
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<DiscoveredApp> ScanAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Started first: it needs nothing from the app scan and can take seconds.
        var brewInfo = ReadBrewInfoAsync(cancellationToken);

        await foreach (var app in EnumerateApps(cancellationToken))
        {
            _scannedApps[app.Name] = app;
            yield return app;
        }

        await foreach (var app in EnumerateHomebrew(brewInfo))
        {
            yield return app;
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// An app checked through a sub-app (its Homebrew cask) is resolved. A failed lookup that keeps its
    /// normal look (<see cref="AppRecord.SkipCache"/>) is left alone, as is a PWA, which has no update source
    /// of its own. An App Store app is never managed by something else: the App Store updates it. When the
    /// lookup found no Mac version, its listing is gone (delisted or replaced by a new app), so it is labeled.
    /// </remarks>
    public void ClassifyResult(AppRecord record, bool error)
    {
        var app = record.App;
        if (error
            || record.SkipCache
            || app.LatestVersion is not null
            || app.SubApps?.Any(s => s.LatestVersion is not null) == true
            || app.Attribute.HasFlag(AppAttribute.PwaApp))
        {
            return;
        }

        if (app.Attribute.HasFlag(AppAttribute.AppStoreApp))
        {
            record.NoSourceReason = "not in Mac App Store";
            logger.LogDebug("No Mac App Store listing for {AppName}", app.Name);
            return;
        }

        record.ManagedBy = ResolveManagedBy(app.BundleId, app.Path);
        record.CheckFailed = record.ManagedBy is null;
        logger.LogDebug("No update source for {AppName}; managed by: {ManagedBy}", app.Name, record.ManagedBy ?? "unknown, marked unchecked");
    }

    public async IAsyncEnumerable<(AppRecord App, bool Error)> CheckAsync(AppRecord[] apps, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var resolvedApps = new HashSet<AppRecord>();
        var erroredApps = new HashSet<AppRecord>();
        var nameGroups = apps.GroupBy(a => a.App.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.ToArray()).ToArray();
        await foreach (var (app, resolved, error) in nameGroups.WhenAll<AppRecord[], (AppRecord App, bool Resolved, bool Error)>(onPublication: CheckNameGroupAsync, cancellationToken: cancellationToken))
        {
            if (error)
            {
                erroredApps.Add(app);
            }

            if (!resolved)
            {
                continue;
            }

            erroredApps.Remove(app); // a later pass resolved it — no longer counts as a failed check
            resolvedApps.Add(app);
            yield return (app, error);
        }

        var stillUnresolved = apps.Where(a => !resolvedApps.Contains(a)).ToList();
        foreach (var record in stillUnresolved)
        {
            var errored = erroredApps.Contains(record);
            logger.LogDebug("Failed to resolve update information for {AppName}, skipping (errored: {Errored})", record.App.Name, errored);
            yield return (record, errored);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Follows the order of <c>CheckAppAsync</c>. An app with no update method of its own is looked
    /// up as a Homebrew cask, so its key is the path and bundle id that cask lookup derives from.
    /// Apps whose latest version came from local Homebrew data cost no request.
    /// </remarks>
    public string? GetCacheKey(AppRecord record)
    {
        var app = record.App;
        if (app.LatestVersion is not null || app.Attribute.HasFlag(AppAttribute.PwaApp))
        {
            return null;
        }

        if (app.Attribute.HasFlag(AppAttribute.HomebrewCask) || app.Attribute.HasFlag(AppAttribute.HomebrewFormula))
        {
            return $"cask|{app.Path}|{app.BundleId}";
        }

        if (app.Attribute.HasFlag(AppAttribute.SparkleFeed))
        {
            return $"sparkle|{app.UpdateInfo}";
        }

        // An Electron app without a feed falls back to the cask lookup, so it takes the cask key below.
        if (app.Attribute.HasFlag(AppAttribute.ElectronApp) && !app.Attribute.HasFlag(AppAttribute.AppStoreApp) && app.UpdateInfo is not null)
        {
            return $"electron|{app.UpdateInfo}";
        }

        if (app.Attribute.HasFlag(AppAttribute.AppStoreApp))
        {
            return $"itunes|{app.BundleId}";
        }

        return $"cask|{app.Path}|{app.BundleId}";
    }

    /// <summary>
    /// Checks apps that share a name: first by their own update method, then through Homebrew only when
    /// none of them resolved. Each group runs on its own, so a slow feed holds back only its own group.
    /// </summary>
    private async Task CheckNameGroupAsync(AppRecord[] group, ChannelWriter<(AppRecord App, bool Resolved, bool Error)> writer, CancellationToken cancellationToken)
    {
        var anyResolved = false;
        await foreach (var result in group.WhenAll<AppRecord, (AppRecord App, bool Resolved, bool Error)>(onPublication: CheckAppAsync, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            anyResolved |= result.Resolved;
            await writer.WriteAsync(result, cancellationToken).ConfigureAwait(false);
        }

        if (anyResolved)
        {
            return;
        }

        await foreach (var result in group.WhenAll<AppRecord, (AppRecord App, bool Resolved, bool Error)>(onPublication: CheckHomebrewAsync, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            await writer.WriteAsync(result, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CheckHomebrewAsync(AppRecord record, ChannelWriter<(AppRecord App, bool Resolved, bool Error)> writer, CancellationToken cancellationToken)
    {
        try
        {
            if (record.App.LatestVersion is not null)
            {
                logger.LogDebug("App {AppName} already has its latest version (v{LatestVersion}) resolved during discovery, skipping remote check", record.App.Name, record.App.LatestVersion);
                await writer.WriteAsync((record, true, false), cancellationToken).ConfigureAwait(false);
                return;
            }

            var tuple = await GetLatestVersionByCaskAsync(record, cancellationToken).ConfigureAwait(false);
            if (tuple is null)
            {
                logger.LogDebug("No Homebrew information found for {AppName}", record.App.Name);
                await writer.WriteAsync((record, false, false), cancellationToken).ConfigureAwait(false);
                return;
            }

            if (record.App.Description is null && tuple.Value.Description is not null)
            {
                record.App.Description = tuple.Value.Description; // enrich existing record with Homebrew API description if missing
            }

            record.App.LatestVersion = tuple.Value.LatestVersion;
            await writer.WriteAsync((record, true, false), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await writer.WriteAsync((record, false, true), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CheckAppAsync(AppRecord record, ChannelWriter<(AppRecord App, bool Resolved, bool Error)> writer, CancellationToken cancellationToken)
    {
        if (record.App.Attribute.HasFlag(AppAttribute.HomebrewCask) || record.App.Attribute.HasFlag(AppAttribute.HomebrewFormula))
        {
            // Will be published on its method-specific check.
            logger.LogDebug("App {AppName} has suggested Homebrew update method, skipping iTunes lookup", record.App.Name);
            return;
        }

        if (record.App.LatestVersion is not null)
        {
            logger.LogDebug("App {AppName} is already updated to v{Version}", record.App.Name, record.App.InstalledVersion);
            await writer.WriteAsync((record, true, false), cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            if (record.App.Attribute.HasFlag(AppAttribute.SparkleFeed))
            {
                if (await GetLatestVersionBySparkleAsync(record, cancellationToken))
                {
                    await writer.WriteAsync((record, true, false), cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            else if (record.App.Attribute.HasFlag(AppAttribute.ElectronApp) && !record.App.Attribute.HasFlag(AppAttribute.AppStoreApp))
            {
                if (await GetLatestVersionByElectronAsync(record, cancellationToken))
                {
                    await writer.WriteAsync((record, true, false), cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            else if (record.App.Attribute.HasFlag(AppAttribute.AppStoreApp))
            {
                if (await GetLatestVersionByITunesAsync(record, cancellationToken))
                {
                    await writer.WriteAsync((record, true, false), cancellationToken).ConfigureAwait(false);
                    return;
                }
                else
                {
                    // When an app has the App Store attribute, but we fail to get update information from iTunes,
                    // it may be due to a transient lookup failure or macOS System App (e.g., Safari).
                    logger.LogDebug("App {AppName} has the App Store attribute but failed to get update information from iTunes, skipping", record.App.Name);
                    await writer.WriteAsync((record, true, false), cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            else if (record.App.Attribute.HasFlag(AppAttribute.PwaApp))
            {
                // PWAs are typically distributed outside the App Store and may not have a Sparkle feed, so we'll skip them.
                logger.LogDebug("App {AppName} is identified as a PWA, which may not have a standard update mechanism", record.App.Name);
                await writer.WriteAsync((record, true, false), cancellationToken).ConfigureAwait(false);
                return;
            }
            else
            {
                // This app seems to be installed manually by the user, so we'll skip it.
                logger.LogDebug("App {AppName} has no identifiable update method (not Sparkle, Electron, or App Store), skipping", record.App.Name);
            }

            logger.LogDebug("No update information found for {AppName}", record.App.Name);
            await writer.WriteAsync((record, false, false), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await writer.WriteAsync((record, false, true), cancellationToken).ConfigureAwait(false);
        }
    }

    private async IAsyncEnumerable<DiscoveredApp> EnumerateApps([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (_appsExecutablePaths.Count == 0)
        {
            logger.LogWarning("No application directories found to scan");
            yield break;
        }

        foreach (var (root, rootIsSystem) in _appsExecutablePaths)
        {
            IEnumerable<string> appBundles;
            try
            {
                appBundles = Directory.EnumerateDirectories(root, "*.app", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Cannot enumerate directory: {Root}", root);
                continue;
            }

            foreach (var bundlePath in appBundles)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (rootIsSystem)
                {
                    continue;
                }

                var plist = await GetPlistInfo(bundlePath, cancellationToken);
                if (plist is null)
                {
                    logger.LogDebug("Skipping bundle with no plist: {Bundle}", bundlePath);
                    continue;
                }

                var name = Normalize(plist.DisplayName ?? Path.GetFileNameWithoutExtension(bundlePath));

                if (string.IsNullOrWhiteSpace(name))
                {
                    logger.LogDebug("Skipping bundle with no name: {Bundle}", bundlePath);
                    continue;
                }

                var version = Normalize(plist.ShortVersion ?? plist.BundleVersion)!;
                var buildVersion = Normalize(plist.BundleVersion)!;
                var bundleId = Normalize(plist.BundleIdentifier)!;

                var subApps = new List<DiscoveredApp>();
                var pluginsDir = Path.Combine(bundlePath, "Contents", "PlugIns");
                if (Directory.Exists(pluginsDir))
                {
                    string[] appexBundles = [];
                    try
                    {
                        appexBundles = Directory.EnumerateDirectories(pluginsDir, "*.appex", SearchOption.TopDirectoryOnly).ToArray();
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(ex, "Cannot enumerate PlugIns directory: {Dir}", pluginsDir);
                    }

                    if (appexBundles.Length > 0)
                    {
                        foreach (var appexPath in appexBundles)
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            var appexPlist = await GetPlistInfo(appexPath, cancellationToken);
                            if (appexPlist is not null)
                            {
                                if (appexPlist.Attribute.HasFlag(AppAttribute.SafariExtension))
                                {
                                    plist = plist with
                                    {
                                        Attribute = plist.Attribute | AppAttribute.SafariExtension
                                    }; // propagate to parent app for easier detection
                                    break;
                                }
                            }
                        }
                    }
                }

                if (plist.Attribute.HasFlag(AppAttribute.ElectronApp) && !plist.Attribute.HasFlag(AppAttribute.AppStoreApp))
                {
                    var electronApp = await GetElectronApp(bundlePath, name, version, bundleId, subApps, plist, cancellationToken);
                    yield return electronApp with
                    {
                        SubApps = subApps,
                        Attribute = plist.Attribute
                    };
                    continue;
                }

                logger.LogDebug(
                    "Discovered {Kind} {Name} v{Version} [{BundleId}] at {Path}",
                    AppKind.App, name, version, bundleId ?? "—", bundlePath);

                string? updateInfo = null;
                AppIdentifier appIdentifier;
                if (plist.Attribute.HasFlag(AppAttribute.PwaApp))
                {
                    appIdentifier = new AppIdentifier(Name, DisplayName, "PWA");
                }
                else if (plist.Attribute.HasFlag(AppAttribute.AppStoreApp))
                {
                    appIdentifier = new AppIdentifier(Name, DisplayName, "App Store");
                }
                else if (plist.Attribute.HasFlag(AppAttribute.SafariExtension))
                {
                    appIdentifier = new AppIdentifier("SafariExt", "Safari", "Extension");
                }
                else if (plist.Attribute.HasFlag(AppAttribute.SparkleFeed))
                {
                    appIdentifier = new AppIdentifier(Name, DisplayName, "Sparkle");
                    updateInfo = plist.SparkleUrl;
                }
                else
                {
                    appIdentifier = new AppIdentifier(Name, DisplayName);
                }

                yield return new DiscoveredApp(this, name, appIdentifier, plist.Attribute.HasFlag(AppAttribute.SafariExtension) ? AppKind.Extension : AppKind.App)
                {
                    InstalledVersion = version,
                    InstalledBuildNumber = buildVersion,
                    BundleId = bundleId,
                    Path = bundlePath,
                    UpdateInfo = updateInfo,
                    SubApps = subApps,
                    Attribute = plist.Attribute
                };
            }
        }
    }

    /// <summary>
    /// Refreshes the Homebrew API cache when it is stale, then reads every installed formula and cask.
    /// Returns <see langword="null"/> when Homebrew is missing or its output cannot be read.
    /// </summary>
    private async Task<BrewInfoRoot?> ReadBrewInfoAsync(CancellationToken cancellationToken)
    {
        if (_brewExecutablePath is null)
        {
            logger.LogWarning("Homebrew executable not found, skipping Homebrew packages");
            return null;
        }

        await RefreshBrewApiCacheIfStaleAsync(
                _brewExecutablePath,
                ResolveBrewApiCacheDir(),
                DateTimeOffset.UtcNow,
                ResolveBrewCacheMaxAge(),
                cancellationToken)
            .ConfigureAwait(false);

        var infoResult = await runner.RunAsync(_brewExecutablePath, "info --json=v2 --installed", cancellationToken).ConfigureAwait(false);
        var packages = ParseBrewInfo(infoResult);
        if (packages is null)
        {
            logger.LogWarning("Failed to parse Homebrew info output, skipping Homebrew packages");
        }

        return packages;
    }

    /// <summary>
    /// Emits installed formulae and casks from <paramref name="brewInfo"/>. Casks are matched against the
    /// apps already scanned, so this runs after the app scan.
    /// </summary>
    private async IAsyncEnumerable<DiscoveredApp> EnumerateHomebrew(Task<BrewInfoRoot?> brewInfo)
    {
        var packages = await brewInfo.ConfigureAwait(false);
        if (packages is null)
        {
            yield break;
        }

        foreach (var formula in packages.Formulae)
        {
            var discoveredApp = new DiscoveredApp(this, formula.FullName ?? formula.Name, new AppIdentifier(Name, "Library", "Formula"), AppKind.Package)
            {
                BundleId = formula.Name,
                InstalledVersion = formula.InstalledVersion[0].Version,
                LatestVersion = formula.LatestVersion.StableVersion,
                Attribute = AppAttribute.Library | AppAttribute.HomebrewFormula,
                Description = formula.Description,
                OsvEcosystem = OsvEcosystemName.None
            };
            yield return discoveredApp;
        }

        foreach (var cask in packages.Casks)
        {
            if (_scannedApps.TryGetValue(cask.Name[0], out var app))
            {
                ApplyCaskToScannedApp(app, cask);
                continue;
            }

            // The cask's display name didn't match any scanned bundle, but the same app may have
            // been installed manually under a different name. Match on hard evidence (artifact
            // path / bundle id) so the manual bundle and the cask collapse into one entry instead
            // of being reported twice.
            var manual = _scannedApps.Values.FirstOrDefault(scanned =>
                !scanned.Attribute.HasFlag(AppAttribute.AppStoreApp) && CaskArtifactMatchesApp(cask, scanned));
            if (manual is not null)
            {
                ApplyCaskToScannedApp(manual, cask);
                continue;
            }

            // When the pointer reaches this line, means we haven't found this application during our scan
            var discoveredApp = new DiscoveredApp(this, cask.Name[0], new AppIdentifier(Name, DisplayName, "Cask"), AppKind.App)
            {
                BundleId = cask.Token,
                Attribute = AppAttribute.App | AppAttribute.MacApp | AppAttribute.HomebrewCask,
                InstalledVersion = cask.InstalledVersion,
                LatestVersion = cask.LatestVersion,
                Description = cask.Description,
                Path = cask.Artifacts?.FirstOrDefault(c => c.App?.Length > 0)
                    ?.Target,
            };
            yield return discoveredApp;
        }
    }

    /// <summary>
    /// Attaches a Homebrew cask to an app already found during the filesystem scan as a sub-app
    /// (one level deep). The scanned bundle and its cask are two update channels for the same app
    /// — a Sparkle self-updater versus the cask — whose versions can legitimately differ, so both
    /// surface: the scanned app stays the parent and the cask becomes its sub-app. When the cask
    /// installs this very bundle (<see cref="CaskInstallsApp"/>), the on-disk version is
    /// authoritative — Homebrew's receipt lags for casks that auto-update themselves — so the
    /// sub-app reports the parent's installed version instead of the stale receipt, avoiding a
    /// false "outdated". A cask that manages a different bundle keeps its own recorded version.
    /// An app with no update source of its own takes its latest version from the cask that installs it.
    /// </summary>
    internal void ApplyCaskToScannedApp(DiscoveredApp app, BrewCaskRecord cask)
    {
        app.Description ??= cask.Description;
        app.BundleId ??= cask.Token;

        var sameBundle = CaskInstallsApp(cask, app);
        var installedVersion = sameBundle ? app.InstalledVersion : cask.InstalledVersion;

        // An app without its own update source would look up this same cask online, and a cached answer can
        // lag the version Homebrew just reported.
        if (sameBundle && GetCacheKey(new AppRecord(app))?.StartsWith("cask|", StringComparison.Ordinal) == true)
        {
            app.LatestVersion = cask.LatestVersion;
        }

        app.SubApps ??= [];
        app.SubApps.Add(new DiscoveredApp(this, cask.Name[0], new AppIdentifier(Name, DisplayName, "Cask"), AppKind.App)
        {
            BundleId = cask.Token,
            Attribute = AppAttribute.App | AppAttribute.MacApp | AppAttribute.HomebrewCask,
            InstalledVersion = installedVersion,
            InstalledBuildNumber = sameBundle ? app.InstalledBuildNumber : null,
            LatestVersion = cask.LatestVersion,
            Description = cask.Description,
            Path = cask.Artifacts?.FirstOrDefault(c => c.App?.Length > 0)?.Target ?? app.Path,
        });
    }

    /// <summary>
    /// Refreshes Homebrew's local API cache via <c>brew update --quiet</c> when it is older than
    /// <paramref name="maxAge"/>. <c>brew info</c> — the only Homebrew command this scanner runs —
    /// never triggers Homebrew's own auto-update, so without this the cached <c>versions.stable</c>
    /// can lag the real latest and outdated formulae/casks are silently reported as up-to-date.
    /// A failed or slow refresh is non-fatal: a stale cache still yields a best-effort result, and
    /// <see cref="Notice"/> tells the user how old it is.
    /// </summary>
    internal async Task RefreshBrewApiCacheIfStaleAsync(
        string brewExe,
        string apiCacheDir,
        DateTimeOffset nowUtc,
        TimeSpan maxAge,
        CancellationToken cancellationToken)
    {
        var newestWriteUtc = GetNewestApiCacheWriteUtc(apiCacheDir);
        if (!IsCacheStale(newestWriteUtc, nowUtc, maxAge))
        {
            logger.LogDebug("Homebrew API cache is fresh (written {Written}), skipping refresh", newestWriteUtc);
            return;
        }

        logger.LogDebug("Homebrew API cache is stale (written {Written}), running '{Exe} update' to refresh", newestWriteUtc?.ToString("o", CultureInfo.InvariantCulture) ?? "never", brewExe);

        var limitDownload = newestWriteUtc is { } written && nowUtc - written < BrewDownloadLimitMaxAge;
        var environment = limitDownload
            ? await CreateBrewDownloadLimitAsync(cancellationToken).ConfigureAwait(false)
            : ReadOnlyDictionary<string, string>.Empty;
        var result = await runner.RunAsync(brewExe, "update --quiet", environment, cancellationToken).ConfigureAwait(false);
        if (result.Success)
        {
            logger.LogDebug("'{Exe} update' succeeded: {Output}", brewExe, result.StandardError.Trim());
            return;
        }

        logger.LogWarning("'{Exe} update' failed (exit {Code}): {Error}", brewExe, result.ExitCode, result.StandardError.Trim());

        // The update can also fail in another step, after the download succeeded.
        if (GetNewestApiCacheWriteUtc(apiCacheDir) is { } current && IsCacheStale(current, nowUtc, maxAge))
        {
            var date = current.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            Notice = $"Homebrew data is from {date}: the refresh failed or was too slow. Newer releases may be missing.";
        }
    }

    /// <summary>
    /// Returns the environment that makes <c>brew</c> give up a download after <see cref="BrewDownloadLimitSeconds"/>.
    /// Empty when the user has a curl config for Homebrew, or when ours cannot be written.
    /// </summary>
    /// <remarks>
    /// Killing <c>brew update</c> instead could interrupt its git rebase and break the Homebrew repository.
    /// Retries are off because curl applies the limit to each try. The response headers go to stderr, so the log
    /// shows which server answered a slow download.
    /// </remarks>
    private async Task<IReadOnlyDictionary<string, string>> CreateBrewDownloadLimitAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HOMEBREW_CURLRC")))
        {
            return ReadOnlyDictionary<string, string>.Empty;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(BrewCurlConfigPath)!);
            await File.WriteAllTextAsync(BrewCurlConfigPath, $"max-time = {BrewDownloadLimitSeconds}\ndump-header = \"/dev/stderr\"\n", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Cannot write {Path}, running 'brew update' without a download limit", BrewCurlConfigPath);
            return ReadOnlyDictionary<string, string>.Empty;
        }

        return new Dictionary<string, string>
        {
            ["HOMEBREW_CURLRC"] = BrewCurlConfigPath,
            ["HOMEBREW_CURL_RETRIES"] = "0",
        };
    }

    private async Task<DiscoveredApp> GetElectronApp(string bundlePath, string name, string version, string bundleId, List<DiscoveredApp> subApps, PlistInfo plist, CancellationToken cancellationToken)
    {
        string? methodDetail = null;
        var ymlPath = Path.Combine(bundlePath, "Contents", "Resources", "app-update.yml");
        if (File.Exists(ymlPath))
        {
            var yaml = await YamlReader.ReadAsync(ymlPath, cancellationToken).ConfigureAwait(false);
            if (yaml is not null)
            {
                var provider = yaml.GetString("provider");
                switch (provider)
                {
                    case "github":
                    {
                        var owner = yaml.GetString("owner");
                        var repo = yaml.GetString("repo");
                        if (!string.IsNullOrWhiteSpace(repo) && !string.IsNullOrWhiteSpace(owner))
                        {
                            methodDetail = $"github:{owner}/{repo}";
                        }

                        break;
                    }
                    case "generic":
                    {
                        var url = yaml.GetString("url");
                        if (!string.IsNullOrWhiteSpace(url))
                        {
                            methodDetail = $"generic:{url}";
                        }

                        break;
                    }
                    default:
                    {
                        logger.LogWarning("Electron app {App} has unrecognized update provider {Provider} in app-update.yml", name, provider);
                        break;
                    }
                }

                logger.LogDebug(
                    "ElectronScanner: {Name} v{Version} [{Provider}] at {Path}",
                    name, version, provider, bundlePath);
            }
        }

        var appIdentifier = new AppIdentifier(Name, DisplayName, "Electron");
        return new DiscoveredApp(this, name, appIdentifier, AppKind.App)
        {
            InstalledVersion = version,
            InstalledBuildNumber = null,
            BundleId = bundleId,
            Path = bundlePath,
            UpdateInfo = methodDetail,
            SubApps = subApps,
            Attribute = plist.Attribute
        };
    }

    private async Task<bool> GetLatestVersionBySparkleAsync(AppRecord record, CancellationToken cancellationToken)
    {
        try
        {
            using var client = httpClientFactory.CreateClient("sparkle");
            using var response = await client.GetAsync(record.App.UpdateInfo, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var doc = new XmlDocument();
            doc.LoadXml(content);

            var nsMgr = new XmlNamespaceManager(doc.NameTable);
            nsMgr.AddNamespace("sparkle", "http://www.andymatuschak.org/xml-namespaces/sparkle");

            var itemNode = doc.SelectSingleNode("//rss/channel/item");
            var enclosureNode = itemNode?.SelectSingleNode("enclosure");
            if (enclosureNode is null)
            {
                return false;
            }

            var latestVersion = enclosureNode.Attributes?["sparkle:shortVersionString"]?.Value ??
                                itemNode?.SelectSingleNode("sparkle:shortVersionString", nsMgr)?.InnerText;
            var latestBuildNumber = enclosureNode.Attributes?["sparkle:version"]?.Value ??
                                    itemNode?.SelectSingleNode("sparkle:version", nsMgr)?.InnerText;
            if (latestVersion is null)
            {
                logger.LogDebug("Sparkle feed {FeedUrl} for {App} has no version", record.App.UpdateInfo, record.App.Name);
                return false;
            }

            record.App.LatestVersion = latestVersion;
            record.App.LatestBuildNumber = latestBuildNumber;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Failed to fetch Sparkle feed {FeedUrl} for {App}: {Message}", record.App.UpdateInfo, record.App.Name, ex.Message);
            throw;
        }
    }

    private async Task<bool> GetLatestVersionByElectronAsync(AppRecord record, CancellationToken cancellationToken)
    {
        if (record.App.UpdateInfo is null)
        {
            return false;
        }

        string? latestVersion = null;
        if (record.App.UpdateInfo.StartsWith("generic:", StringComparison.OrdinalIgnoreCase))
        {
            var url = record.App.UpdateInfo["generic:".Length..];
            try
            {
                using var client = httpClientFactory.CreateClient("generic");
                client.BaseAddress = new Uri(url.EndsWith('/') ? url : url + "/");
                using var response = await client.GetAsync("latest-mac.yml", cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var yaml = YamlReader.Parse(content);
                latestVersion = yaml?.GetString("version");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Failed to fetch generic update URL {Url} for {App}: {Message}", url, record.App.Name, ex.Message);
                throw;
            }
        }
        else if (record.App.UpdateInfo.StartsWith("github:", StringComparison.OrdinalIgnoreCase))
        {
            var parts = record.App.UpdateInfo.Split(':', 2);
            if (parts.Length != 2)
            {
                return false;
            }

            var repoParts = parts[1].Split('/', 2);
            if (repoParts.Length != 2)
            {
                return false;
            }

            var owner = repoParts[0];
            var repo = repoParts[1];

            try
            {
                using var client = httpClientFactory.CreateClient("github");
                using var response = await client.GetAsync($"/{owner}/{repo}/releases/latest/download/latest-mac.yml", cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var yaml = YamlReader.Parse(content);
                latestVersion = yaml?.GetString("version");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(
                    "Failed to fetch latest GitHub release for {App} from {Repo}: {Message}",
                    record.App.Name, parts[1], ex.Message);
                throw;
            }
        }

        if (latestVersion is null)
        {
            return false;
        }

        record.App.LatestVersion = latestVersion;
        return true;
    }

    /// <summary>
    /// Queries the iTunes Store Lookup API for the current App Store version.
    /// Prefers lookup by Apple ID; falls back to bundle ID.
    /// </summary>
    private async Task<bool> GetLatestVersionByITunesAsync(AppRecord record, CancellationToken cancellationToken)
    {
        string? query = null;

        if (record.App.UpdateInfo is { Length: > 0 } appleId && long.TryParse(appleId, out _))
        {
            query = $"/lookup?id={appleId}";
        }
        else if (record.App.BundleId is { Length: > 0 } bundleId)
        {
            query = $"/lookup?bundleId={bundleId}";
        }

        if (query is null)
        {
            return false;
        }

        try
        {
            using var client = httpClientFactory.CreateClient("itunes");
            using var response = await client.GetAsync(query, cancellationToken).ConfigureAwait(false);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var result = await JsonSerializer.DeserializeAsync(stream, MacOsApplicationsJsonContext.Default.ItunesLookupResponse, cancellationToken).ConfigureAwait(false);
            if (result is null || result.ResultCount == 0 || result.Results is null)
            {
                logger.LogDebug(
                    "iTunes lookup for {App}: no results found (query: {Query})",
                    record.App.Name, query);
                return false;
            }

            var results = result.Results;
            var resp = results.FirstOrDefault(r => "mac-software".Equals(r.Kind, StringComparison.OrdinalIgnoreCase))
                       ?? results.FirstOrDefault(r => "software".Equals(r.Kind, StringComparison.OrdinalIgnoreCase));
            if (resp?.Version is null)
            {
                logger.LogDebug(
                    "iTunes lookup for {App}: no mac-software result found (response may contain iOS-only records)",
                    record.App.Name);
                return false;
            }

            if (record.App.Description is null && resp.Description is not null)
            {
                record.App.Description = resp.Description;
            }

            if ("mac-software".Equals(resp.Kind, StringComparison.OrdinalIgnoreCase))
            {
                record.App.LatestVersion = resp.Version;
                return true;
            }

            // Only an iOS / iPad App Store record came back: the app is an iOS app made available on
            // Apple Silicon Macs. The iTunes Search API reports just the iOS version, which Apple may
            // gate from Mac (the Mac App Store can install an older build), so resolve the real
            // Mac-installable version from the App Store product page rendered in Mac context.
            var macVersion = resp.TrackId > 0
                ? await GetMacInstallableVersionAsync(record, resp.TrackId, cancellationToken).ConfigureAwait(false)
                : null;

            if (macVersion is not null)
            {
                record.App.LatestVersion = macVersion;
                return true;
            }

            // Mac version could not be resolved — flag for manual review rather than misreporting
            // the app as outdated against an iOS version that cannot be installed on a Mac.
            logger.LogDebug(
                "iTunes lookup for {App}: only an iOS record (v{Version}) was returned and the Mac App Store version could not be resolved, flagging for manual review",
                record.App.Name,
                resp.Version);

            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                "iTunes lookup failed for {App}: {Message}",
                record.App.Name,
                ex.Message);
            record.SkipCache = true;
            return true; // fail as "up-to-date" to avoid false positives on lookup failure, which is often transient and non-critical
        }
    }

    /// <summary>
    /// Resolves the Mac-installable version of an iOS / iPad App Store app from its App Store
    /// product page rendered in Mac context (<c>?platform=mac</c>). The iTunes Search API only
    /// exposes the iOS version, which Apple may gate from Mac; the product page's most-recent
    /// version reflects what the Mac App Store will actually install. Returns <c>null</c> on any failure,
    /// and marks a failed request on <paramref name="record"/> so the result is not cached.
    /// </summary>
    private async Task<string?> GetMacInstallableVersionAsync(
        AppRecord record,
        long trackId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = httpClientFactory.CreateClient("appstore-web");
            using var response = await client.GetAsync($"/us/app/id{trackId}?platform=mac", cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                record.SkipCache = true;
                return null;
            }

            var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ExtractMostRecentVersion(html);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed to fetch Mac App Store page for track {TrackId}", trackId);
            record.SkipCache = true;
            return null;
        }
    }

    /// <summary>
    /// Extracts the most-recent version from the <c>serialized-server-data</c> JSON embedded in an
    /// App Store product page. Scans for the first <c>primarySubtitle</c> carrying a version number
    /// (the "What's New" entry). Returns <c>null</c> when the blob or a version cannot be found.
    /// </summary>
    internal static string? ExtractMostRecentVersion(string html)
    {
        const string marker = "id=\"serialized-server-data\">";
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        start += marker.Length;
        var end = html.IndexOf("</script>", start, StringComparison.Ordinal);
        if (end < 0)
        {
            return null;
        }

        var json = Encoding.UTF8.GetBytes(html.Substring(start, end - start));
        var reader = new Utf8JsonReader(json);
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("primarySubtitle"u8))
            {
                continue;
            }

            if (!reader.Read() || reader.TokenType != JsonTokenType.String)
            {
                continue;
            }

            var match = VersionNumberRegex().Match(reader.GetString() ?? string.Empty);
            if (match.Success)
            {
                return match.Value;
            }
        }

        return null;
    }

    [GeneratedRegex(@"\d+(?:\.\d+)+", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex VersionNumberRegex();

    /// <summary>
    /// Resolves the latest version from <c>https://formulae.brew.sh/api/cask/{token}.json</c> by
    /// trying each candidate token (see <see cref="CaskTokenCandidates"/>) and returning the first
    /// cask whose artifacts resolve to this app. Returns <c>null</c> when no candidate matches.
    /// </summary>
    private async Task<(string LatestVersion, string? Description)?> GetLatestVersionByCaskAsync(AppRecord record, CancellationToken cancellationToken)
    {
        using var client = httpClientFactory.CreateClient("homebrew-api");

        var direct = CaskTokenCandidates(record.App.Name, record.App.Path).ToArray();
        foreach (var token in direct)
        {
            var match = await TryResolveCaskAsync(client, token, record, cancellationToken).ConfigureAwait(false);
            if (match is not null)
            {
                return match;
            }
        }

        // A derived token may not equal the real cask token (vendor prefix like "google-gemini", or a
        // "-app" suffix like "github-copilot-app"). Fuzzy-match the derived tokens against the local
        // cask-name list and verify each candidate by artifact, so an unrelated cask is still rejected.
        foreach (var token in FuzzyCaskCandidates(direct, CaskTokenNames.Value, MaxFuzzyCaskCandidates))
        {
            var match = await TryResolveCaskAsync(client, token, record, cancellationToken).ConfigureAwait(false);
            if (match is not null)
            {
                return match;
            }
        }

        // A renamed app (Superhuman Go, installed by grammarly-desktop) gives no usable token, but its cask lists
        // the bundle id. The index already checked that the cask owns the id, so the cask is not verified again.
        if (record.App.BundleId is not { Length: > 0 } bundleId || record.App.Path is not { Length: > 0 } appPath)
        {
            return null;
        }

        var indexed = await CaskIndex.FindCaskAsync(bundleId, Path.GetFileName(appPath.TrimEnd('/')), cancellationToken).ConfigureAwait(false);
        return indexed is null ? null : await TryGetCaskVersionAsync(client, indexed, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches the version and description of the cask <paramref name="token"/>. Returns <c>null</c> on a 404 or
    /// a parse error, and throws on any other failed request.
    /// </summary>
    private async Task<(string LatestVersion, string? Description)?> TryGetCaskVersionAsync(HttpClient client, string token, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync($"/api/cask/{token}.json", cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var cask = await JsonSerializer.DeserializeAsync(stream, MacOsApplicationsJsonContext.Default.BrewCaskApiResponse, cancellationToken).ConfigureAwait(false);
            return cask?.Version is { Length: > 0 } version ? (version, cask.Description) : null;
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "Failed to parse cask '{Token}' from Homebrew API", token);
            return null;
        }
    }

    /// <summary>
    /// Fetches a single cask by <paramref name="token"/> and returns its version only when the
    /// cask's artifacts resolve to <paramref name="record"/> (path / bundle id). Returns <c>null</c>
    /// on a 404, a parse error, or when the cask installs a different bundle, so a wrong-token
    /// collision is never misreported as this app's update. Throws on any other failed request.
    /// </summary>
    private async Task<(string LatestVersion, string? Description)?> TryResolveCaskAsync(
        HttpClient client,
        string token,
        AppRecord record,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync($"/api/cask/{token}.json", cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var result = await JsonSerializer.DeserializeAsync(stream, MacOsApplicationsJsonContext.Default.BrewCaskRecord, cancellationToken).ConfigureAwait(false);
            if (result is null)
            {
                logger.LogDebug("Failed to parse Homebrew API response for '{Token}'", token);
                return null;
            }

            if (result.Artifacts is not { Length: > 0 })
            {
                return null;
            }

            foreach (var artifact in result.Artifacts)
            {
                if (artifact.App?.Any(a => a.Equals(record.App.Path, StringComparison.OrdinalIgnoreCase)) == true ||
                    artifact.App?.Any(a => record.App.BundleId?.Equals(a, StringComparison.OrdinalIgnoreCase) == true) == true)
                {
                    return (result.LatestVersion, result.Description);
                }

                if (artifact.Target is { Length: > 0 } &&
                    artifact.Target.Equals(record.App.Path, StringComparison.OrdinalIgnoreCase) ||
                    record.App.BundleId?.Equals(artifact.Target, StringComparison.OrdinalIgnoreCase) == true)
                {
                    return (result.LatestVersion, result.Description);
                }

                if (artifact.Uninstall is { Length: > 0 })
                {
                    foreach (var uninstall in artifact.Uninstall)
                    {
                        foreach (var (key, value) in uninstall)
                        {
                            if (value.ValueKind == JsonValueKind.Array)
                            {
                                if (value.EnumerateArray().Any(p =>
                                    {
                                        var str = p.GetString();
                                        if (str is null)
                                        {
                                            return false;
                                        }

                                        return str.Equals(record.App.Path, StringComparison.OrdinalIgnoreCase) ||
                                               record.App.BundleId?.Equals(str, StringComparison.OrdinalIgnoreCase) == true;
                                    }))
                                {
                                    return (result.LatestVersion, result.Description);
                                }
                            }
                            else if (value.ValueKind == JsonValueKind.String)
                            {
                                var str = value.GetString();
                                if (str?.Equals(record.App.Path, StringComparison.OrdinalIgnoreCase) == true ||
                                    record.App.BundleId?.Equals(str, StringComparison.OrdinalIgnoreCase) == true)
                                {
                                    return (result.LatestVersion, result.Description);
                                }
                            }
                        }
                    }
                }
            }

            return null;
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "Failed to parse cask '{Token}' from Homebrew API", token);
            return null;
        }
    }

    /// <summary>
    /// Parses the <c>brew info --json=v2 --installed</c> output into description and display-name maps.
    /// Failures are silently ignored — descriptions are non-critical.
    /// </summary>
    private BrewInfoRoot? ParseBrewInfo(ProcessResult result)
    {
        try
        {
            return ParseBrewInfo(result.StandardOutput, result.Success);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed to parse 'brew info --json=v2 --installed' output");
            return null;
        }
    }

    /// <summary>
    /// Returns what updates an app that has no update source: <c>macOS</c> for Apple apps, or the
    /// program the app runs when its only executable is a link to a file outside the bundle.
    /// Returns <see langword="null"/> when neither applies.
    /// </summary>
    internal static string? ResolveManagedBy(string? bundleId, string? bundlePath)
    {
        if (bundleId?.StartsWith("com.apple.", StringComparison.Ordinal) == true)
        {
            return "macOS";
        }

        if (bundlePath is null)
        {
            return null;
        }

        var executables = Path.Join(bundlePath, "Contents", "MacOS");
        if (!Directory.Exists(executables))
        {
            return null;
        }

        try
        {
            // A bundle with more than one executable is not a plain wrapper, so it makes no claim.
            var entries = Directory.GetFileSystemEntries(executables);
            if (entries.Length != 1 || new FileInfo(entries[0]).LinkTarget is not { } link)
            {
                return null;
            }

            var target = Path.GetFullPath(link, executables);
            var bundleRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(bundlePath)) + Path.DirectorySeparatorChar;
            return target.StartsWith(bundleRoot, StringComparison.Ordinal) ? null : target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Deserializes <c>brew info --json=v2 --installed</c> stdout into a <see cref="BrewInfoRoot"/>.
    /// Returns <see langword="null"/> when the command failed or produced no output. Throws
    /// <see cref="JsonException"/> on malformed JSON so callers can decide how to report it.
    /// </summary>
    internal static BrewInfoRoot? ParseBrewInfo(string? standardOutput, bool success)
    {
        if (!success || string.IsNullOrWhiteSpace(standardOutput))
        {
            return null;
        }

        return JsonSerializer.Deserialize(standardOutput, MacOsApplicationsJsonContext.Default.BrewInfoRoot);
    }

    private async Task<PlistInfo?> GetPlistInfo(string bundlePath, CancellationToken cancellationToken)
    {
        PlistInfo? plist = null;
        try
        {
            plist = await plistReader.ReadAsync(bundlePath, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed to read plist for {Bundle}", bundlePath);
        }

        return plist;
    }

    /// <summary>
    /// Trims, NFC-normalizes, and strips left-to-right marks from a plist-derived string so names
    /// and versions compare and render consistently. Returns <see langword="null"/> for null input.
    /// </summary>
    internal static string? Normalize(string? value)
    {
        return value?.Trim().Normalize(NormalizationForm.FormC).Replace("\u200E", string.Empty);
    }

    /// <summary>
    /// Returns the most recent write time among <c>*.jws.json</c> files under
    /// <paramref name="apiCacheDir"/> (Homebrew's downloaded API payloads), or <see langword="null"/>
    /// when the directory is absent or holds none. Globs recursively so it tracks the payload
    /// regardless of Homebrew's layout (<c>formula.jws.json</c> vs <c>internal/packages.*.jws.json</c>).
    /// </summary>
    internal static DateTimeOffset? GetNewestApiCacheWriteUtc(string apiCacheDir)
    {
        if (!Directory.Exists(apiCacheDir))
        {
            return null;
        }

        var newest = Directory.EnumerateFiles(apiCacheDir, "*.jws.json", SearchOption.AllDirectories)
            .Select(File.GetLastWriteTimeUtc)
            .Cast<DateTime?>()
            .Max();

        return newest is { } write ? new DateTimeOffset(write, TimeSpan.Zero) : null;
    }

    /// <summary>
    /// Decides whether a cask should merge into <paramref name="app"/> when the two were already
    /// paired by display name. Merges when the cask's artifacts give positive evidence of this
    /// bundle (see <see cref="CaskArtifactMatchesApp"/>), or when the cask carries no path evidence
    /// at all — in which case the display-name match stands. Reusable for any auto-updating cask:
    /// it never assumes an explicit <c>target</c> is present.
    /// </summary>
    internal static bool CaskInstallsApp(BrewCaskRecord cask, DiscoveredApp app)
    {
        return CaskArtifactMatchesApp(cask, app) || !CaskHasAppPathEvidence(cask);
    }

    /// <summary>
    /// Positive, name-independent evidence that <paramref name="cask"/> installs the same bundle as
    /// <paramref name="app"/>: an artifact <c>target</c> or <c>app</c> entry that equals the app's
    /// path, its bundle id, or its <c>*.app</c> file name (case-insensitive, trailing slash ignored).
    /// Use this for cross-source de-duplication where the display names differ and only hard
    /// evidence may collapse the two records.
    /// </summary>
    internal static bool CaskArtifactMatchesApp(BrewCaskRecord cask, DiscoveredApp app)
    {
        if (cask.Artifacts is not { Length: > 0 })
        {
            return false;
        }

        foreach (var artifact in cask.Artifacts)
        {
            if (artifact.Target is { Length: > 0 } target &&
                (PathEquals(target, app.Path) || string.Equals(target, app.BundleId, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (artifact.App is { Length: > 0 } appEntries &&
                appEntries.Any(appEntry =>
                    PathEquals(appEntry, app.Path) ||
                    string.Equals(appEntry, app.BundleId, StringComparison.OrdinalIgnoreCase) ||
                    (app.Path is { Length: > 0 } path && PathEquals(appEntry, Path.GetFileName(path.TrimEnd('/'))))))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when any of the cask's artifacts names an install <c>target</c> or <c>app</c> bundle.</summary>
    private static bool CaskHasAppPathEvidence(BrewCaskRecord cask)
    {
        return cask.Artifacts is { Length: > 0 }
            && cask.Artifacts.Any(a => a.Target is { Length: > 0 } || a.App is { Length: > 0 });
    }

    /// <summary>Case-insensitive path comparison that ignores a single trailing slash on either side.</summary>
    private static bool PathEquals(string? a, string? b)
    {
        return a is not null && b is not null && string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A cache is stale when it has never been written or is older than <paramref name="maxAge"/>.</summary>
    internal static bool IsCacheStale(DateTimeOffset? newestWriteUtc, DateTimeOffset nowUtc, TimeSpan maxAge)
    {
        return newestWriteUtc is not { } written || nowUtc - written > maxAge;
    }

    /// <summary>
    /// Resolves Homebrew's API cache directory, honouring the <c>HOMEBREW_CACHE</c> override and
    /// falling back to the default <c>~/Library/Caches/Homebrew</c>.
    /// </summary>
    internal static string ResolveBrewApiCacheDir()
    {
        var cache = Environment.GetEnvironmentVariable("HOMEBREW_CACHE");
        if (string.IsNullOrWhiteSpace(cache))
        {
            cache = Path.Join(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Caches", "Homebrew");
        }

        return Path.Join(cache, "api");
    }

    /// <summary>
    /// Reads the cache freshness window from <c>APPS_BREW_CACHE_MAX_AGE_HOURS</c> (a non-negative
    /// number of hours), defaulting to <see cref="DefaultBrewCacheMaxAge"/> when unset or invalid.
    /// </summary>
    private static TimeSpan ResolveBrewCacheMaxAge()
    {
        var raw = Environment.GetEnvironmentVariable("APPS_BREW_CACHE_MAX_AGE_HOURS");
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var hours) && hours >= 0
            ? TimeSpan.FromHours(hours)
            : DefaultBrewCacheMaxAge;
    }

    /// <summary>
    /// Yields Homebrew cask token candidates for an app, most reliable first. The bundle folder
    /// name (e.g. <c>"Visual Studio Code.app"</c>) tracks the cask's own <c>app</c> artifact far more
    /// reliably than the display name, which is often a short marketing name (<c>"Code"</c>) or a
    /// vendor-prefixed one (<c>"JetBrains Rider"</c>); it is tried first, then the display name as a
    /// fallback. Only distinct, non-empty tokens are returned. Every candidate is still verified
    /// against the app's path / bundle id by the caller, so an unrelated cask under the same token is
    /// rejected rather than trusted.
    /// </summary>
    internal static IEnumerable<string> CaskTokenCandidates(string? displayName, string? bundlePath)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (bundlePath is { Length: > 0 })
        {
            var folder = Path.GetFileNameWithoutExtension(bundlePath.TrimEnd('/'));
            var token = CreateToken(folder);
            if (token.Length > 0 && seen.Add(token))
            {
                yield return token;
            }
        }

        if (displayName is { Length: > 0 })
        {
            var token = CreateToken(displayName);
            if (token.Length > 0 && seen.Add(token))
            {
                yield return token;
            }
        }
    }

    /// <summary>
    /// Derives a Homebrew cask token from an app's display name by lowercasing and replacing
    /// spaces/underscores with hyphens (e.g. <c>"Visual Studio Code"</c> \u2192 <c>"visual-studio-code"</c>).
    /// </summary>
    internal static string CreateToken(string appName)
    {
        // "Visual Studio Code" → "visual-studio-code", "1Password" → "1password"
        return string.Create(appName.Length, appName, static (span, src) =>
        {
            for (var i = 0; i < src.Length; i++)
            {
                var c = src[i];
                span[i] = c switch
                {
                    ' ' or '_' => '-',
                    _ => char.ToLowerInvariant(c)
                };
            }
        }).TrimEnd('-');
    }

    /// <summary>
    /// Ranks Homebrew cask tokens from <paramref name="allTokens"/> that contain one of
    /// <paramref name="baseTokens"/> as a whole hyphen-segment run, closest first (fewest extra
    /// segments, then suffix before prefix before middle, then shorter). Tokens equal to a base are
    /// excluded (already tried directly). Returns at most <paramref name="max"/> candidates; every
    /// one is still verified against the app by the caller, so the fuzziness never resolves an
    /// unrelated cask on its own.
    /// </summary>
    internal static string[] FuzzyCaskCandidates(
        IReadOnlyList<string> baseTokens,
        IReadOnlyList<string> allTokens,
        int max)
    {
        if (allTokens.Count == 0 || max <= 0)
        {
            return [];
        }

        var bases = baseTokens
            .Where(b => b.Length > 0)
            .Select(b => b.Split('-'))
            .ToArray();

        if (bases.Length == 0)
        {
            return [];
        }

        var ranked = new List<(int Extra, int Pos, int Len, string Token)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in allTokens)
        {
            var segments = token.Split('-');
            foreach (var b in bases)
            {
                var index = ContiguousSegmentIndex(segments, b);
                if (index < 0)
                {
                    continue;
                }

                if (segments.Length == b.Length)
                {
                    break; // exact token — already tried directly
                }

                if (ExtraSegmentsAreAllChannelMarkers(segments, index, b.Length))
                {
                    continue; // e.g. "foo-beta" / "-insiders": a pre-release channel that may share the
                              // stable app's bundle id and would be misreported as its update
                }

                if (!seen.Add(token))
                {
                    break; // already matched via an earlier base
                }

                var position = index + b.Length == segments.Length ? 0 : index == 0 ? 1 : 2; // suffix, prefix, middle
                ranked.Add((segments.Length - b.Length, position, token.Length, token));
                break;
            }
        }

        ranked.Sort(static (x, y) =>
        {
            var c = x.Extra.CompareTo(y.Extra);
            if (c != 0)
            {
                return c;
            }

            c = x.Pos.CompareTo(y.Pos);
            if (c != 0)
            {
                return c;
            }

            c = x.Len.CompareTo(y.Len);
            return c != 0 ? c : string.CompareOrdinal(x.Token, y.Token);
        });

        var count = Math.Min(max, ranked.Count);
        var result = new string[count];
        for (var i = 0; i < count; i++)
        {
            result[i] = ranked[i].Token;
        }

        return result;
    }

    /// <summary>
    /// Returns the first index at which <paramref name="needle"/> appears as a contiguous run of
    /// segments in <paramref name="haystack"/>, or <c>-1</c> when it does not.
    /// </summary>
    private static int ContiguousSegmentIndex(string[] haystack, string[] needle)
    {
        if (needle.Length == 0 || needle.Length > haystack.Length)
        {
            return -1;
        }

        for (var i = 0; i + needle.Length <= haystack.Length; i++)
        {
            var matched = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (!string.Equals(haystack[i + j], needle[j], StringComparison.Ordinal))
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// True when every segment of <paramref name="segments"/> outside the matched base run
    /// (<paramref name="matchIndex"/> for <paramref name="matchLength"/> segments) is a pre-release
    /// channel marker (beta, nightly, …). Such tokens are a separate channel of the same app and
    /// often share its bundle id, so they must not be reported as a stable install's update.
    /// </summary>
    private static bool ExtraSegmentsAreAllChannelMarkers(string[] segments, int matchIndex, int matchLength)
    {
        var extra = 0;
        for (var i = 0; i < segments.Length; i++)
        {
            if (i >= matchIndex && i < matchIndex + matchLength)
            {
                continue;
            }

            if (!ChannelMarkers.Contains(segments[i]))
            {
                return false;
            }

            extra++;
        }

        return extra > 0;
    }

    /// <summary>
    /// Loads the Homebrew cask token list from the local API cache (<c>cask_names.txt</c>). Returns
    /// an empty array when Homebrew is not installed or the file cannot be read, disabling the fuzzy
    /// fallback rather than failing.
    /// </summary>
    private static string[] LoadCaskTokenNames()
    {
        var path = Path.Join(ResolveBrewApiCacheDir(), "cask_names.txt");
        try
        {
            return File.Exists(path) ? File.ReadAllLines(path) : [];
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }
}