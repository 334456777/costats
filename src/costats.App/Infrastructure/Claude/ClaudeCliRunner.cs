using System.ComponentModel;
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

    // Disables Remote Control startup and user hooks for the probe process only;
    // the user's saved settings are untouched.
    private const string ProbeSettingsJson = """{"remoteControlAtStartup":false,"disableAllHooks":true}""";

    private static readonly TimeSpan UsageTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan VersionTtl = TimeSpan.FromHours(6);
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
    private static string ProbeDirectory()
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
        if (_cachedVersion is not null && DateTimeOffset.UtcNow - _versionCheckedAt < VersionTtl)
        {
            return _cachedVersion;
        }

        var binary = ResolveBinary();
        if (binary is null) return null;

        try
        {
            var result = await RunAsync(binary, ["--version"], StatusTimeout, cancellationToken).ConfigureAwait(false);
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
    public async Task<ClaudeUsageSnapshot> FetchUsageAsync(CancellationToken cancellationToken)
    {
        var binary = ResolveBinary()
            ?? throw new ClaudeFetchException(ClaudeFetchErrorKind.CliMissing, "未找到 Claude Code 命令行。请先安装，或设置环境变量 CLAUDE_CLI_PATH。");

        var probeDir = ProbeDirectory();
        var settingsPath = Path.Combine(probeDir, "probe-settings.json");
        await File.WriteAllTextAsync(settingsPath, ProbeSettingsJson, cancellationToken).ConfigureAwait(false);

        try
        {
            var result = await RunAsync(
                binary,
                ["--strict-mcp-config", "--settings", settingsPath, "/usage"],
                UsageTimeout,
                cancellationToken).ConfigureAwait(false);

            var output = result.StdOut.Length > 0 ? result.StdOut : result.StdErr;
            if (string.IsNullOrWhiteSpace(output))
            {
                throw new ClaudeFetchException(ClaudeFetchErrorKind.CliFailed, $"claude /usage 没有任何输出（退出码 {result.ExitCode}）。");
            }

            var snapshot = ClaudeCliUsageParser.Parse(output, DateTimeOffset.UtcNow);
            var identity = await FetchIdentityAsync(binary, cancellationToken).ConfigureAwait(false);
            return snapshot with { Email = identity.Email, Organization = identity.Organization, Plan = identity.Plan };
        }
        finally
        {
            CleanupProbeTranscripts(probeDir);
        }
    }

    private async Task<(string? Email, string? Organization, string? Plan)> FetchIdentityAsync(
        string binary, CancellationToken cancellationToken)
    {
        try
        {
            var result = await RunAsync(binary, ["auth", "status", "--json"], StatusTimeout, cancellationToken)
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
    private static void CleanupProbeTranscripts(string probeDir)
    {
        var slug = ProjectSlug(Path.GetFullPath(probeDir));
        if (!slug.EndsWith(ProbeFolderName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var projects = Path.Combine(ClaudeConfigPaths.ResolveConfigDir(), "projects");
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort; the next probe retries.
        }
    }

    private sealed record RunResult(int ExitCode, string StdOut, string StdErr);

    private static async Task<RunResult> RunAsync(
        string binary,
        IReadOnlyList<string> arguments,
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

            using var process = new Process { StartInfo = startInfo };
            try
            {
                process.Start();
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                throw new ClaudeFetchException(ClaudeFetchErrorKind.CliMissing, "无法启动 Claude Code 命令行，请检查它是否安装完整。", ex);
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
                throw new ClaudeFetchException(ClaudeFetchErrorKind.CliFailed, $"Claude 命令行 {timeout.TotalSeconds:0} 秒内没有完成，已中止。");
            }
        }
        finally
        {
            RunGate.Release();
        }
    }
}
