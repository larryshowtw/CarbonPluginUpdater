# CarbonPluginUpdater

A lightweight Windows CLI tool that checks Rust **Carbon / Oxide** `.cs` plugins for updates, stages verified downloads, and moves replaced files to the **Windows Recycle Bin** for easy rollback.

> **Important:** This is a standalone Windows tool, **not** a Rust server plugin. Do **not** place `CarbonPluginUpdater.cs` or `CarbonPluginUpdater.exe` inside `carbon/plugins/` or `oxide/plugins/`.

## Features

- Compares `[Info("Title", "Author", "Version")]` attributes in parallel (default `4` threads, configurable `1`–`8`).
- Defaults to `https://umod.org/plugins/<PluginName>.cs` for unlisted plugins, with custom direct URL (`http`/`https` only) and `SKIP` overrides via `plugin_sources.txt`.
- **Fast repeat scans:** Saves `ETag` and `Last-Modified` headers in `plugin_cache.txt` to skip downloading unchanged files via HTTP `304` (`[304]`), and probes only the top of large (> 32 KB) or unknown-length responses to stop early when no update is available (`[fast]`). Automatically bypasses the cache if the local plugin is older than the cached remote version.
- **Live progress:** Prints each result as it finishes (`[ 1/23]`) with elapsed milliseconds, plus a `[WAIT]` heartbeat every 3 seconds for requests taking 2.5s or longer.
- **Safe replacement:** Stages downloads to a `.updater.tmp` file first, checks byte length, moves the old `.cs` file to the Windows Recycle Bin, then renames the new file into place.
- **Validation:** Rejects HTML/JSON responses (via `Content-Type` and content prefix checks), enforces a 100-byte minimum and 10 MB maximum size, verifies a C# `class` declaration and `[Info]` version, and applies a 2-second regex timeout.
- **Resilient networking:** Forces TLS 1.2 on .NET Framework 4.x, disables `Expect100Continue` and system proxy/WPAD auto-detection (`Proxy = null`), reuses sockets via `KeepAlive`, handles UTF-8/UTF-16 BOMs and gzip/deflate compression, and retries once on HTTP `429` (`Retry-After`, capped at 10s), `5xx`, timeouts, and connection failures.
- Supports multiple servers by dragging and dropping any `plugins` folder onto `CarbonPluginUpdater.exe`.

## Requirements

- Windows with .NET Framework 4.5+ (pre-installed on Windows 10 and Windows 11).

## Download or Build

### Option 1: Prebuilt Binary (GitHub Releases)
1. Download `CarbonPluginUpdater.exe` from the **Releases** page and place it in a separate tools folder (outside your server's `plugins` folder).
2. Because the binary is unsigned, Windows Defender SmartScreen may display *"Windows protected your PC"* on first launch. If you trust the release, click **More info → Run anyway** — or build it yourself below.

### Option 2: Build from Source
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
  - `CarbonPluginUpdater.exe --no-pause` — skip the `"Press any key to exit..."` prompt.
  - `CarbonPluginUpdater.exe --no-cache` — ignore `plugin_cache.txt` and force full checks.

## Configuration (`plugin_sources.txt`)

```ini
# Path to your plugins folder
DIR=C:\RustServer\carbon\plugins

# Optional tuning (uncomment to override defaults)
# THREADS=4   (range: 1-8)
# TIMEOUT=8   (seconds, range: 3-30)

# Skip paid, login-gated, or locally modified plugins
MyPaidPlugin.cs=SKIP
CustomLocalizedPlugin.cs=SKIP

# Override with a direct download URL (http/https only)
ExamplePlugin.cs=[https://raw.githubusercontent.com/user/repo/main/ExamplePlugin.cs](https://raw.githubusercontent.com/user/repo/main/ExamplePlugin.cs)
```

## Notes

- **Rollback:** Previous `.cs` files are moved to the Windows Recycle Bin, so you can restore them directly if an updated plugin causes issues.
- **Safety:** Running updates while the server is stopped is safer than live hot-reloading during major Rust updates.
- **Do not commit local files:** Avoid uploading `plugin_sources.txt`, `plugin_cache.txt`, or compiled `.exe` binaries to a public repository; publish binaries via GitHub Releases instead.
