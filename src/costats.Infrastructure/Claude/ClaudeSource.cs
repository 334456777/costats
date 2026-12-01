using System.Text.Json;
using costats.Application.Pulse;
using costats.Application.Security;
using costats.Application.Settings;
using costats.Core.Pulse;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace costats.Infrastructure.Claude;

/// <summary>A Claude account to track: the default login or a multicc profile directory.</summary>
public sealed record ClaudeAccount(string ProviderId, string DisplayName, string? ConfigDir)
{
    public static ClaudeAccount Default { get; } = new("claude", "Claude", null);
}

/// <summary>
/// Claude provider. Quota comes from the selected live source
/// (Auto: OAuth → CLI → Web); local transcripts supply token/cost history; an optional
/// Admin API key adds organization spend; status.claude.com adds incident state.
/// When every live source fails, the last good quota stays visible and is marked stale.
/// </summary>
public sealed class ClaudeSource : ISignalSource
{
    private static readonly TimeSpan CliMinInterval = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan CliBackoffBase = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CliBackoffCap = TimeSpan.FromHours(1);
    private static readonly TimeSpan StaleLimit = TimeSpan.FromHours(24);
    private static readonly TimeSpan AdminTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SubscriptionTtl = TimeSpan.FromHours(1);

    private readonly ClaudeAccount _account;
    private readonly AppSettings _settings;
    private readonly ICredentialVault _vault;
    private readonly ClaudeStatusPageClient _statusPage;
    private readonly ILogger _logger;
    private readonly ClaudeOAuthClient _oauth = new();
    private readonly ClaudeWebClient _web = new();
    private readonly ClaudeCliRunner _cli = new();
    private readonly ClaudeAdminApiClient _admin = new();
    private readonly ClaudeCostScanner _scanner;
    private readonly string _snapshotCachePath;

    private ClaudeUsageSnapshot? _last;
    private (ClaudeUsageSnapshot Snapshot, DateTimeOffset At)? _cliResult;
    private DateTimeOffset _cliBlockedUntil = DateTimeOffset.MinValue;
    private int _cliFailures;
    private (ClaudeAdminApiClient.AdminSnapshot Snapshot, string KeyHash)? _adminResult;
    private (ClaudeSubscriptionDates? Dates, string Email, DateTimeOffset At)? _subscription;
    private bool _restored;

    public ClaudeSource(
        ClaudeAccount account,
        AppSettings settings,
        ICredentialVault vault,
        ClaudeStatusPageClient statusPage,
        ILogger? logger = null)
    {
        _account = account;
        _settings = settings;
        _vault = vault;
        _statusPage = statusPage;
        _logger = logger ?? NullLogger.Instance;
        _scanner = new ClaudeCostScanner(
            () => ClaudeConfigPaths.ProjectRoots(account.ConfigDir),
            ClaudeCostScanner.DefaultCachePath(account.ProviderId));
        _snapshotCachePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "costats", "cache",
            $"claude-usage-{string.Concat(account.ProviderId.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_'))}.json");
        _web.SessionKeyRotated += key => _ = SaveRotatedSessionKeyAsync(key);
    }

    public ProviderProfile Profile => new(_account.ProviderId, _account.DisplayName, "#FF7A00");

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

        await Task.WhenAll(quotaTask, costTask, adminTask, healthTask).ConfigureAwait(false);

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
        return ClaudeReadingBuilder.Build(new ClaudeReadingBuilder.Inputs(
            _account.ProviderId,
            _account.DisplayName,
            snapshot,
            stale,
            error,
            costTask.Result,
            admin,
            adminError,
            healthTask.Result,
            _settings,
            now));
    }

    private async Task<(ClaudeUsageSnapshot? Snapshot, string? Error)> FetchQuotaSafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await FetchQuotaAsync(ParseMode(_settings.ClaudeUsageSource), cancellationToken).ConfigureAwait(false), null);
        }
        catch (ClaudeFetchException ex)
        {
            _logger.LogInformation("Claude quota unavailable for {Provider} ({Kind}): {Message}", _account.ProviderId, ex.Kind, ex.Message);
            return (null, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Claude quota fetch failed for {Provider}", _account.ProviderId);
            return (null, $"Claude usage error: {ex.Message}");
        }
    }

    private async Task<ClaudeUsageSnapshot> FetchQuotaAsync(ClaudeSourceMode mode, CancellationToken cancellationToken)
    {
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
            ?? new ClaudeFetchException(ClaudeFetchErrorKind.NotConfigured, "No Claude login found. Run `claude` to sign in.");
    }

    private async Task<ClaudeUsageSnapshot> FetchOAuthAsync(bool allowCliRefresh, CancellationToken cancellationToken)
    {
        var configDir = ClaudeConfigPaths.ResolveConfigDir(_account.ConfigDir);
        var credentials = ClaudeConfigPaths.LoadCredentials(configDir)
            ?? throw new ClaudeFetchException(
                ClaudeFetchErrorKind.NotConfigured,
                $"No Claude Code login found in {ClaudeConfigPaths.CredentialsPath(configDir)}. Run `claude` to sign in.");

        if (credentials.IsExpired(DateTimeOffset.UtcNow))
        {
            if (!allowCliRefresh || ClaudeCliRunner.ResolveBinary() is null)
            {
                throw new ClaudeFetchException(ClaudeFetchErrorKind.Unauthorized, "Claude OAuth token expired. Run `claude` once to refresh it.");
            }

            // Delegated refresh: Claude Code renews its own token whenever it calls the API, and
            // `/usage` does exactly that. Costats never rewrites Claude Code's credential file.
            var cliSnapshot = await FetchCliAsync(cancellationToken).ConfigureAwait(false);
            var refreshed = ClaudeConfigPaths.LoadCredentials(configDir);
            if (refreshed is null || refreshed.IsExpired(DateTimeOffset.UtcNow))
            {
                return cliSnapshot;
            }

            try
            {
                credentials = refreshed;
                return await FetchOAuthWithProfileAsync(credentials, cancellationToken).ConfigureAwait(false);
            }
            catch (ClaudeFetchException)
            {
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
            throw new ClaudeFetchException(ClaudeFetchErrorKind.CliFailed, "Claude CLI probe is backing off after recent failures.");
        }

        try
        {
            var snapshot = await _cli.FetchUsageAsync(_account.ConfigDir, cancellationToken).ConfigureAwait(false);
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
                "No claude.ai session cookie saved. Paste your sessionKey in Settings → Claude.");
        return await _web.FetchUsageAsync(sessionKey, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ClaudeUsageSnapshot> EnrichSubscriptionAsync(ClaudeUsageSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (!_settings.ClaudeShowSubscriptionDates || snapshot.Subscription is not null || snapshot.Email is not { Length: > 0 } email)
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
            return await _scanner.ScanAsync(now, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Claude local cost scan failed for {Provider}", _account.ProviderId);
            return null;
        }
    }

    private async Task<(ClaudeAdminApiClient.AdminSnapshot? Snapshot, string? Error)> FetchAdminSafeAsync(CancellationToken cancellationToken)
    {
        // Organization spend belongs to the default account only.
        if (_account.ConfigDir is not null)
        {
            return (null, null);
        }

        string? key;
        try
        {
            key = (await _vault.LoadAsync(CredentialKeys.ClaudeAdminKey, cancellationToken).ConfigureAwait(false))?.Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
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
            return null;
        }
    }

    private async Task SaveRotatedSessionKeyAsync(string key)
    {
        try
        {
            await _vault.SaveAsync(CredentialKeys.ClaudeWebSessionKey, key, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not persist rotated claude.ai session key");
        }
    }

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
            if (!File.Exists(_snapshotCachePath)) return;
            var snapshot = JsonSerializer.Deserialize<ClaudeUsageSnapshot>(File.ReadAllText(_snapshotCachePath));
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
            Directory.CreateDirectory(Path.GetDirectoryName(_snapshotCachePath)!);
            // Saved resets are live-only: never restore an inventory that may already be spent.
            File.WriteAllText(_snapshotCachePath, JsonSerializer.Serialize(snapshot with { ResetCredits = null }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }
    }
}
