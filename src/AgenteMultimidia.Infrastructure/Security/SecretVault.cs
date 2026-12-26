namespace AgenteMultimidia.Infrastructure.Security;

/// <summary>
/// Cofre de segredos do sistema operacional. As chamadas podem bloquear (o macOS pode pedir autorização ao usuário).
/// </summary>
public interface ISecretVault
{
    /// <summary>Nome exibido ao usuário (ex.: "Keychain do macOS").</summary>
    string DisplayName { get; }

    /// <summary>Devolve <c>null</c> se o segredo não existir; lança <see cref="SecretVaultException"/> se não puder ser lido.</summary>
    string? Read(string key);

    void Write(string key, string value);

    void Delete(string key);
}

public sealed class SecretVaultException(string message, Exception? inner = null) : Exception(message, inner);

public static class SecretVault
{
    /// <summary>
    /// Com o valor <c>file</c>, mantém os segredos no settings.json. Útil em desenvolvimento, porque o macOS
    /// volta a pedir autorização do Keychain a cada nova compilação sem assinatura fixa.
    /// </summary>
    public const string ModeVariable = "LYRICMIND_SECRET_STORE";

    /// <summary>
    /// Devolve o cofre deste sistema ou <c>null</c> quando não há um disponível.
    /// </summary>
    public static ISecretVault? CreateForCurrentSystem(string dataDirectory)
    {
        if (string.Equals(Environment.GetEnvironmentVariable(ModeVariable), "file", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (OperatingSystem.IsMacOS())
        {
            return new MacKeychainVault();
        }

        return OperatingSystem.IsWindows() ? new WindowsDpapiVault(dataDirectory) : null;
    }
}
