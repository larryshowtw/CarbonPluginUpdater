# CarbonPluginUpdater

A lightweight Windows CLI tool that checks Rust **Carbon / Oxide** `.cs` plugins for updates, stages verified downloads, and moves replaced files to the **Windows Recycle Bin** for easy rollback.

> **Important:** This is a standalone Windows tool, **not** a Rust server plugin. Do **not** place `CarbonPluginUpdater.cs` inside `carbon/plugins/` or `oxide/plugins/`.

## Features

- Compares `[Info("Title", "Author", "Version")]` attributes in parallel (up to 4 threads).
- Defaults to `https://umod.org/plugins/<PluginName>.cs` for unlisted plugins.
- Supports custom direct URLs (e.g. GitHub raw links) and `SKIP` entries via `plugin_sources.txt`.
- Validates responses before replacing (checks minimum length, rejects HTML/JSON error pages, verifies a C# `class` declaration and `[Info]` version).
- Stages each download to a `.updater.tmp` file first, moves the old `.cs` file to the Windows Recycle Bin, then renames the new file into place.
- Handles UTF-8/UTF-16 BOMs, gzip/deflate compression, timeouts, and retries for HTTP `429` (`Retry-After`) and `5xx` errors.
- Supports multiple servers by dragging and dropping any `plugins` folder onto `CarbonPluginUpdater.exe`.

## Requirements

- Windows with .NET Framework 4.5+ (pre-installed on Windows 10 and Windows 11).

## Build from Source

1. Keep `CarbonPluginUpdater.cs` and `Build_Updater.bat` in a separate tools folder (outside your server's `plugins` folder).
2. Double-click `Build_Updater.bat`.
3. It uses Windows' built-in `csc.exe` to compile `CarbonPluginUpdater.exe` with no extra SDKs needed.

## Usage

### Interactive Mode
1. Double-click `CarbonPluginUpdater.exe`.
2. On first run, it generates `plugin_sources.txt`. If `DIR=` is blank, it auto-detects `carbon\plugins` or `oxide\plugins` next to the exe, or prompts you to paste/drag a folder path (with an option to save it).
3. Review the status list and enter `Y` to replace outdated plugins.

### Multiple Servers / Automation
- **Drag and drop:** Drop any server's `plugins` folder onto `CarbonPluginUpdater.exe`.
- **CLI flags:**
  - `CarbonPluginUpdater.exe "C:\Path\To\carbon\plugins"` — scan a specific folder.
  - `CarbonPluginUpdater.exe --auto` — apply updates without confirmation or exit pause (returns exit code `0` on success, `1` on config or write errors).
  - `CarbonPluginUpdater.exe --no-pause` — skip the "Press any key to exit..." prompt.

## Configuration (`plugin_sources.txt`)

```ini
# Path to your plugins folder
DIR=C:\RustServer\carbon\plugins

# Skip paid, login-gated, or locally modified plugins
MyPaidPlugin.cs=SKIP
CustomLocalizedPlugin.cs=SKIP

# Override with a direct download URL (http/https only)
ExamplePlugin.cs=[https://raw.githubusercontent.com/user/repo/main/ExamplePlugin.cs](https://raw.githubusercontent.com/user/repo/main/ExamplePlugin.cs)