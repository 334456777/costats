using System.Net;
using AdysTech.CredentialManager;

namespace costats.Infrastructure.Security;

/// <summary>Secrets in Windows Credential Manager, under <c>costats:&lt;key&gt;</c> targets.</summary>
public sealed class CredentialVault
{
    private const string TargetPrefix = "costats:";
    private const string Username = "costats";

    public Task SaveAsync(string key, string secret, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var target = BuildTarget(key);
        var credential = new NetworkCredential(Username, secret);
        CredentialManager.SaveCredentials(target, credential, CredentialType.Generic);
        return Task.CompletedTask;
    }

    public Task<string?> LoadAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var target = BuildTarget(key);
        var credential = CredentialManager.GetCredentials(target);
        return Task.FromResult(credential?.Password);
    }

    private static string BuildTarget(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Key is required.", nameof(key));
        }

        return $"{TargetPrefix}{key.Trim()}";
    }
}
