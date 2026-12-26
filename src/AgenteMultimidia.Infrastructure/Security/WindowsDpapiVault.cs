using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace AgenteMultimidia.Infrastructure.Security;

/// <summary>
/// Guarda cada segredo em um arquivo cifrado com DPAPI, legível apenas pela mesma conta do Windows.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsDpapiVault(string directory) : ISecretVault
{
    public string DisplayName => "proteção de dados do Windows (DPAPI)";

    public string? Read(string key)
    {
        string path = GetPath(key);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(path), GetEntropy(key), DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            throw new SecretVaultException($"Não foi possível ler {key} da {DisplayName}.", ex);
        }
    }

    public void Write(string key, string value)
    {
        string path = GetPath(key);
        string temporary = $"{path}.tmp";
        try
        {
            Directory.CreateDirectory(directory);
            byte[] cipher = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), GetEntropy(key), DataProtectionScope.CurrentUser);
            File.WriteAllBytes(temporary, cipher);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            throw new SecretVaultException($"Não foi possível gravar {key} na {DisplayName}.", ex);
        }
    }

    public void Delete(string key)
    {
        try
        {
            File.Delete(GetPath(key));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SecretVaultException($"Não foi possível apagar {key} da {DisplayName}.", ex);
        }
    }

    private string GetPath(string key) => Path.Combine(directory, $"{key}.secret");

    private static byte[] GetEntropy(string key) => Encoding.UTF8.GetBytes($"LyricMind:{key}");
}
