# Generic Update-Source Matching for Mac Apps

> Status: **accepted** for 0.3.

## Problem

A Mac app with no update source is marked unchecked. In a real run, 7 of 129 apps had none. Each one
could be fixed with its own rule, but app-specific rules do not scale and break when a vendor renames
an app. This record finds rules that use only data every app has.

| App | Why no source was found |
|---|---|
| Superhuman Go (`com.grammarly.ProjectLlama`) | The `grammarly-desktop` cask installs `Grammarly Desktop.app`, so the name-derived token never finds it. |
| logioptionsplus (`com.logi.optionsplus`) | The `logi-options+` token cannot be derived from the folder name, and the cask has no `app` artifact. |
| LogiPluginService | Its id appears only in the `logi-options+` `zap` list. |
| Numbers, Pages, Keynote 14.5 | The App Store listing (`com.apple.iWork.*`, store id 409203825) no longer exists. Apple lists new apps (`com.apple.Numbers`, 16.0) instead. |
| Chrome Glass | No cask, no feed. |

The checklist also calls these apps "failures" while the footer calls them "unchecked". No check
failed: the log shows 0 errors.

## Decision

### 1. Match casks by bundle id

The scanner finds a cask today by deriving tokens from the app name and folder, then fuzzy-matching
them against `cask_names.txt`. A bundle id is a better key: it is unique, it does not change when an
app is renamed, and casks already list it in their `uninstall` stanza.

- **Source.** `https://formulae.brew.sh/api/cask.json`, Homebrew's public catalog of all casks
  (2.2 MB gzip). It sends an `ETag`. Homebrew's own local cache is an internal format that has changed
  before, so it is not used.
- **Index.** Read the catalog one cask at a time (`DeserializeAsyncEnumerable`) and keep, per cask token, the ids in its
  `uninstall` keys `quit`, `launchctl`, `signal` and `login_item`. `zap` is ignored: other casks list
  shared files there (the `tidgi` cask's `zap` names VS Code's id). Store the index with its `ETag` in
  `~/.local/share/apps/cask-index.json`. Refresh it with `If-None-Match` once a day.
- **Lookup.** Runs only for an app that the current name and fuzzy steps did not match, so a run with
  no misses costs nothing.
  1. Casks that list the bundle id exactly. If none, casks that list an id starting with
     `<bundle id>.` (Grammarly lists only `com.grammarly.ProjectLlama.LoginHelper` and similar).
  2. Keep a cask only when it owns the id: it names the app's `.app` file (in its `app` artifact or an
     `uninstall delete` path), or most of its ids share the bundle id's vendor domain (the first two
     labels, `com.google`). This drops casks that only quit another app, such as
     `wondershare-uniconverter`, which quits `com.google.Chrome`. The file name is needed because a
     vendor can use two domains: `logi-options+` lists four `com.logi` and four `com.logitech` ids.
  3. Use the cask only when exactly one is left. Fetch its current version from
     `/api/cask/{token}.json`. The cask is not verified again by artifact, because the index already
     checked that it owns the id.

A test run against the real catalog on one Mac gave no wrong matches. Five apps installed as casks
matched their own cask. It also matched Superhuman Go to `grammarly-desktop`, logioptionsplus to
`logi-options+`, and gave no cask for Safari.

### 2. Name a delisted App Store app

An App Store app whose lookup returns no Mac version has lost its listing: it was delisted or replaced
by a new app. The table shows "not in Mac App Store". As with "not on Docker Hub", an item with a
known reason is not counted as unchecked. The label is set when results are classified, so a cached
"not found" keeps it. A failed request is not cached and is not labeled.

### 3. Count unchecked apart from failed

Only an error counts as a failure. The progress output shows a row for a source only when it failed:
`[!] Applications: 129 apps · 1 failure`. Apps with no source appear only in the footer, as unchecked.

## Not covered

- LogiPluginService and Chrome Glass stay unchecked. A `zap`-only id is too weak, and Chrome Glass has
  no source.
- Delisted App Store apps do not move to their new listing. Only the vendor knows that two listings are
  the same app.

## Test scenarios

- An app with a unique exact id in one cask's `uninstall` resolves to that cask.
- An app whose id appears only as a prefix (`<id>.LoginHelper`) resolves when one cask is left.
- A cask that lists the id but whose other ids belong to another vendor is dropped.
- Two casks left after the vendor check: no match.
- An id found only in `zap`: no match.
- The index is not downloaded when every app matched by name.
- A fresh index is not downloaded again within a day; a `304` keeps the stored index.
- A catalog download failure leaves the app unchecked and logs a warning; the run goes on.
- An App Store app with no Mac result is labeled "not in Mac App Store", also from the cache; a
  failed lookup is not labeled.
- An unchecked app adds no row to the progress output; an error adds a row with "1 failure".
