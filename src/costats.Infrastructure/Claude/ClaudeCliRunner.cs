using System.Diagnostics;
using System.Text;

namespace costats.Infrastructure.Claude;

/// <summary>
/// Runs the Claude Code CLI non-interactively. With stdin closed, <c>claude /usage</c>
/// prints the usage panel as plain text and exits, so no pseudo-console is needed.
/// </summary>
public sealed class ClaudeCliRunner
{
    private const string ProbeFolderName = "costats-claude-probe";
    private static readonly TimeSpan UsageTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(15);

    // Disables Remote Control startup and user hooks for the probe process only;
    // the user's saved settings are untouched.
    private const string ProbeSettingsJson = """{"remoteControlAtStartup":false,"disableAllHooks":true}""";

    private static readonly SemaphoreSlim RunGate = new(1, 1);
    private string? _cachedVersion;
    private DateTimeOffset _versionCheckedAt = DateTimeOffset.MinValue;

    /// <summary>Locates the Claude Code executable (native installer, npm shim, or PATH).</summary>
    public static string? ResolveBinary()
    {
        var overridePath = Environment.GetEnvironmentVariable("CLAUDE_CLI_PATH");
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath.Trim()))
        {
            return overridePath.Trim();
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<string>
        {
            Path.Combine(home, ".local", "bin", "claude.exe"),
            Path.Combine(localAppData, "Programs", "claude", "claude.exe"),
            Path.Combine(home, ".claude", "local", "claude.exe"),
            Path.Combine(appData, "npm", "claude.cmd")
        };

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            candidates.Add(Path.Combine(dir, "claude.exe"));
            candidates.Add(Path.Combine(dir, "claude.cmd"));
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>Isolated working directory so the probe never runs inside a real project.</summary>
    public static string ProbeDirectory()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "costats",
            ProbeFolderName);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// Claude Code stores transcripts under <c>projects/&lt;cwd with every non-alphanumeric
    /// character replaced by '-'&gt;</c>.
    /// </summary>
    public static string ProjectSlug(string directory)
    {
        var builder = new StringBuilder(directory.Length);
        foreach (var ch in directory.TrimEnd('\\', '/'))
        {
            builder.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        }

        return builder.ToString();
    }

    public async Task<string?> GetVersionAsync(CancellationToken cancellationToken)
    {
        if (_cachedVersion is not null && DateTimeOffset.UtcNow - _versionCheckedAt < TimeSpan.FromHours(6))
        {
            return _cachedVersion;
        }

        var binary = ResolveBinary();
        if (binary is null) return null;

        try
        {
            var result = await RunAsync(binary, ["--version"], configDir: null, StatusTimeout, cancellationToken).ConfigureAwait(false);
            var version = result.StdOut.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            _cachedVersion = string.IsNullOrEmpty(version) ? null : version;
            _versionCheckedAt = DateTimeOffset.UtcNow;
            return _cachedVersion;
        }
        catch (ClaudeFetchException)
        {
            return null;
        }
    }

    /// <summary>Runs <c>claude /usage</c> and parses the panel.</summary>
    public async Task<ClaudeUsageSnapshot> FetchUsageAsync(string? configDir, CancellationToken cancellationToken)
    {
        var binary = ResolveBinary()
            ?? throw new ClaudeFetchException(ClaudeFetchErrorKind.CliMissing, "Claude Code CLI not found. Install it or set CLAUDE_CLI_PATH.");

        var probeDir = ProbeDirectory();
        var settingsPath = Path.Combine(probeDir, "probe-settings.json");
        await File.WriteAllTextAsync(settingsPath, ProbeSettingsJson, cancellationToken).ConfigureAwait(false);

        try
        {
            var result = await RunAsync(
                binary,
                ["--strict-mcp-config", "--settings", settingsPath, "/usage"],
                configDir,
                UsageTimeout,
                cancellationToken).ConfigureAwait(false);

            var output = result.StdOut.Length > 0 ? result.StdOut : result.StdErr;
            if (string.IsNullOrWhiteSpace(output))
            {
                throw new ClaudeFetchException(ClaudeFetchErrorKind.CliFailed, $"`claude /usage` produced no output (exit code {result.ExitCode}).");
            }

            var snapshot = ClaudeCliUsageParser.Parse(output, DateTimeOffset.UtcNow);
            var identity = await FetchIdentityAsync(binary, configDir, cancellationToken).ConfigureAwait(false);
            return snapshot with { Email = identity.Email, Organization = identity.Organization, Plan = identity.Plan };
        }
        finally
        {
            CleanupProbeTranscripts(configDir, probeDir);
        }
    }

    private async Task<(string? Email, string? Organization, string? Plan)> FetchIdentityAsync(
        string binary, string? configDir, CancellationToken cancellationToken)
    {
        try
        {
            var result = await RunAsync(binary, ["auth", "status", "--json"], configDir, StatusTimeout, cancellationToken)
                .ConfigureAwait(false);
            return ClaudeCliUsageParser.ParseAuthStatus(result.StdOut);
        }
        catch (ClaudeFetchException)
        {
            return default;
        }
    }

    /// <summary>
    /// Removes the transcript directory Claude Code creates for the dedicated probe folder,
    /// so background polling never clutters project history (or the local cost scan).
    /// Only the exact probe slug is ever deleted.
    /// </summary>
    public static void CleanupProbeTranscripts(string? configDir, string probeDir)
    {
        var slug = ProjectSlug(Path.GetFullPath(probeDir));
        if (!slug.EndsWith(ProbeFolderName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var projects = Path.Combine(ClaudeConfigPaths.ResolveConfigDir(configDir), "projects");
        try
        {
            if (!Directory.Exists(projects)) return;
            foreach (var dir in Directory.EnumerateDirectories(projects))
            {
                if (Path.GetFileName(dir).Equals(slug, StringComparison.OrdinalIgnoreCase))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
        }
        catch (IOException)
        {
            // Best effort; the next probe retries.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed record RunResult(int ExitCode, string StdOut, string StdErr);

    private static async Task<RunResult> RunAsync(
        string binary,
        IReadOnlyList<string> arguments,
        string? configDir,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        await RunGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var startInfo = new ProcessStartInfo
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = ProbeDirectory()
            };

            if (binary.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || binary.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            {
                // npm shims need cmd.exe; arguments here never contain cmd metacharacters.
                startInfo.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
                var quoted = string.Join(' ', arguments.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
                startInfo.Arguments = $"/d /s /c \"\"{binary}\" {quoted}\"";
            }
            else
            {
                startInfo.FileName = binary;
                foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
            }

            if (!string.IsNullOrWhiteSpace(configDir))
            {
                startInfo.Environment["CLAUDE_CONFIG_DIR"] = configDir;
            }

            using var process = new Process { StartInfo = startInfo };
            try
            {
                process.Start();
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                throw new ClaudeFetchException(ClaudeFetchErrorKind.CliMissing, $"Could not start Claude Code CLI: {ex.Message}", ex);
            }

            process.StandardInput.Close();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                return new RunResult(process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                cancellationToken.ThrowIfCancellationRequested();
                throw new ClaudeFetchException(ClaudeFetchErrorKind.CliFailed, $"Claude CLI timed out after {timeout.TotalSeconds:0}s.");
            }
        }
        finally
        {
            RunGate.Release();
        }
    }
}
