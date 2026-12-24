# apps

Find out what is outdated on your Mac, from GUI apps to SDKs, CLI tools and editor extensions, with one command.

`apps` only reports. It never updates anything itself.

[![CI](https://img.shields.io/github/actions/workflow/status/iamr8/apps/ci.yml?branch=develop&style=flat-square&label=ci)](https://github.com/iamr8/apps/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/iamr8/apps?style=flat-square)](https://github.com/iamr8/apps/releases/latest)

## What it checks

| Kind (`--kind`) | Covers                                                                                                         |
|-----------------|----------------------------------------------------------------------------------------------------------------|
| `app`           | Apps in `/Applications` and `~/Applications`: App Store, Homebrew casks, Sparkle feeds, Electron update feeds |
| `package`       | Homebrew formulae                                                                                              |
| `dev`           | .NET SDKs, runtimes and global tools, Node.js and global npm packages, Go and Go binaries, Docker images, versioned CLI tools |
| `ext`           | VS Code extensions, JetBrains plugins, Chrome extensions, Safari extensions, GitHub CLI extensions                                    |
| `dev`           | .NET SDKs, runtimes and global tools, Node.js and global npm packages, Go and Go binaries, Docker images, versioned CLI tools, and uv, PowerShell, Nmap, Inso and Antigravity CLI installed without Homebrew |
| `dev`           | .NET SDKs, runtimes, global tools and project templates, Node.js and global npm packages, Go and Go binaries, Docker images, versioned CLI tools |
| `dev`           | .NET SDKs, runtimes and global tools, Node.js and global npm packages, Python (python.org and `uv`) and the packages you installed with `pip`, Go and Go binaries, Docker images, versioned CLI tools |
| `ext`           | VS Code extensions, JetBrains plugins, Chrome extensions, Safari extensions                                    |
| `dev`           | .NET SDKs, runtimes and global tools, Node.js and global npm packages, Go and Go binaries, Docker images, versioned CLI tools |
| `ext`           | VS Code extensions, JetBrains plugins, Chrome extensions, Safari extensions, Claude Code plugins                                    |

## Install

Requires macOS 15 or later.

```bash
curl -fsSLO https://github.com/iamr8/apps/releases/latest/download/apps-osx-arm64.tar.gz   # apps-osx-x64.tar.gz for Intel
tar -xzf apps-osx-arm64.tar.gz
./apps --install   # copies apps to /usr/local/bin
```

To update later, run `apps --upgrade`.

## Usage

```
apps                    # show outdated items
apps -a, --all          # show everything, up to date included
apps -k, --kind <kind>  # show one kind: app | package | dev | ext
apps -d, --dry-run      # list what is installed, without checking for updates
apps -r, --refresh      # skip the cache and check everything again
apps -p, --pin <name>   # stop reporting updates for a package
apps --unpin <name>     # report updates for a package again
apps -u, --upgrade      # update apps itself; add --pre for pre-releases
apps -v, --version      # show the version
```

The latest version found for each item is cached for 12 hours (6 hours when nothing was found) in
`~/.local/share/apps/cache.json`. Logs are in `~/.local/share/apps/log/`.

## Build from source

Requires the .NET 11 SDK.

```bash
git clone https://github.com/iamr8/apps.git
cd apps
dotnet publish apps/apps.csproj -c Release -r osx-arm64 -o publish   # osx-x64 for Intel
./publish/apps --install
```

## License

[CC BY-NC 4.0](LICENSE): free for non-commercial use.
