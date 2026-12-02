# Contributing to AutoMarket Pro

Thank you for your interest in contributing! This guide covers development setup, the build workflow, and how to cut a release.

## Prerequisites

- **.NET 10.0 SDK**
- A working **Dalamud** development environment (XIVLauncher, XIV on Mac, or XIVLauncher.Core on Linux)
- **Git**

The project targets `net10.0-windows` and references Dalamud API level 15. It builds on Windows, macOS and Linux. The Dalamud library path is resolved automatically from the csproj based on your OS:

- **Windows**: `%APPDATA%\XIVLauncher\addon\Hooks\dev\`
- **macOS**: `~/Library/Application Support/XIV on Mac/dalamud/Hooks/dev/`
- **Linux**: `~/.xlcore/dalamud/Hooks/dev/`

If yours is elsewhere, set `DALAMUD_HOME` or pass `-p:DalamudLibPath=/path/to/Hooks/dev/` to `dotnet build`. Launch the game once with Dalamud first so it downloads these libraries.

`make build` deploys to a per-OS plugin directory (see `make info`). Override it with `make build PLUGIN_DIR=/path/to/your/dev/plugin/folder`, and add that folder as a dev plugin location in Dalamud's settings if it isn't one already.

## Getting Started

```bash
git clone https://github.com/bimilbimil/AutomarketPro.git
cd AutomarketPro
make build
```

`make build` compiles a Debug build and copies the plugin files to your Dalamud dev plugins directory so you can test immediately.

## Project Structure

```
AutomarketPro/
├── AutomarketPro.cs          # Plugin entry point, service wiring
├── Core/
│   └── Configuration.cs      # Persisted settings
├── Models/
│   ├── ScannedItem.cs        # Item data model
│   └── RunSummary.cs         # Automation run results
├── Services/
│   ├── MarketScanner.cs      # Inventory scan + Universalis price fetching
│   └── RetainerAutomation.cs # Orchestrates full cycle and clear cycle
├── Automation/
│   ├── ItemListing.cs        # All retainer UI interactions (list, vendor, clear)
│   └── RetainerInteraction.cs# Retainer bell / SelectString / window navigation
└── UI/
    └── MainWindow.cs         # ImGui window and all tabs
```

## Makefile Targets

| Target | Description |
|--------|-------------|
| `make build` | Compile (Debug) and deploy to local Dalamud plugins dir |
| `make build-only` | Compile without deploying |
| `make deploy` | Copy already-built files to plugins dir |
| `make package RELEASE_TAG=vX.Y.Z` | Create `dist/AutomarketPro.zip` for release |
| `make package-dev` | Create `dist/AutomarketPro-dev.zip` |
| `make clean` | Remove build artifacts |
| `make rebuild` | Clean then build |
| `make info` | Show build and install paths |

## Release Workflow

The release tag is the single source of truth for the version: tag `vX.Y.Z` means `AssemblyVersion` `X.Y.Z.0` everywhere. Requires `jq` and `zip`.

1. **Package** — one command sets the version and builds:
   ```bash
   make package RELEASE_TAG=vX.Y.Z
   ```
   This runs `scripts/set-version.sh`, which writes `X.Y.Z.0` to `AutomarketPro.json`, `AutomarketPro.yaml` and `repo.json`, and points `repo.json`'s download links at the `vX.Y.Z` release with a fresh `LastUpdate`. It then builds a **Release** binary (the DLL is stamped with the same version, read from `AutomarketPro.json`) and writes `dist/AutomarketPro.zip`.

   It refuses to run if the tag is missing, isn't `vX.Y.Z`, already exists, or isn't higher than the current version (Dalamud only offers updates when the version goes up).

2. **Commit, tag and push:**
   ```bash
   git add AutomarketPro.json AutomarketPro.yaml repo.json
   git commit -m "release vX.Y.Z"
   git tag vX.Y.Z
   git push && git push --tags
   ```

3. **Create a GitHub Release** for tag `vX.Y.Z` and upload `dist/AutomarketPro.zip` (`dist/` is gitignored). The asset must be named `AutomarketPro.zip` to match the download links.

Never edit `AssemblyVersion` by hand. To fix a botched release, cut a new patch version instead.

Dalamud detects updates via the `AssemblyVersion` in `repo.json`, which is hosted at:
```
https://raw.githubusercontent.com/bimilbimil/AutomarketPro/main/repo.json
```

## Testing

### Unit tests

Pricing and profit decisions live in Dalamud-free files under `Core/` (`PriceMath.cs`, `Profitability.cs`). The test project compiles those files directly, so the tests run anywhere without the game or Dalamud:

```bash
dotnet test tests/AutomarketPro.Tests
```

When you change list/vendor/reprice logic, put the decision in `Core/` and add a test for it. Keep Dalamud and FFXIVClientStructs types out of those files.

CI (`.github/workflows/build.yml`) runs the tests and a Release build of the plugin, against the latest Dalamud dev libraries, on every push and pull request to `main`.

### In-game testing

Enable **Debug Logs** in the plugin Settings tab. All automation output appears in the **Debug** tab in real time. Useful areas to watch:

- **Scan**: item discovery, Universalis API responses, profit decisions
- **Listing**: retainer opening, context menu interactions, slot counting
- **Clear**: withdrawal flow, inventory/retainer bag space checks

## Dependencies

| Package | Version | Source |
|---------|---------|--------|
| ECommons | 3.2.1.6 | NuGet |
| ImGui.NET | 1.89.9.1 | NuGet |
| Dalamud + FFXIVClientStructs | (from Dalamud lib path) | Local ref |

## Code Guidelines

- Follow standard C# conventions
- All game UI interactions must run on the **framework thread** via `RunOnFrameworkThreadAsync` — never call `Thread.Sleep` inside a framework thread lambda
- Read stale-prone game memory (e.g. `RetainerManager.MarketItemCount`) once at session start and track changes locally
- Keep comments minimal — only when the *why* is non-obvious

## Submitting Changes

1. Branch from `main`
2. Make and test your changes
3. Open a pull request with a clear description

## Questions?

Open an issue on [GitHub](https://github.com/bimilbimil/AutomarketPro/issues).
