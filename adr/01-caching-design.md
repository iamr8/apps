# Caching Layer - Design Discussion

> Status: steps 1 and 2 implemented (cache file, gate in `CheckOrchestrator`, `--refresh`, keys for
> macOS apps, .NET, NuGet, npm, VS Code, Chrome, Go, JetBrains and Python). The self-update cache is open. This revision adds run measurements, a
> survey of the current checkers, and a survey of how similar tools cache update checks.
> Revised on 2026-12-25: three age limits instead of a 12 h soft TTL, and ETag requests.

## Goal

Make a warm run fast and steady by skipping update-check HTTP calls that were made recently,
without making the "is my app outdated" verdict less trustworthy.

## Evidence (December 2026 logs, about 260 apps)

The logs live in `~/.local/share/apps/log/`.

- One slow request sets the run time. Most requests finish in under 1 s. In every slow run,
  a single request took 4-10 s, and the check stage waited for it:
  - `github.com/<owner>/<repo>/releases/latest/download/latest-mac.yml` (Electron feeds): 5.7-7.8 s.
    A test with `curl` showed the cause is on GitHub's side: the first call to a repo took
    2.8-5.8 s, and the same call right after took 0.15-0.38 s.
  - A NuGet request took 4.4 s, and in one network stall all iTunes and Chrome requests took 7-10 s.
- A retry or a second parallel request does not help with a cold GitHub redirect, because both
  hit the same slow path. Only our own cache removes it.
- The scan has network work too. `brew update` runs inside the scan when Homebrew's API cache is older
  than 6 h (2-4.5 s, about twice a day). `softwareupdate --list --no-scan` takes about 0.9 s,
  and up to 31 s in rare runs.
- A run makes about 90 HTTP requests. 31 are Homebrew cask lookups for apps with no other update
  source, and 11 of those return 404 on every run.

So the cache's main value is to remove the slow tail on warm runs. Saving many small requests and
working offline are secondary gains.

## Scope

- In scope: the update-check stage (Stage 2) and the self-update check that runs after every
  pipeline (`SelfUpdateChecker`, one GitHub API call per run).
- Out of scope: the security audit stage (Stage 3). It is not wired into the pipeline. When it
  comes back, it is a strong cache candidate: key `(package, version)` → CVE list.
- Discovery (Stage 1) is not cached (Reframe 1).
- Not cached because they are already free: Homebrew formulae and casks, and `softwareupdate` items. Their
  latest version comes from local data during the scan, with no HTTP at check time.
- `brew update` refreshes that local data when it is older than 450 s. Its 4 MB download stops after 3 s
  while the data is less than 24 h old. The run then uses the old data and says so. The limit is a curl
  config (`HOMEBREW_CURLRC`), because killing `brew update` could interrupt its git rebase. The same config
  sends the response headers to the log, to show which server was slow.

## Reframe 1 - Discovery and check are different problems

| Concern | Can we cache it? | Decision |
|---|---|---|
| Existence ("what apps are installed") | No. An install or uninstall is invisible without a scan. | Always scan. |
| Update verdict ("is app X outdated") | Partly | Cache the remote fact with a TTL (Reframe 3). |

After a fresh scan, the cache skips network checks that were made recently.

## Reframe 2 - Uninstall detection is a non-problem

The cache is read only for apps that the current scan found. An entry for a deleted app is never
read. It is removed later by the hard TTL, so correctness never depends on knowing about uninstalls.
An app installed after the last run is a cache miss, so it is checked over HTTP.

## Reframe 3 - Cache the remote fact, never the verdict

| Value | Source on each run | Cached? |
|---|---|---|
| Installed version | the fresh scan | No |
| Latest available version | the cache when the entry is fresh, else HTTP | Yes, with a TTL |
| Verdict (outdated?) | `compare(installed, latest)` | No, computed live |

If the verdict were cached, an app that the user upgrades between runs would still show as
outdated. With only `latest` cached, `compare(1.1, 1.1)` says "current" with no HTTP.

This matches the tools we surveyed. pip stores only the remote version string and compares it with
the installed pip on every run ([self_outdated_check.py](https://github.com/pypa/pip/blob/4a58567566995695d5b3ca5c7699316cc92a30c0/src/pip/_internal/self_outdated_check.py#L249-L264)).
update-notifier overwrites the stored `current` with the installed version and compares again
([update-notifier.js](https://github.com/sindresorhus/update-notifier/blob/012a61df21bed8b13043da732d4ed15404b78b03/update-notifier.js#L116-L126)).
gh and Homebrew do the same.

## Freshness: three age limits

Each entry stores `checked_at`. Its age decides what a run does:

| Entry age | Behavior |
|---|---|
| under 10 min | Fresh. Use the cached `latest`. No HTTP. |
| 10 min to 6 h | Aging. Check over HTTP, but the check stage waits at most 2 s for all aging entries. A late answer is dropped, and the row shows the cached `latest` with its age. |
| 6 h to 7 days | Stale. Check over HTTP and wait. If the check fails, use the cached `latest` and mark the row as stale. |
| 7 days or more | Expired. Drop the entry and treat it as a miss. |

- The first version used a soft TTL of 12 h (6 h for "not found") and made no request before it. On
  2026-12-25 that hid a release: Wappalyzer 6.12.15 was cached at 23:56, 6.12.16 came out at 00:51,
  and the runs at 09:28 and 09:47 did not list it. A shorter TTL only makes this window smaller.
- The cache exists to remove the slow tail, not to remove requests. In the 77 December runs with 60 or
  more requests, 98.3% of 8,775 requests finished in 1 s and 99.8% in 2 s. Only 12 runs had a request
  over 2 s. So a run asks again, and the 2 s limit cuts the tail.
- 10 min covers repeated runs. It also keeps the 3-4 GitHub API requests per run below the limit of
  60 per hour.
- An entry that was late keeps its old `checked_at`. A source that is always slow is therefore
  waited for once its entry is 6 h old.
- A new release can still stay hidden for up to 10 min, or up to 6 h when its source is late on every run.
- This is the soft/hard pattern of Renovate's
  [`withCache`](https://github.com/renovatebot/renovate/blob/6f40b393556806142a9338bc6706344582f8aa6b/lib/util/cache/package/with-cache.ts#L118-L173)
  and Homebrew's ["falling back to cached version"](https://github.com/Homebrew/brew/blob/58900d567224df37668523db54af9ba703e98c0d/Library/Homebrew/api.rb#L146-L164).
  It follows the meaning of `stale-if-error` in RFC 5861 [§4](https://www.rfc-editor.org/rfc/rfc5861.html#section-4).
  RFC 9111 [§4.2.4](https://www.rfc-editor.org/rfc/rfc9111.html#section-4.2.4) allows a stale response
  only when such an extension permits it, which the hard TTL limits here.
- `checked_at` is written only after a successful check. A failed check leaves the old entry and
  its time, so the next run tries again. update-notifier, pip, gh and Homebrew work this way.
  oh-my-zsh stamps the time even on a network error and then waits a full period
  ([check_for_upgrade.sh](https://github.com/ohmyzsh/ohmyzsh/blob/4f609c7c463d944971b384cae7d4d3d199bbf907/tools/check_for_upgrade.sh#L213-L239)),
  so the next try comes a full period late.
- "Not found" results use the same limits. These are a cask 404, an iTunes lookup with no result, or a
  Chrome extension with no update data. The result is still a remote fact, so caching it is safe.
- Errors are never cached. A timeout, a 5xx or a 429 never writes an entry.
- The self-update check caches the latest `apps` release for 24 h, as gh
  ([update.go](https://github.com/cli/cli/blob/46f1565c7f32772bc99abba1602d2919135b154e/internal/update/update.go#L92-L97)),
  update-notifier and Deno do.

### `--refresh`

- One flag, `--refresh` (short form `-r`), treats every entry as stale for this run.
- A refreshed run writes fresh entries and resets every timer. It is the most up-to-date data we
  can have, so it refreshes the cache instead of only skipping it.
- It works with the default view, `--all` and `--kind`.

### Transparency

Rows from the cache show their age, for example `checked 3h ago`.
Rows that fell back to stale data on an error are marked as stale.

## Cache key and entry

### Key

The key names where the latest version comes from. The installed version is never part of the key,
or every upgrade would orphan the entry.

`key = scanner + "|" + name + "|" + source + "|" + extra inputs`

| Scanner | Source | Extra inputs that change the answer |
|---|---|---|
| Application (macOS), Sparkle | feed URL (`UpdateInfo`) | - |
| Application (macOS), Electron | feed URL or `owner/repo` | - |
| Application (macOS), App Store | bundle id | storefront (hard-coded `us` today) |
| Application (macOS), cask fallback | app path and bundle id (the token is derived from them) | - |
| Chrome extensions | extension id | - |
| Docker | `repo:tag` | CPU architecture |
| .NET SDKs and runtimes | `Runtime` or `Sdk` | major.minor channel of the installed version |
| .NET global tools | NuGet package id | - |
| Go | module path | - |
| JetBrains plugins | plugin xml id | IDE build (`product-buildNumber`) |
| GitHub CLI extensions | `owner/repo` | - |
| Claude Code, Codex and Copilot CLI plugins | marketplace `owner/repo` and plugin id | - |
| Node | npm package name | - |
| Python interpreters | `python.org` or `uv` | minor version |
| Python packages | PyPI package name | Python minor version |
| VS Code extensions | extension id | - |
| Zed extensions | extension id | - |

### Entry

```json
{
  "latest": "1.5.0",
  "latest_build": "510",
  "description": "OpenAI app",
  "found": true,
  "checked_at": "2026-12-15T17:02:43Z"
}
```

- `latest_build` is used only by Sparkle today. The build number is stored, but the verdict does not
  compare it (`InstalledBuildNumber` is never read). Caching does not change that.
- `description` is cached because iTunes and the cask lookup fill a missing description.
- Docker must store the remote digest itself. Today the checker writes `LatestVersion` only
  when the remote digest differs from the local one, so the value depends on local state.
  The cache stores the remote digest, and the comparison stays live.

## Where the cache sits: a gate in `CheckOrchestrator` (option A)

Almost every check writes
the same small set of fields: `LatestVersion`, plus `LatestBuildNumber` (Sparkle) and `Description`
(iTunes, cask). So one gate in `CheckOrchestrator` can work for all components:

1. For each scanner group, look up every app in the cache.
2. On a fresh hit, fill the fields from the cache and report the app as checked. No call to the scanner.
   Aging entries go to the scanner in their own `CheckAsync` call, which the 2 s limit can cancel.
3. On a miss or a stale entry, pass only these apps to the scanner's `CheckAsync`. Batched checkers
   (JetBrains per IDE build, VS Code in chunks of 20, the .NET releases index) still batch the misses.
4. Write successful results back to the in-memory cache. Fall back to stale values for errors.

Each component supplies only its key (a small method on the scanner, or a default from
`Source.Name` + `Name` + `UpdateInfo`). The TTL logic is written once. Components keep their
vertical slices.

## Storage: one JSON file

- The file is `~/.local/share/apps/cache.json`, next to `pinned.json` and `log/`.
- It uses a source-generated `JsonSerializerContext` (AOT-safe) and stores a schema version and the
  `apps` version that wrote it.
- Read the file into a dictionary at start. Write it once at the end of
  the run. Nothing touches the disk during the concurrent pipeline.
- Each entry has its own timestamp. npm-check-updates keeps one timestamp for the whole
  file, so every entry expires at the same time
  ([cache.ts](https://github.com/raineorshine/npm-check-updates/blob/a6038ed5d031db1f9020b82967d8332955b9ffae/src/lib/cache.ts#L19-L31)).
- Write to a temp file in the same folder, then rename it over the old file, as
  pip, Homebrew and the .NET SDK do. `PinManager` truncates `pinned.json` in place and is not
  the model to copy.
- A bad file is a miss, never an error. A missing file, invalid JSON, another schema version
  or another `apps` version all mean "start empty". A newer `apps` may parse or compare versions
  differently, so its cache is dropped.
- A `checked_at` in the future counts as stale (Sparkle resets such dates).
- There is no cross-process lock. Two runs at the same time are rare. The last writer wins, and both
  files are complete because of the atomic rename. Most tools we surveyed accept this.

SQLite was rejected: it adds a native dependency and AOT work, and a few hundred rows do not need
queries or partial writes.

## Conditional requests (ETag)

A run now asks most sources every time, so unchanged responses should not be downloaded again.
`ETagHandler` sits in the HTTP client pipeline, so no scanner knows about it:

- It stores the body and the `ETag` of a `200` in `~/.local/share/apps/http-cache/`, one file per client and
  URL. The next request sends `If-None-Match`
  ([RFC 9110, section 13.1.2](https://www.rfc-editor.org/rfc/rfc9110.html#section-13.1.2)). On a `304`, the
  scanner gets the stored body as a `200`.
- A client opts in with `useETags: true` in `AddCheckerClient`. The sources that support it are the Homebrew API,
  GitHub (site, API and raw files), NuGet, the .NET release index, PyPI, endoflife.date, and most Sparkle and
  Electron feeds. Chrome, iTunes, npm, Docker Hub, JetBrains, Go, python.org and Zed send no `ETag`.
- NuGet and the .NET release index send the `ETag` without quotes, which
  [section 8.8.3](https://www.rfc-editor.org/rfc/rfc9110.html#section-8.8.3) does not allow. The raw value is stored
  and sent back unchanged.
- Requests with an `Authorization` header are not stored, and `no-store` is respected on both sides
  ([RFC 9111, section 5.2](https://www.rfc-editor.org/rfc/rfc9111.html#section-5.2)). File names are hashes, so this
  store does not write a feed URL to disk. The keys in `cache.json` and the logs do hold feed URLs.
- The list of `apps` releases is requested with `no-store`. It names the binary that `--upgrade` installs with `sudo`,
  so it must not come from a file that any program of the user can change.
- A file that no run used for 30 days is deleted.

Measured with `--refresh`: 75 of 159 requests get a `304`. The gain is download size. The time is about the
same, because a conditional request still makes the round trip. GitHub also counts a `304` against the rate
limit when the request has no token
([REST best practices](https://docs.github.com/en/rest/using-the-rest-api/best-practices-for-using-the-rest-api#use-conditional-requests)).

## Tiered TTL: not now

All components share the same age limits. Add per-component values only if measurement shows a need.

## Prior art

| Tool | What is cached | TTL | Notable |
|---|---|---|---|
| pip self-check | remote version only | 7 days | atomic write, verdict computed live |
| update-notifier | remote latest | 1 day | time written only on success |
| gh CLI | latest release | 24 h | failed check writes nothing |
| Homebrew | raw API metadata | 450 s to 7 days | ETag, stale fallback on error, atomic write |
| Renovate | raw release lists | soft 30 min, hard 7 days | stale value on error |
| npm-check-updates | remote versions | 10 min for the whole file | no atomic write |
| Sparkle | appcast through the HTTP cache | 1 day | forced full refresh every 3 weeks |
| oh-my-zsh | check time only | 13 days | anti-pattern: writes the time on error |

## Open questions

1. Is 24 h right for the self-update check?
2. Is `--refresh` enough, or do we also want an environment variable that turns
   the cache off (as `NO_UPDATE_NOTIFIER` or `DENO_NO_UPDATE_CHECK` do)?

## Suggested first step

Build the cache file and the gate in `CheckOrchestrator`, and put the Application (macOS) scanner
behind it first: it owns the slow GitHub feeds. Measure warm and cold runs, then add the other
scanners' keys.
