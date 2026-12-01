# costats <img src="src/costats.App/Resources/tray-icon.ico" width="20" height="20" alt="costats icon" />

A lightweight Windows tray app that shows live status, plus token usage and spend, for AI coding providers like Codex and Claude Code, optionally GitHub Copilot.

<p align="center">
  <img src="assets/image.png" alt="costats widget screenshot" width="360" />
</p>

## What it shows
- Session and weekly utilization with reset timers and pace indicators.
- Daily tokens + cost and 30-day rolling tokens + cost.
- Overage or credit balance when available.
- One-tap tray widget and a global hotkey (`Ctrl+Alt+U`).

## Install

**One-step PowerShell (technical)**
```powershell
iwr -useb https://raw.githubusercontent.com/fmdz387/costats/master/scripts/install.ps1 | iex
```
Downloads the latest release, installs per-user and creates a Start Menu shortcut.
Portable installs now auto-check for updates in the background on startup and stage updates safely for the next launch.

**From source:** see **Build** below.

## Usage
- Click the tray icon to open the widget.
- Press `Ctrl+Alt+U` to toggle the widget (configurable).
- Open Settings to set refresh interval or start at login.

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
Settings are stored at:
`%LOCALAPPDATA%\costats\settings.json`

Common settings:
- `RefreshMinutes` (default 5)
- `Hotkey` (default `Ctrl+Alt+U`)
- `StartAtLogin` (true/false)
- `CopilotEnabled` (true/false)
- `ClaudeUsageSource` (`Auto`, `OAuth`, `CLI`, `Web`), `ClaudeCliFallbackEnabled`, `ClaudeShowCredits`, `ClaudeShowResetCredits`, `ClaudeShowSubscriptionDates`, `ClaudeShowModelWindows`, `ClaudeStatusPageEnabled`, `ClaudeWorkspaceSpendEnabled`

Optional environment variable:
- `CODEX_HOME` to point to a custom Codex config/logs directory.

## GitHub Copilot (experimental)
1. Create a **classic** GitHub personal access token with the **`copilot`** and **`read:user`** scopes.
2. Open Settings → Copilot, enable the provider, and paste the token.
3. Tokens are stored in Windows Credential Manager (not in `settings.json`).
4. This relies on an unofficial GitHub endpoint and may break without notice.

## Claude
The Claude provider is a Windows port of [CodexBar](https://github.com/steipete/CodexBar)'s Claude support.

- **Quotas:** 5-hour session and weekly windows, model-specific weekly limits (e.g. "Sonnet only", "Fable only"), and Daily Routines, each with reset time and pace.
- **Billing:** Extra usage spend vs. monthly cap (rolls over at 00:00 UTC on the 1st), prepaid credits, cloud-session credits, Limit Reset Credits ("Reset for free"), and plan renewal/expiry.
- **Identity:** account email and plan, including Max 5x / 20x and Team seat tiers.
- **Local cost:** today and 30-day tokens and API-price cost from transcripts, with top projects. Each request is priced on its own (long-context tiers and 1-hour cache writes included), and counters are 64-bit so multi-billion-token months don't overflow.
- **Organization spend:** today/7d/30d API spend from an optional Admin API key, with an optional per-workspace breakdown.
- **Service status:** incidents from status.claude.com.

**Usage source** (Settings → Claude Code): `Auto` tries Claude Code's OAuth login, then `claude /usage`, then the claude.ai cookie. `OAuth`, `CLI` and `Web` use only that source. If every live source fails, the last quota stays on screen, marked stale, for up to 24h.
- **OAuth:** reads `~/.claude/.credentials.json` (or `CLAUDE_CONFIG_DIR`). When the token expires, costats runs the Claude CLI so Claude Code refreshes its own login. costats never writes Claude Code's credential file.
- **CLI:** runs `claude /usage` non-interactively in `%LOCALAPPDATA%\costats\costats-claude-probe` (hooks and MCP servers disabled) and deletes the transcript Claude Code writes for that folder. Set `CLAUDE_CLI_PATH` to override binary discovery.
- **Web:** paste your claude.ai `sessionKey` cookie in Settings. It is stored in Windows Credential Manager, and rotated keys are saved automatically. Browser cookies are not imported automatically, because Chromium's app-bound encryption blocks other apps from reading them.
- **Admin API:** paste an `sk-ant-admin…` key in Settings, or set `ANTHROPIC_ADMIN_KEY`.

## Updates
- Portable ZIP installs (`install.ps1`): on startup, costats checks GitHub Releases (default every 6 hours), stages a matching architecture update and applies it on the next startup via an external updater process so binaries can be replaced safely.
- Integrity: if release checksum assets are present (`.sha256`), costats validates SHA-256 before staging.
- Rollback safety: updater swap uses backup/rollback logic and writes logs to `%LOCALAPPDATA%\costats\updates\apply-update.log`.
- MSIX/AppInstaller installs: `costats.appinstaller` uses OnLaunch checks and background update tasks managed by Windows App Installer.
- Update policy can be configured in `appsettings.json` under `Costats:Update` (`Enabled`, `Repository`, `CheckIntervalHours`, `AllowPrerelease`, `ApplyStagedUpdateOnStartup`).

## Data sources
- Codex usage: OAuth usage endpoint via `~/.codex/auth.json` (or `CODEX_HOME`), with local logs as a fallback for estimates.
- Claude usage: OAuth usage endpoint via `~/.claude/.credentials.json`, falling back to `claude /usage` and the claude.ai web API (see **Claude** above).
- Copilot usage: GitHub Copilot usage endpoint via a personal access token stored in Windows Credential Manager.
- Token + cost estimates: local JSONL logs from `~/.codex/sessions` and `~/.claude/projects` (plus `CLAUDE_CONFIG_DIR`, `~/.config/claude/projects`, Claude Desktop Code/Cowork sessions and claude-swap profiles). Claude scans are incremental and cached in `%LOCALAPPDATA%statsche`.

## Security & privacy
- Reads local auth and log files on your machine.
- Sends requests only to provider APIs to fetch usage data; no third-party telemetry.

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

# Publish portable single-file binaries (x64 + arm64), with .sha256 checksums
.\scripts\publish.ps1
```

## Linux/MacOS
- [CodexBar](https://github.com/steipete/CodexBar) is an original MacOS/Linux app for stats.
