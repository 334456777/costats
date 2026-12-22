using System.Text.Json;
using costats.Application;
using costats.Application.Security;
using costats.Application.Settings;
using costats.Core.Pulse;
using costats.Infrastructure.Currency;
using costats.Infrastructure.Security;
using Serilog;

namespace costats.Infrastructure.Claude;

/// <summary>
/// Claude provider. Quota comes from the selected live source
/// (Auto: OAuth → CLI → Web); local transcripts supply token/cost history; an optional
/// Admin API key adds organization spend; status.claude.com adds incident state; while yen is the display
/// currency, the ECB's USD→JPY reference rate converts dollar amounts.
/// When every live source fails, the last good quota stays visible and is marked stale.
/// </summary>
public sealed class ClaudeSource
{
    // Part of the cost cache file name; unchanged so the existing cache keeps working.
    private const string CacheId = "claude";

    private static readonly ILogger Logger = Log.ForContext<ClaudeSource>();

    // Renamed with the Chinese UI: the old claude-usage-claude.json holds English window titles.
    private static readonly string SnapshotCachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "costats", "cache", "claude-usage-zh.json");

    private static readonly TimeSpan MinFetchInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan OAuthRateLimitGrace = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan CliMinInterval = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan CliBackoffBase = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CliBackoffCap = TimeSpan.FromHours(1);
    private static readonly TimeSpan StaleLimit = TimeSpan.FromHours(24);
    private static readonly TimeSpan AdminTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SubscriptionTtl = TimeSpan.FromHours(1);

    private readonly AppSettings _settings;
    private readonly CredentialVault _vault;
    private readonly ClaudeStatusPageClient _statusPage;
    private readonly ClaudeOAuthClient _oauth = new();
    private readonly ClaudeWebClient _web = new();
    private readonly ClaudeCliRunner _cli = new();
    private readonly ClaudeAdminApiClient _admin = new();
    private readonly ClaudeCostScanner _scanner;
    private readonly ClaudePriceListClient _prices = new();
    private readonly ExchangeRateClient _yenRate = new("JPY");

    private ClaudeUsageSnapshot? _last;
    private ClaudeReadingBuilder.Inputs? _lastInputs;
    private (ClaudeUsageSnapshot Snapshot, DateTimeOffset At)? _oauthResult;
    private (ClaudeUsageSnapshot Snapshot, DateTimeOffset At)? _cliResult;
    private DateTimeOffset _cliBlockedUntil = DateTimeOffset.MinValue;
    private int _cliFailures;
    private (ClaudeAdminApiClient.AdminSnapshot Snapshot, string KeyHash)? _adminResult;
    private (ClaudeSubscriptionDates? Dates, string Email, DateTimeOffset At)? _subscription;
    private bool _restored;

    public ClaudeSource(
        AppSettings settings,
        CredentialVault vault,
        ClaudeStatusPageClient statusPage)
    {
        _settings = settings;
        _vault = vault;
        _statusPage = statusPage;
        _scanner = new ClaudeCostScanner(ClaudeConfigPaths.ProjectRoots, ClaudeCostScanner.DefaultCachePath(CacheId));
        _web.SessionKeyRotated += key => SaveRotatedSessionKeyAsync(key).Forget("Saving the rotated claude.ai session key");
    }

    public async Task<ProviderReading> ReadAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        RestoreLastSnapshot();

        var quotaTask = FetchQuotaSafeAsync(cancellationToken);
        var costTask = ScanCostSafeAsync(now, cancellationToken);
        var adminTask = FetchAdminSafeAsync(cancellationToken);
        var healthTask = _settings.ClaudeStatusPageEnabled
            ? _statusPage.GetAsync(cancellationToken)
            : Task.FromResult<ServiceHealth?>(null);
        // The rate is asked for only while yen is chosen, so a dollar display never contacts the rate service.
        var rateTask = ShowsYen
            ? _yenRate.GetAsync(cancellationToken)
            : Task.FromResult<ExchangeRate?>(null);

        await Task.WhenAll(quotaTask, costTask, adminTask, healthTask, rateTask).ConfigureAwait(false);

        var (snapshot, error) = quotaTask.Result;

        var stale = false;
        if (snapshot is not null)
        {
            snapshot = await EnrichSubscriptionAsync(snapshot, cancellationToken).ConfigureAwait(false);
            _last = snapshot;
            PersistLastSnapshot(snapshot);
        }
        else if (_last is { } last && now - last.FetchedAt < StaleLimit)
        {
            snapshot = last;
            stale = true;
        }

        var (admin, adminError) = adminTask.Result;
        var inputs = new ClaudeReadingBuilder.Inputs(
            snapshot,
            stale,
            error,
            costTask.Result,
            admin,
            adminError,
            healthTask.Result,
            _settings,
            now,
            rateTask.Result,
            _prices.UpdatedAt);
        _lastInputs = inputs;
        return ClaudeReadingBuilder.Build(inputs);
    }

    /// <summary>
    /// Builds the last reading again with the current display settings, without fetching anything,
    /// so turning a widget setting off hides its content at once. Null before the first read.
    /// </summary>
    public ProviderReading? Rebuild()
        => _lastInputs is { } inputs
            ? ClaudeReadingBuilder.Build(inputs with { Now = DateTimeOffset.UtcNow, Rate = inputs.Rate ?? _yenRate.Last })
            : null;

    private bool ShowsYen => MoneyFormat.NormalizeCurrency(_settings.DisplayCurrency) == "JPY";

    private async Task<(ClaudeUsageSnapshot? Snapshot, string? Error)> FetchQuotaSafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await FetchQuotaAsync(ParseMode(_settings.ClaudeUsageSource), cancellationToken).ConfigureAwait(false), null);
        }
        catch (ClaudeFetchException ex)
        {
            Logger.Information("Claude quota unavailable ({Kind}): {Message}", ex.Kind, ex.Message);
            return (null, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning(ex, "Claude quota fetch failed");
            return (null, $"读取 Claude 用量失败：{ErrorText.Describe(ex)}");
        }
    }

    private async Task<ClaudeUsageSnapshot> FetchQuotaAsync(ClaudeSourceMode mode, CancellationToken cancellationToken)
    {
        // Every read is stamped with its time (FetchedAt), and the last one survives a restart in the cache file.
        // Within a minute of it nothing is requested, whether the app just started, the widget opened or
        // 立即刷新 was clicked: Anthropic rate-limits the usage endpoint.
        if (_last is { } last && Reusable(last, mode, DateTimeOffset.UtcNow))
        {
            return last;
        }

        switch (mode)
        {
            case ClaudeSourceMode.OAuth:
                return await FetchOAuthAsync(allowCliRefresh: _settings.ClaudeCliFallbackEnabled, cancellationToken).ConfigureAwait(false);
            case ClaudeSourceMode.Web:
                return await FetchWebAsync(cancellationToken).ConfigureAwait(false);
            case ClaudeSourceMode.Cli:
                return await FetchCliAsync(cancellationToken).ConfigureAwait(false);
        }

        var failures = new List<ClaudeFetchException>();
        try
        {
            return await FetchOAuthAsync(allowCliRefresh: _settings.ClaudeCliFallbackEnabled, cancellationToken).ConfigureAwait(false);
        }
        catch (ClaudeFetchException ex) when (ex.Kind != ClaudeFetchErrorKind.QuotaUnavailable)
        {
            // The fallbacks report less (no reset credits or per-model limits from the CLI), so say why.
            Logger.Information("Claude OAuth unavailable ({Kind}), trying the next source: {Message}", ex.Kind, ex.Message);
            failures.Add(ex);
        }

        if (_settings.ClaudeCliFallbackEnabled && ClaudeCliRunner.ResolveBinary() is not null)
        {
            try
            {
                return await FetchCliAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ClaudeFetchException ex)
            {
                failures.Add(ex);
            }
        }

        if (await LoadSessionKeyAsync(cancellationToken).ConfigureAwait(false) is not null)
        {
            try
            {
                return await FetchWebAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ClaudeFetchException ex)
            {
                failures.Add(ex);
            }
        }

        // Report the most actionable failure: anything beats "not configured".
        throw failures.FirstOrDefault(f => f.Kind != ClaudeFetchErrorKind.NotConfigured)
            ?? failures.FirstOrDefault()
            ?? new ClaudeFetchException(ClaudeFetchErrorKind.NotConfigured, "未找到 Claude 登录信息，请运行 claude 登录。");
    }

    /// <summary>
    /// A read less than a minute old (by its FetchedAt) is used again instead of requesting, as long as it came
    /// from a source the current setting allows: after switching the source, the new one is asked at once.
    /// </summary>
    public static bool Reusable(ClaudeUsageSnapshot last, ClaudeSourceMode mode, DateTimeOffset now)
    {
        var age = now - last.FetchedAt;
        if (age < TimeSpan.Zero || age >= MinFetchInterval)
        {
            return false;
        }

        return mode switch
        {
            ClaudeSourceMode.OAuth => last.Source == ClaudeDataSource.OAuth,
            ClaudeSourceMode.Web => last.Source == ClaudeDataSource.Web,
            ClaudeSourceMode.Cli => last.Source == ClaudeDataSource.Cli,
            _ => true
        };
    }

    /// <summary>
    /// OAuth usage. While the endpoint is rate-limited, the last OAuth result up to 30 minutes old is kept:
    /// the fallbacks report less (the CLI has no reset credits or per-model limits).
    /// </summary>
    private async Task<ClaudeUsageSnapshot> FetchOAuthAsync(bool allowCliRefresh, CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await FetchOAuthUncachedAsync(allowCliRefresh, cancellationToken).ConfigureAwait(false);
            if (snapshot.Source == ClaudeDataSource.OAuth)
            {
                _oauthResult = (snapshot, DateTimeOffset.UtcNow);
            }

            return snapshot;
        }
        catch (ClaudeFetchException ex) when (ex.Kind == ClaudeFetchErrorKind.RateLimited
            && _oauthResult is { } last && DateTimeOffset.UtcNow - last.At < OAuthRateLimitGrace)
        {
            Logger.Information("Claude OAuth rate-limited; keeping the usage read at {At}", last.At);
            return last.Snapshot;
        }
    }

    private async Task<ClaudeUsageSnapshot> FetchOAuthUncachedAsync(bool allowCliRefresh, CancellationToken cancellationToken)
    {
        var configDir = ClaudeConfigPaths.ResolveConfigDir();
        var credentials = ClaudeConfigPaths.LoadCredentials(configDir)
            ?? throw new ClaudeFetchException(
                ClaudeFetchErrorKind.NotConfigured,
                $"在 {ClaudeConfigPaths.CredentialsPath(configDir)} 中未找到 Claude Code 登录信息，请运行 claude 登录。");

        if (credentials.IsExpired(DateTimeOffset.UtcNow))
        {
            if (!allowCliRefresh || ClaudeCliRunner.ResolveBinary() is null)
            {
                throw new ClaudeFetchException(ClaudeFetchErrorKind.Unauthorized, "Claude Code 登录已过期，请运行一次 claude 刷新登录。");
            }

            // Delegated refresh: Claude Code renews its own token whenever it calls the API, and
            // `/usage` does exactly that. Costats never rewrites Claude Code's credential file.
            var cliSnapshot = await FetchCliAsync(cancellationToken).ConfigureAwait(false);
            var refreshed = ClaudeConfigPaths.LoadCredentials(configDir);
            if (refreshed is null || refreshed.IsExpired(DateTimeOffset.UtcNow))
            {
                Logger.Information("Claude Code's OAuth token is still expired after running the CLI; using the CLI's usage");
                return cliSnapshot;
            }

            try
            {
                credentials = refreshed;
                return await FetchOAuthWithProfileAsync(credentials, cancellationToken).ConfigureAwait(false);
            }
            catch (ClaudeFetchException ex)
            {
                Logger.Information("Claude OAuth failed after the CLI refreshed the token ({Kind}); using the CLI's usage", ex.Kind);
                return cliSnapshot;
            }
        }

        return await FetchOAuthWithProfileAsync(credentials, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ClaudeUsageSnapshot> FetchOAuthWithProfileAsync(ClaudeCredentials credentials, CancellationToken cancellationToken)
    {
        var version = ClaudeCliRunner.ResolveBinary() is null ? null : await _cli.GetVersionAsync(cancellationToken).ConfigureAwait(false);
        var profileTask = _oauth.GetProfileAsync(credentials, cancellationToken);
        var snapshot = await _oauth.FetchUsageAsync(credentials, version, cancellationToken).ConfigureAwait(false);

        // Never hold quota hostage to the optional profile lookup.
        var completed = await Task.WhenAny(profileTask, Task.Delay(TimeSpan.FromSeconds(2), cancellationToken)).ConfigureAwait(false);
        var profile = completed == profileTask ? profileTask.Result : null;
        return snapshot with
        {
            Email = profile?.Email ?? _last?.Email,
            Organization = profile?.OrganizationName ?? _last?.Organization
        };
    }

    private async Task<ClaudeUsageSnapshot> FetchCliAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (_cliResult is { } recent && now - recent.At < CliMinInterval)
        {
            return recent.Snapshot;
        }

        if (now < _cliBlockedUntil)
        {
            throw new ClaudeFetchException(ClaudeFetchErrorKind.CliFailed, "Claude 命令行最近多次失败，稍后再自动重试。");
        }

        try
        {
            var snapshot = await _cli.FetchUsageAsync(cancellationToken).ConfigureAwait(false);
            _cliResult = (snapshot, DateTimeOffset.UtcNow);
            _cliFailures = 0;
            _cliBlockedUntil = DateTimeOffset.MinValue;
            return snapshot;
        }
        catch (ClaudeFetchException ex) when (ex.Kind is not ClaudeFetchErrorKind.QuotaUnavailable)
        {
            _cliFailures++;
            var backoff = TimeSpan.FromTicks(Math.Min(
                CliBackoffCap.Ticks,
                CliBackoffBase.Ticks * (1L << Math.Min(_cliFailures - 1, 10))));
            _cliBlockedUntil = DateTimeOffset.UtcNow + backoff;
            throw;
        }
    }

    private async Task<ClaudeUsageSnapshot> FetchWebAsync(CancellationToken cancellationToken)
    {
        var sessionKey = await LoadSessionKeyAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new ClaudeFetchException(
                ClaudeFetchErrorKind.NotConfigured,
                "尚未保存 claude.ai 会话，请在“设置 → claude.ai 会话”中粘贴 sessionKey。");
        return await _web.FetchUsageAsync(sessionKey, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ClaudeUsageSnapshot> EnrichSubscriptionAsync(ClaudeUsageSnapshot snapshot, CancellationToken cancellationToken)
    {
        // Plan dates are shown only for a claude.ai quota (see ClaudeReadingBuilder), so other sources skip the lookup.
        if (!_settings.ClaudeShowSubscriptionDates || snapshot.Source != ClaudeDataSource.Web
            || snapshot.Subscription is not null || snapshot.Email is not { Length: > 0 } email)
        {
            return snapshot;
        }

        if (_subscription is { } cached && cached.Email.Equals(email, StringComparison.OrdinalIgnoreCase)
            && DateTimeOffset.UtcNow - cached.At < SubscriptionTtl)
        {
            return snapshot with { Subscription = cached.Dates };
        }

        var sessionKey = await LoadSessionKeyAsync(cancellationToken).ConfigureAwait(false);
        if (sessionKey is null)
        {
            return snapshot;
        }

        var dates = await _web.FetchSubscriptionAsync(sessionKey, email, cancellationToken).ConfigureAwait(false);
        _subscription = (dates, email, DateTimeOffset.UtcNow);
        return snapshot with { Subscription = dates };
    }

    private async Task<ClaudeCostReport?> ScanCostSafeAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            var prices = await _prices.GetAsync([], cancellationToken).ConfigureAwait(false);
            var report = await _scanner.ScanAsync(now, cancellationToken, prices).ConfigureAwait(false);

            // A model without a price is probably new: look for a newer list now and price it in this same refresh.
            // The second scan only recomputes the report, as the transcripts were just read.
            var missing = report.UnpricedModels.Where(m => m.StartsWith("claude-", StringComparison.OrdinalIgnoreCase)).ToList();
            if (missing.Count > 0)
            {
                var newer = await _prices.GetAsync(missing, cancellationToken).ConfigureAwait(false);
                if (!ReferenceEquals(newer, prices))
                {
                    report = await _scanner.ScanAsync(now, cancellationToken, newer).ConfigureAwait(false);
                }
            }

            return report;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning(ex, "Claude local cost scan failed");
            return null;
        }
    }

    private async Task<(ClaudeAdminApiClient.AdminSnapshot? Snapshot, string? Error)> FetchAdminSafeAsync(CancellationToken cancellationToken)
    {
        string? key;
        try
        {
            key = (await _vault.LoadAsync(CredentialKeys.ClaudeAdminKey, cancellationToken).ConfigureAwait(false))?.Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning(ex, "Reading the saved Admin API key failed");
            key = null;
        }

        if (string.IsNullOrEmpty(key))
        {
            key = Environment.GetEnvironmentVariable("ANTHROPIC_ADMIN_KEY")?.Trim();
        }

        if (string.IsNullOrEmpty(key))
        {
            _adminResult = null;
            return (null, null);
        }

        var keyHash = key.GetHashCode(StringComparison.Ordinal).ToString("x8") + _settings.ClaudeWorkspaceSpendEnabled;
        if (_adminResult is { } cached && cached.KeyHash == keyHash && DateTimeOffset.UtcNow - cached.Snapshot.FetchedAt < AdminTtl)
        {
            return (cached.Snapshot, null);
        }

        try
        {
            var snapshot = await _admin.FetchAsync(key, _settings.ClaudeWorkspaceSpendEnabled, cancellationToken).ConfigureAwait(false);
            _adminResult = (snapshot, keyHash);
            return (snapshot, null);
        }
        catch (ClaudeFetchException ex)
        {
            return (_adminResult?.Snapshot, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning(ex, "Claude Admin API fetch failed");
            return (_adminResult?.Snapshot, ErrorText.Describe(ex));
        }
    }

    private async Task<string?> LoadSessionKeyAsync(CancellationToken cancellationToken)
    {
        try
        {
            return ClaudeWebClient.ExtractSessionKey(
                await _vault.LoadAsync(CredentialKeys.ClaudeWebSessionKey, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning(ex, "Reading the saved claude.ai session key failed");
            return null;
        }
    }

    // Async so that a vault failure lands in the task (logged by Forget) instead of the web fetch raising the event.
    private async Task SaveRotatedSessionKeyAsync(string key)
        => await _vault.SaveAsync(CredentialKeys.ClaudeWebSessionKey, key, CancellationToken.None).ConfigureAwait(false);

    public static ClaudeSourceMode ParseMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "oauth" => ClaudeSourceMode.OAuth,
        "web" => ClaudeSourceMode.Web,
        "cli" => ClaudeSourceMode.Cli,
        _ => ClaudeSourceMode.Auto
    };

    private void RestoreLastSnapshot()
    {
        if (_restored) return;
        _restored = true;
        try
        {
            if (!File.Exists(SnapshotCachePath)) return;
            var snapshot = JsonSerializer.Deserialize<ClaudeUsageSnapshot>(File.ReadAllText(SnapshotCachePath));
            if (snapshot is not null && DateTimeOffset.UtcNow - snapshot.FetchedAt < StaleLimit)
            {
                _last = snapshot;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException)
        {
            // A missing or outdated cache only means no stale fallback on first refresh.
        }
    }

    private void PersistLastSnapshot(ClaudeUsageSnapshot snapshot)
    {
        try
        {
            // Reset credits are saved too, for the minute in which a restart reuses this read. After that the read
            // is only a stale fallback, and stale data never shows them: they may have been spent since.
            AtomicFile.Write(SnapshotCachePath, stream => JsonSerializer.Serialize(stream, snapshot));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Logger.Debug(ex, "Saving the usage snapshot cache failed");
        }
    }
}
