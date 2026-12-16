using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using NarravoStudio.Application;
using NarravoStudio.Domain;

namespace NarravoStudio.Infrastructure;

[SupportedOSPlatform("windows")]
public sealed class WindowsSecrets(string data) : ISecretStore
{
    public async Task<Credential?> ReadAsync(string provider, string profile, CancellationToken ct)
    {
        var path = PathFor(provider, profile);
        if (!File.Exists(path)) return null;
        try
        {
            var protectedBytes = await File.ReadAllBytesAsync(path, ct);
            var bytes = ProtectedData.Unprotect(protectedBytes, Binding(provider, profile), DataProtectionScope.CurrentUser);
            try { return new Credential(Encoding.UTF8.GetString(bytes), File.GetLastWriteTimeUtc(path)); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (CryptographicException)
        {
            throw new StudioException(Failure.CredentialsMissing, "The credential cannot be unlocked for this Windows user. Replace it in Settings.");
        }
    }

    public async Task SaveAsync(string provider, string profile, string? value, CancellationToken ct)
    {
        var path = PathFor(provider, profile);
        if (string.IsNullOrWhiteSpace(value)) { File.Delete(path); return; }
        if (value.Length > 1024 || value.Any(char.IsWhiteSpace))
            throw new StudioException(Failure.InvalidInput, "The credential contains invalid characters.");
        var bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            await Artifacts.WriteBytesAsync(path, ProtectedData.Protect(bytes, Binding(provider, profile), DataProtectionScope.CurrentUser), ct);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    static byte[] Binding(string provider, string profile) => Encoding.UTF8.GetBytes($"NarravoStudio.v1:{provider}:{profile}");
    string PathFor(string provider, string profile) => Artifacts.Under(data, $"secrets/{Artifacts.Key(new { provider, profile })}.dpapi");
}


