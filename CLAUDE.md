# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Overview

costats is a Windows tray app (WPF, .NET 10, `net10.0-windows`) that shows live Claude Code usage quotas, token counts and spend. The Claude provider is a Windows port of [CodexBar](https://github.com/steipete/CodexBar)'s Claude support. Its upstream behavior is documented in CodexBar's `docs/claude.md`.

## Commands

```powershell
dotnet build costats.sln -c Debug
dotnet test costats.sln
dotnet test costats.sln --filter "FullyQualifiedName~ClaudeCostScannerTests"   # one class
dotnet test costats.sln --filter "FullyQualifiedName~ClaudeCostScannerTests.AppendedLinesAreParsedIncrementally"   # one test
dotnet run --project src\costats.App                                           # run the app
.\scripts\publish.ps1                                                          # framework-dependent single-file x64 + arm64 builds with .sha256
.\scripts\bump-version.ps1 -Bump patch                                         # version lives only in src/Directory.Build.props (-IncludeCli also bumps tools/insights-cli)
```

- The app is single-instance (named pipe `costats`). If an installed copy is already running, a newly launched build only signals that copy to show its widget, then exits. Quit the running copy before testing a local build.
- Package versions are managed centrally in `Directory.Packages.props`. Project files must not specify versions.
- Builds are framework-dependent: the published exe needs the .NET 10 Desktop Runtime on the machine. The test project targets `net10.0-windows` because it references the WPF project.
- CI (`.github/workflows/ci.yml`) builds and tests Debug and Release on windows-latest. Pushing a `v*.*.*` tag runs `release.yml`.
- `tools/insights-cli` is a separate Node package (`npx costats ccinsights`). It is not part of the .NET solution.
- `.editorconfig` holds the C# style: file-scoped namespaces, `System` usings first, `_camelCase` private fields, PascalCase constants.

## Architecture

One WPF project, `src/costats.App`, composed by hand in `App.xaml.cs` (no generic host or DI container). Its folders keep the namespaces they had as separate projects:

- `Core/Pulse/`: immutable records.
  - `ProviderReading` is the Claude result: `UsagePulse`, the plan, the header status line, plus `Health` and `Error`.
  - `UsagePulse` holds the session and weekly meters and `ExtraLanes` (all `QuotaLane`), `Details` (label/value rows), a `SpendingBucket`, and a `ConsumptionDigest` (token/cost history).
  - Token counters are `long`, and every addition goes through `SaturatingMath`. Real 30-day Claude totals exceed `int.MaxValue` many times over, so keep both rules for any new counters.
- `Application/`:
  - `PulseOrchestrator` reads `ClaudeSource` on a timer, one read at a time, and raises `Updated` with a `PulseState`.
  - `AppSettings` is mutable and shared. The settings window changes it live, and `ClaudeSource` re-reads it on every refresh.
- `Infrastructure/`:
  - `Claude/` is the Claude provider. Its pieces are described in the next section.
  - `Security/CredentialVault` stores secrets in Windows Credential Manager under `CredentialKeys`.
- App (project root, `Services/`, `ViewModels/`):
  - `PulseViewModel` maps each `PulseState` to a new `ProviderPulseViewModel`, which the widget (`GlassWidgetWindow.xaml`) binds to. Session, weekly and extra meters share one `QuotaLaneViewModel` template. The widget and settings window hide their scrollbars; content scrolls with the mouse wheel. The widget is mouse-only: Tab does not move focus there. Its width is fixed and its height follows the content (`SizeToContent`), capped at the screen's work area; `TrayHost` places it again above the taskbar whenever its size changes.
  - `HotkeyService` registers `AppSettings.Hotkey` with Win32 `RegisterHotKey`; `TrayHost` owns the tray icon and shows the windows.
  - Usage bars draw a pace tick (where usage would be at an even rate) through the `PaceMarker` attached properties in the bar template.
  - Styling uses WPF's Fluent theme. `Services/ThemeService` sets `Application.ThemeMode` from `AppSettings.Theme` (System, Light or Dark) and gives both borderless windows the Mica backdrop. The widget does not use Acrylic: it lets a bright wallpaper through, which made the dark widget far brighter than Settings. Shared styles live in `App.xaml`. Colors are `DynamicResource` references to Fluent theme keys (such as `TextFillColorPrimaryBrush` or `SystemFillColorCriticalBrush`), so they follow theme switches. The only fixed colors are the Claude logo and the close button's red hover.
  - `ThemeMode` is marked experimental (`WPF0001`) in .NET 10; `ThemeService` suppresses the warning where it sets it.
- WPF's implicit usings leave out `System.IO` and `System.Net.Http`; the project adds them as global usings.
- Shared helpers to reuse instead of repeating the pattern:
  - Win32 calls go in `Infrastructure/Windows/NativeMethods` as `LibraryImport` (the project allows unsafe code for it). No `DllImport` elsewhere.
  - Cache and settings files are written with `Infrastructure/AtomicFile` (temporary file, then move), never `File.WriteAllText` on the target.
  - A task that is not awaited ends in `.Forget("operation")` (`Application/TaskExtensions`), which logs its failure.
  - `JsonSettingsStore` serializes saves, because the settings window saves on every change without waiting.
- Logging is Serilog's static `Log`, writing to a daily file. Log messages stay in English.
- **All UI text is Simplified Chinese**, including error messages and tray menu items. Product and plan names (Claude, Claude Code, claude.ai, Pro, Max, Team), model names, `sessionKey`, API and token stay as they are.
  - Never show an exception's own `Message`: .NET's messages are English. Use `Application/ErrorText` (`Network`, `Timeout`, `Describe`) and log the exception.
  - Durations, relative times and token counts (万/亿) come from `UsageFormatter`.
  - Money is formatted only through the reading's `MoneyFormat` (`ProviderReading.Money`), never `UsageFormatter.FormatCurrency` directly. `AppSettings.DisplayCurrency` is "USD" or "JPY": with yen, USD amounts are converted at the ECB rate and shown in whole yen ("¥19,263"); amounts the API reports in another currency are shown as reported. Without a rate, dollars stay dollars.
  - `FrameworkElement.Language` is overridden to zh-CN in `App.xaml.cs`, and the fonts pair Segoe UI Variable with Microsoft YaHei UI, so Chinese text uses Chinese glyphs.

### Claude provider (`src/costats.App/Infrastructure/Claude/`)

`ClaudeSource` runs five tasks in parallel on every refresh. `ClaudeReadingBuilder` then maps the results into one `ProviderReading`. The builder is a pure function, so unit tests target it directly.

1. **Quota.** Depends on `AppSettings.ClaudeUsageSource`.
   - `Auto` tries OAuth → CLI → Web.
   - `OAuth`, `CLI` and `Web` use only that source.
   - A successful read is reused for a minute, judged by its `FetchedAt`, also right after a restart: refreshes in that minute send no request. Anthropic rate-limits the usage endpoint.
   - If all live sources fail, the last good snapshot stays on screen, marked stale, for 24h. It is persisted to `%LOCALAPPDATA%\costats\cache\claude-usage-*.json`.
   - `ClaudeOAuthClient` reads Claude Code's `.credentials.json` (from `CLAUDE_CONFIG_DIR`, or `~/.claude`).
     - It never writes to that file. When the token has expired, the CLI is run so that Claude Code refreshes its own login.
   - `ClaudeCliRunner` runs `claude /usage` with stdin closed.
     - In that mode Claude Code prints the usage panel as plain text, so no ConPTY is needed.
     - It runs in `%LOCALAPPDATA%\costats\costats-claude-probe`, and afterwards deletes that folder's transcript directory under `projects/`.
   - `ClaudeWebClient` uses a pasted claude.ai `sessionKey` cookie.
   - The OAuth and Web responses share a JSON shape, parsed by `ClaudeUsageParser`. The CLI text is parsed by `ClaudeCliUsageParser`.
   - Failures are thrown as `ClaudeFetchException` with a `ClaudeFetchErrorKind`.
   - Requests go through `ClaudeHttp.SendAsync`, which turns network errors and timeouts into `ClaudeFetchException` with a Chinese message.
   - JSON fields are read with `Infrastructure/JsonElementExtensions` (`GetStringOrNull`, `GetTrimmedString`, `GetTokenCount`): a missing field or one of another kind yields null or 0 instead of throwing.
2. **Local cost.**
   - `ClaudeCostScanner` incrementally scans `projects/**/*.jsonl`. Its roots come from `ClaudeConfigPaths.ProjectRoots`.
   - Per-file byte offsets are cached in `%LOCALAPPDATA%\costats\cache\claude-cost-*.json`.
   - Rows are deduplicated by `message.id + requestId`: within a file the final streaming chunk wins, and across files the non-sidechain copy is preferred.
   - Cost is computed per request at report time by `ClaudePricing`, so price changes apply without rescanning.
   - `ClaudePriceListClient` downloads Anthropic's pricing page as Markdown (`platform.claude.com/docs/en/about-claude/pricing.md`) and parses its model table, so new models are priced without an app update.
     - It asks every 12 hours. A `claude-*` model without a price that is seen for the first time makes it ask at once, and the costs are recomputed in the same refresh; while it stays unpriced, it asks hourly. The list is saved to `%LOCALAPPDATA%\costats\cache\claude-prices.json` and has no expiry; models the page drops keep their last price.
     - Published prices win over the bundled table. Rows it does not fully understand are skipped, never guessed, and logged.
     - The price date shows only as the cost card's tooltip. A row in the widget appears only when the list has not been read for more than 3 days.
     - Prices are passed as an argument to `ScanAsync` and `ClaudePricing`; there is no global mutable table.
3. **Admin API.** `ClaudeAdminApiClient` reads organization spend. It runs only when a key is saved or `ANTHROPIC_ADMIN_KEY` is set.
4. **Status page.** `ClaudeStatusPageClient` polls status.claude.com, with a 5-minute cache.
5. **Exchange rate.** Only while yen is the display currency, `Infrastructure/Currency/ExchangeRateClient` reads the ECB's USD→JPY reference rate from the Frankfurter API (`api.frankfurter.dev`, no key). A rate is reused for 12 hours, saved to `%LOCALAPPDATA%\costats\cache\exchange-rate-usd-jpy.json`, and used for up to 14 days when requests fail. The settings window shows the rate and its date.

Conventions to keep when changing this provider:
- **Never invent values.** Missing fields stay null. Unknown plans have no label; there is no default "Max". Unknown models stay unpriced and are reported as such.
- **Units.** Monetary values in `extra_usage` and `prepaid` are cents and are divided by 100 (`ExtraUsageRaw.ToExtraUsage` does it for extra usage). `iguana_necktie` (cloud credits) values are already dollars.
- **Prices.** Bundled prices in `ClaudePricing` are the offline fallback; adding new models there is optional. They must come from https://platform.claude.com/docs/en/about-claude/pricing.
  - Cache-read multipliers are not always 0.1×; they differ per model.
  - Long-context tiers apply per request, and are triggered when the prompt (input + cache reads + cache writes) exceeds the threshold.

## Local data paths

- Settings: `%LOCALAPPDATA%\costats\settings.json`
- Logs: `%LOCALAPPDATA%\costats\logs\`
- Caches: `%LOCALAPPDATA%\costats\cache\`
