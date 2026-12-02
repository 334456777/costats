namespace costats.Application.Security;

/// <summary>Names of the secrets <c>CredentialVault</c> keeps in Windows Credential Manager.</summary>
public static class CredentialKeys
{
    /// <summary>claude.ai <c>sessionKey</c> cookie for the Web usage source.</summary>
    public const string ClaudeWebSessionKey = "claude.web.sessionKey";

    /// <summary>Anthropic Admin API key (<c>sk-ant-admin…</c>) for organization spend.</summary>
    public const string ClaudeAdminKey = "claude.admin.key";
}
