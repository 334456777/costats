# costats <img src="src/costats.App/Resources/tray-icon.ico" width="20" height="20" alt="costats icon" />

A lightweight Windows tray app that shows live Claude Code usage quotas, token counts and spend.

<p align="center">
  <img src="assets/image.png" alt="costats widget screenshot" width="360" />
</p>

## What it shows
- **Quotas:** 5-hour session and weekly windows, model-specific weekly limits (e.g. "仅 Sonnet", "仅 Fable"), and Daily Routines. Each shows its reset time and a pace tick where usage would be at an even rate.
- **Billing:** Extra usage spend vs. monthly cap (rolls over at 00:00 UTC on the 1st), prepaid credits, cloud-session credits, Limit Reset Credits ("Reset for free"), and plan renewal/expiry (only while the quota comes from claude.ai).
- **Identity:** account email and plan, including Max 5x / 20x and Team seat tiers.
- **Local cost:** today and 30-day tokens and API-price cost from transcripts, with top projects. Each request is priced on its own (long-context tiers and 1-hour cache writes included).
- **Organization spend:** today/7d/30d API spend from an optional Admin API key, with an optional per-workspace breakdown.
- **Service status:** the current state from status.claude.com, normal or not.

The Claude provider is a Windows port of [CodexBar](https://github.com/steipete/CodexBar)'s Claude support.

## Install
costats needs the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (x64). Each release is a single file, the x64 `costats.App.exe` (about 1.8 MB); Arm64 PCs run it under emulation, with the x64 runtime.

Install the latest release, or build from source (see **Build** below):
```powershell
iwr -useb https://raw.githubusercontent.com/334456777/costats/master/scripts/install.ps1 | iex
```
The script downloads the latest release, installs per-user and creates a Start Menu shortcut. costats does not update itself.

## Usage
- The interface, including error messages, is in Simplified Chinese.
- Click the tray icon to open the widget. Scroll with the mouse wheel when the content is taller than the window.
- Press `Ctrl+Alt+U` to toggle the widget (configurable).
- Open 设置 (Settings) for the theme (跟随系统, 浅色 or 深色), refresh interval, start at login, and the Claude options below.

## Insights Card CLI
Generate a shareable Claude Code Insights card from `report.html` ([full docs](tools/insights-cli/README.md)):

<p align="center">
  <img src="tools/insights-cli/assets/costats-insights.png" alt="costats insights card example" width="400" />
</p>

```powershell
npx costats ccinsights
```

By default it reads `~/.claude/usage-data/report.html` and writes the PNG to `~/.costats/images/costats-insights.png`.

Optional flags:
- `--json <path>` to export the extracted JSON alongside the PNG.
- `--no-open` to avoid opening the image viewer.
Requires an active Claude Code OAuth login (uses `~/.claude/.credentials.json`).
First run may download a Playwright Chromium binary for rendering.

## Configuration
Settings are stored at `%LOCALAPPDATA%\costats\settings.json`:
- `Theme` (`System`, `Light`, `Dark`; default `System`)
- `RefreshMinutes` (default 5)
- `Hotkey` (default `Ctrl+Alt+U`)
- `StartAtLogin` (true/false)
- `ClaudeUsageSource` (`Auto`, `OAuth`, `CLI`, `Web`), `ClaudeCliFallbackEnabled`, `ClaudeShowCredits`, `ClaudeShowResetCredits`, `ClaudeShowSubscriptionDates`, `ClaudeShowModelWindows`, `ClaudeStatusPageEnabled`, `ClaudeWorkspaceSpendEnabled`

## Data sources
**Usage source** (设置 → 用量来源): `Auto` (自动) tries Claude Code's OAuth login, then `claude /usage`, then the claude.ai cookie. `OAuth`, `CLI` and `Web` use only that source. If every live source fails, the last quota stays on screen, marked stale, for up to 24h.
- **OAuth:** reads `~/.claude/.credentials.json` (or `CLAUDE_CONFIG_DIR`). When the token expires, costats runs the Claude CLI so Claude Code refreshes its own login. costats never writes Claude Code's credential file.
- **CLI:** runs `claude /usage` non-interactively in `%LOCALAPPDATA%\costats\costats-claude-probe` (hooks and MCP servers disabled) and deletes the transcript Claude Code writes for that folder. Set `CLAUDE_CLI_PATH` to override binary discovery.
- **Web:** paste your claude.ai `sessionKey` cookie in Settings. It is stored in Windows Credential Manager, and rotated keys are saved automatically. Browser cookies are not imported automatically, because Chromium's app-bound encryption blocks other apps from reading them.
- **Admin API:** paste an `sk-ant-admin…` key in Settings, or set `ANTHROPIC_ADMIN_KEY`.
- **Local cost:** JSONL transcripts from `~/.claude/projects` (plus `CLAUDE_CONFIG_DIR`, `~/.config/claude/projects`, Claude Desktop Code/Cowork sessions and claude-swap profiles). Scans are incremental and cached in `%LOCALAPPDATA%\costats\cache`. Model prices are updated automatically from [Anthropic's pricing page](https://platform.claude.com/docs/en/about-claude/pricing), so new models need no app update.

## Security & privacy
- Reads local auth and transcript files on your machine.
- Sends requests only to Anthropic (api.anthropic.com, claude.ai, platform.claude.com for the public price list) and status.claude.com, plus api.frankfurter.dev for the exchange rate while yen is the display currency; no telemetry.

## Performance
- Background polling at a fixed interval (default 5 minutes).
- Single-instance, tray-first UI designed to stay lightweight.

## Build
Requires a .NET SDK that supports `net10.0-windows`.
Versioning is centralized via `src/Directory.Build.props` (`VersionPrefix` in `major.minor.patch` format).

```powershell
# Build
dotnet build .\costats.sln -c Release

# Test
dotnet test .\costats.sln

# Publish framework-dependent single-file binaries (x64 + arm64), with .sha256 checksums
.\scripts\publish.ps1
```

## Linux/MacOS
- [CodexBar](https://github.com/steipete/CodexBar) is an original MacOS/Linux app for stats.

## Credits
- The app icon is the "Bar chart" emoji from Microsoft's [Fluent Emoji](https://github.com/microsoft/fluentui-emoji) (MIT). See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
