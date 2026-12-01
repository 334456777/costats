using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace costats.Infrastructure.Claude;

/// <summary>Claude Code OAuth credentials read from <c>.credentials.json</c>.</summary>
public sealed record ClaudeCredentials(
    string AccessToken,
    string? RefreshToken,
    DateTimeOffset? ExpiresAt,
    IReadOnlyList<string> Scopes,
    string? SubscriptionType,
    string? RateLimitTier)
{
    public bool IsExpired(DateTimeOffset now) => ExpiresAt is { } expires && now >= expires;

    /// <summary>The usage endpoint requires <c>user:profile</c>; inference-only tokens cannot read it.</summary>
    public bool HasProfileScope => Scopes.Count == 0 || Scopes.Contains("user:profile", StringComparer.Ordinal);

    /// <summary>Short, non-reversible identifier used to key caches and rate-limit gates.</summary>
    public string Fingerprint => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AccessToken)), 0, 8);
}

public static class ClaudeConfigPaths
{
    /// <summary>
    /// The Claude Code config directory for an account: an explicit profile directory,
    /// else <c>CLAUDE_CONFIG_DIR</c> (one literal path), else <c>~/.claude</c>.
    /// </summary>
    public static string ResolveConfigDir(string? profileConfigDir)
    {
        if (!string.IsNullOrWhiteSpace(profileConfigDir))
        {
            return profileConfigDir.Trim();
        }

        var env = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return env.Trim();
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
    }

    /// <summary>
    /// Project-history roots for local cost scanning. A profile directory scans only its own
    /// history; the default account also includes the XDG location, Claude Desktop's embedded
    /// Code/Cowork session stores and claude-swap backup profiles. Duplicates (including
    /// symlinked aliases) are removed.
    /// </summary>
    public static IReadOnlyList<string> ProjectRoots(string? profileConfigDir)
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(profileConfigDir))
        {
            roots.Add(Path.Combine(profileConfigDir.Trim(), "projects"));
            return Dedupe(roots);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var env = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            roots.Add(Path.Combine(env.Trim(), "projects"));
        }

        roots.Add(Path.Combine(home, ".config", "claude", "projects"));
        roots.Add(Path.Combine(home, ".claude", "projects"));

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        foreach (var store in new[] { "local-agent-mode-sessions", "claude-code-sessions" })
        {
            roots.AddRange(FindEmbeddedProjectRoots(Path.Combine(appData, "Claude", store), maxDepth: 5));
        }

        var swapSessions = Path.Combine(home, ".claude-swap-backup", "sessions");
        if (Directory.Exists(swapSessions))
        {
            foreach (var slot in SafeEnumerateDirectories(swapSessions))
            {
                var name = Path.GetFileName(slot);
                var dash = name.IndexOf('-');
                var slotNumber = dash > 0 ? name[..dash] : name;
                if (int.TryParse(slotNumber, out var n) && n > 0)
                {
                    roots.Add(Path.Combine(slot, "projects"));
                }
            }
        }

        return Dedupe(roots);
    }

    public static string CredentialsPath(string configDir) => Path.Combine(configDir, ".credentials.json");

    /// <summary>
    /// Reads OAuth credentials. Returns null when the file is absent. Throws
    /// <see cref="ClaudeFetchException"/> when the file only holds MCP OAuth state.
    /// </summary>
    public static ClaudeCredentials? LoadCredentials(string configDir)
    {
        var path = CredentialsPath(configDir);
        if (!File.Exists(path))
        {
            return null;
        }

        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        return ParseCredentials(json);
    }

    public static ClaudeCredentials? ParseCredentials(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new ClaudeFetchException(ClaudeFetchErrorKind.NotConfigured, "Claude credentials file is not valid JSON. Run `claude` to sign in again.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (!root.TryGetProperty("claudeAiOauth", out var oauth) || oauth.ValueKind != JsonValueKind.Object)
            {
                if (root.TryGetProperty("mcpOAuth", out _))
                {
                    throw new ClaudeFetchException(
                        ClaudeFetchErrorKind.NotConfigured,
                        "Claude credentials only contain MCP server OAuth state (no Claude login). Run `claude` and sign in, or switch the usage source to CLI/Web.");
                }

                return null;
            }

            var accessToken = Str(oauth, "accessToken");
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return null;
            }

            DateTimeOffset? expiresAt = null;
            if (oauth.TryGetProperty("expiresAt", out var exp) && exp.ValueKind == JsonValueKind.Number && exp.TryGetInt64(out var ms))
            {
                // Out-of-range expiry values are ignored rather than crashing the refresh.
                if (ms is > 0 and < 253_402_300_799_999)
                {
                    expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(ms);
                }
            }

            var scopes = new List<string>();
            if (oauth.TryGetProperty("scopes", out var scopeArray) && scopeArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var scope in scopeArray.EnumerateArray())
                {
                    if (scope.ValueKind == JsonValueKind.String && scope.GetString() is { Length: > 0 } s)
                    {
                        scopes.Add(s);
                    }
                }
            }

            return new ClaudeCredentials(
                accessToken.Trim(),
                Str(oauth, "refreshToken"),
                expiresAt,
                scopes,
                Str(oauth, "subscriptionType"),
                Str(oauth, "rateLimitTier"));
        }
    }

    private static string? Str(JsonElement element, string key)
        => element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static IEnumerable<string> FindEmbeddedProjectRoots(string baseDir, int maxDepth)
    {
        if (!Directory.Exists(baseDir))
        {
            yield break;
        }

        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((baseDir, 0));
        while (stack.Count > 0)
        {
            var (dir, depth) = stack.Pop();
            var candidate = Path.Combine(dir, ".claude", "projects");
            if (Directory.Exists(candidate))
            {
                yield return candidate;
                continue;
            }

            if (depth >= maxDepth)
            {
                continue;
            }

            foreach (var child in SafeEnumerateDirectories(dir))
            {
                var name = Path.GetFileName(child);
                if (name is "node_modules" or ".git" or "outputs")
                {
                    continue;
                }

                stack.Push((child, depth + 1));
            }
        }
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string dir)
    {
        try
        {
            return Directory.EnumerateDirectories(dir).ToList();
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static IReadOnlyList<string> Dedupe(List<string> roots)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var root in roots)
        {
            string resolved;
            try
            {
                var info = new DirectoryInfo(root);
                resolved = info.Exists && info.LinkTarget is not null
                    ? info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? info.FullName
                    : info.FullName;
            }
            catch (IOException)
            {
                resolved = Path.GetFullPath(root);
            }

            resolved = resolved.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (seen.Add(resolved))
            {
                result.Add(resolved);
            }
        }

        return result;
    }
}
