using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Infrastructure.Security;

namespace AgenteMultimidia.Infrastructure.Persistence;

/// <summary>
/// Armazena configurações locais do aplicativo em `%AppData%/LyricMind/settings.json` com:
/// - Escrita atômica via arquivo temporário + `File.Move(..., overwrite: true)` (evita truncamento/corrupção).
/// - Serialização concorrente protegida por `SemaphoreSlim`.
/// - Permissões restritas ao usuário (`0700` no diretório e `0600` no arquivo em sistemas Unix/macOS).
/// - Migração transparente de leitura a partir do caminho legado `%AppData%/AgenteMultimidia/settings.json`.
/// - Token e chaves de API no cofre do sistema (<see cref="ISecretVault"/>) quando disponível; o JSON guarda só os nomes.
/// </summary>
public sealed class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private const string VaultMarker = "secretsInVault";

    private static readonly SecretField[] SecretFields =
    [
        new("HolyricsToken", "holyricsToken", s => s.HolyricsToken ?? string.Empty, (s, v) => s.HolyricsToken = v),
        new("GroqApiKey", "groqApiKey", s => s.GroqApiKey ?? string.Empty, (s, v) => s.GroqApiKey = v),
        new("DeepgramApiKey", "deepgramApiKey", s => s.DeepgramApiKey ?? string.Empty, (s, v) => s.DeepgramApiKey = v)
    ];

    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private readonly ISecretVault? _vault;

    // Valores confirmados no cofre nesta sessão: evita novas leituras (e pedidos de autorização) a cada gravação.
    private readonly Dictionary<string, string> _vaultValues = new(StringComparer.Ordinal);

    // Segredos que existem no cofre mas não puderam ser lidos: nunca são apagados por uma gravação com campo vazio.
    private readonly HashSet<string> _unreadableSecrets = new(StringComparer.Ordinal);
    private readonly string _filePath;
    private readonly string? _legacyFallbackPath;

    /// <param name="vault">Cofre de segredos. Com <c>filePath</c> informado e sem cofre, os segredos ficam no próprio JSON.</param>
    public JsonSettingsStore(string? filePath = null, string? legacyFallbackPath = null, ISecretVault? vault = null)
    {
        _vault = vault;
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            _filePath = Path.GetFullPath(filePath);
            _legacyFallbackPath = string.IsNullOrWhiteSpace(legacyFallbackPath)
                ? null
                : Path.GetFullPath(legacyFallbackPath);
            return;
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        _filePath = Path.Combine(appData, "LyricMind", "settings.json");
        _legacyFallbackPath = Path.Combine(appData, "AgenteMultimidia", "settings.json");
        _vault ??= SecretVault.CreateForCurrentSystem(Path.GetDirectoryName(_filePath)!);
    }

    public string FilePath => _filePath;

    /// <summary>
    /// Problema a mostrar ao usuário (arquivo corrompido ou cofre indisponível); <c>null</c> se tudo correu bem.
    /// </summary>
    public string? LastWarning { get; private set; }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await LoadUnsafeAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SaveUnsafeAsync(settings, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task<AppSettings> UpdateAsync(Action<AppSettings> change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);

        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            AppSettings settings = await LoadUnsafeAsync(cancellationToken).ConfigureAwait(false);
            change(settings);
            await SaveUnsafeAsync(settings, cancellationToken).ConfigureAwait(false);
            return settings;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private async Task<AppSettings> LoadUnsafeAsync(CancellationToken cancellationToken)
    {
        LastWarning = null;
        string? pathToRead = File.Exists(_filePath)
            ? _filePath
            : _legacyFallbackPath is not null && File.Exists(_legacyFallbackPath) ? _legacyFallbackPath : null;
        if (pathToRead is null)
        {
            return new AppSettings();
        }

        AppSettings settings;
        HashSet<string> inVault;
        try
        {
            JsonNode? json = JsonNode.Parse(await File.ReadAllTextAsync(pathToRead, cancellationToken).ConfigureAwait(false));
            settings = json.Deserialize<AppSettings>(SerializerOptions) ?? new AppSettings();
            inVault = [.. json?[VaultMarker].Deserialize<string[]>(SerializerOptions) ?? []];
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            string backup = $"{pathToRead}.corrompido-{DateTime.UtcNow:yyyyMMddHHmmss}";
            File.Move(pathToRead, backup, overwrite: true);
            LastWarning = $"O arquivo de configurações estava corrompido e foi guardado como {Path.GetFileName(backup)}. "
                + "Os padrões foram restaurados: confira a conexão com o Holyrics e salve de novo.";

            // Os nomes guardados no arquivo se perderam: procura todos os segredos conhecidos no cofre.
            settings = new AppSettings();
            inVault = [.. SecretFields.Select(f => f.Name)];
        }

        if (_vault is null)
        {
            if (inVault.Count > 0 && LastWarning is null)
            {
                LastWarning = "O token salvo está no cofre do sistema, que não está disponível agora. Informe o token novamente.";
                _unreadableSecrets.UnionWith(inVault);
            }

            return settings;
        }

        foreach (SecretField field in SecretFields.Where(f => inVault.Contains(f.Name) && f.Get(settings).Length == 0))
        {
            field.Set(settings, await ReadSecretAsync(field.Name).ConfigureAwait(false) ?? string.Empty);
        }

        // Recuperado de um arquivo corrompido: regrava já, senão a próxima gravação partiria de um token vazio e o apagaria do cofre.
        if (!File.Exists(pathToRead))
        {
            await SaveUnsafeAsync(settings, cancellationToken).ConfigureAwait(false);
            return settings;
        }

        // Migração: segredos ainda em texto puro vão para o cofre e só então saem do arquivo lido.
        if (SecretFields.Any(f => !inVault.Contains(f.Name) && f.Get(settings).Length > 0))
        {
            await SaveUnsafeAsync(settings, cancellationToken).ConfigureAwait(false);
            await RemoveMigratedSecretsFromLegacyFileAsync(cancellationToken).ConfigureAwait(false);
        }

        return settings;
    }

    /// <summary>
    /// Apaga do arquivo da versão antiga as cópias em texto puro dos segredos já confirmados no cofre.
    /// </summary>
    private async Task RemoveMigratedSecretsFromLegacyFileAsync(CancellationToken cancellationToken)
    {
        if (_legacyFallbackPath is null || !File.Exists(_legacyFallbackPath))
        {
            return;
        }

        try
        {
            if (JsonNode.Parse(await File.ReadAllTextAsync(_legacyFallbackPath, cancellationToken).ConfigureAwait(false)) is not JsonObject json)
            {
                return;
            }

            bool changed = false;
            foreach (SecretField field in SecretFields)
            {
                if (_vaultValues.TryGetValue(field.Name, out string? stored)
                    && json[field.JsonName] is JsonValue current
                    && current.TryGetValue(out string? plain)
                    && plain == stored)
                {
                    json[field.JsonName] = string.Empty;
                    changed = true;
                }
            }

            if (changed)
            {
                await WriteAtomicallyAsync(
                    _legacyFallbackPath,
                    stream => JsonSerializer.SerializeAsync(stream, json, SerializerOptions, cancellationToken)).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            LastWarning = $"O token foi para o cofre, mas uma cópia antiga pode continuar em {_legacyFallbackPath}.";
        }
    }

    private async Task<string?> ReadSecretAsync(string name)
    {
        if (_vaultValues.TryGetValue(name, out string? known))
        {
            return known;
        }

        if (_unreadableSecrets.Contains(name))
        {
            return null;
        }

        try
        {
            // Fora da thread de interface: o macOS pode abrir um pedido de autorização e esperar a resposta.
            string? value = await Task.Run(() => _vault!.Read(name)).ConfigureAwait(false);
            if (value is not null)
            {
                _vaultValues[name] = value;
            }

            return value;
        }
        catch (SecretVaultException ex)
        {
            _unreadableSecrets.Add(name);
            LastWarning = $"{ex.Message} Informe o token novamente em Setup ou reabra o app e autorize o acesso.";
            return null;
        }
    }

    private async Task SaveUnsafeAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        string? directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            EnsureRestrictiveDirectory(directory);
        }

        if (_vault is not null)
        {
            foreach (SecretField field in SecretFields)
            {
                await StoreSecretAsync(field.Name, field.Get(settings)).ConfigureAwait(false);
            }
        }

        await WriteJsonAsync(_filePath, settings, cancellationToken).ConfigureAwait(false);
    }

    private async Task StoreSecretAsync(string name, string value)
    {
        _vaultValues.TryGetValue(name, out string? stored);
        if (string.Equals(stored ?? string.Empty, value, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            await Task.Run(() =>
            {
                if (value.Length == 0)
                {
                    _vault!.Delete(name);
                    return;
                }

                _vault!.Write(name, value);
                if (!string.Equals(_vault.Read(name), value, StringComparison.Ordinal))
                {
                    throw new SecretVaultException($"{_vault.DisplayName}: a gravação de {name} não foi confirmada.");
                }
            }).ConfigureAwait(false);

            _unreadableSecrets.Remove(name);
            if (value.Length == 0)
            {
                _vaultValues.Remove(name);
            }
            else
            {
                _vaultValues[name] = value;
            }
        }
        catch (SecretVaultException ex)
        {
            // Sem confirmação, o valor novo continua no JSON (WriteJsonAsync só omite o que está confirmado).
            _vaultValues.Remove(name);
            LastWarning = value.Length == 0
                ? ex.Message
                : $"{ex.Message} O token ficou no arquivo de configurações, protegido só pelas permissões do sistema.";
        }
    }

    private async Task WriteJsonAsync(string path, AppSettings settings, CancellationToken cancellationToken)
    {
        JsonObject json = JsonSerializer.SerializeToNode(settings, SerializerOptions)!.AsObject();
        JsonArray inVault = [];
        foreach (SecretField field in SecretFields)
        {
            string value = field.Get(settings);
            bool confirmed = value.Length > 0 && _vaultValues.TryGetValue(field.Name, out string? stored) && stored == value;
            if (confirmed)
            {
                json[field.JsonName] = string.Empty;
            }

            if (confirmed || (value.Length == 0 && _unreadableSecrets.Contains(field.Name)))
            {
                inVault.Add(field.Name);
            }
        }

        if (inVault.Count > 0)
        {
            json[VaultMarker] = inVault;
        }

        await WriteAtomicallyAsync(
            path,
            stream => JsonSerializer.SerializeAsync(stream, json, SerializerOptions, cancellationToken)).ConfigureAwait(false);
    }

    private sealed record SecretField(
        string Name,
        string JsonName,
        Func<AppSettings, string> Get,
        Action<AppSettings, string> Set);

    /// <summary>
    /// Grava em arquivo temporário e troca pelo definitivo, para que uma queda no meio da escrita não corrompa o original.
    /// </summary>
    internal static async Task WriteAtomicallyAsync(string path, Func<Stream, Task> write)
    {
        string tmpPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (FileStream stream = CreateRestrictiveFileStream(tmpPath))
            {
                await write(stream).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
            }

            File.Move(tmpPath, path, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                TryApplyUnixOwnerReadWrite(path);
            }
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try
                {
                    File.Delete(tmpPath);
                }
                catch
                {
                    // Melhor esforço na limpeza do temporário.
                }
            }
        }
    }

    /// <summary>
    /// Cria a pasta com acesso apenas do dono, sem alterar a permissão de uma pasta que já existia.
    /// </summary>
    internal static void EnsurePrivateDirectory(string directory)
    {
        if (!Directory.Exists(directory))
        {
            EnsureRestrictiveDirectory(directory);
        }
    }

    internal static void EnsureRestrictiveDirectory(string directory)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            TryApplyUnixDirectoryOwnerOnly(directory);
        }
        else
        {
            Directory.CreateDirectory(directory);
        }
    }

    internal static FileStream CreateRestrictiveFileStream(string path)
    {
        FileStreamOptions options = new()
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous
        };

        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(path, options);
    }

    [UnsupportedOSPlatform("windows")]
    internal static void TryApplyUnixOwnerReadWrite(string path)
    {
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            // Ignora sistemas de arquivos sem suporte a chmod POSIX (ex.: FAT/exFAT montado).
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static void TryApplyUnixDirectoryOwnerOnly(string directory)
    {
        try
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch
        {
            // Ignora sistemas de arquivos sem suporte a chmod POSIX.
        }
    }
}
