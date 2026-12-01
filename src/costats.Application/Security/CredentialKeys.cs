namespace costats.Application.Security;

public static class CredentialKeys
{
    public const string CopilotToken = "copilot.token";

    /// <summary>claude.ai <c>sessionKey</c> cookie for the Web usage source.</summary>
    public const string ClaudeWebSessionKey = "claude.web.sessionKey";

    /// <summary>Anthropic Admin API key (<c>sk-ant-admin…</c>) for organization spend.</summary>
    public const string ClaudeAdminKey = "claude.admin.key";
}
