using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Infrastructure.Persistence;

/// <summary>
/// Armazena configurações locais do aplicativo em `%AppData%/LyricMind/settings.json` com:
/// - Escrita atômica via arquivo temporário + `File.Move(..., overwrite: true)` (evita truncamento/corrupção).
/// - Serialização concorrente protegida por `SemaphoreSlim`.
/// - Permissões restritas ao usuário (`0700` no diretório e `0600` no arquivo em sistemas Unix/macOS).
/// - Migração transparente de leitura a partir do caminho legado `%AppData%/AgenteMultimidia/settings.json`.
/// </summary>
public sealed class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private readonly string _filePath;
    private readonly string? _legacyFallbackPath;

    public JsonSettingsStore(string? filePath = null, string? legacyFallbackPath = null)
    {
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
    }

    public string FilePath => _filePath;

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? pathToRead = File.Exists(_filePath)
                ? _filePath
                : (!string.IsNullOrWhiteSpace(_legacyFallbackPath) && File.Exists(_legacyFallbackPath)
                    ? _legacyFallbackPath
                    : null);

            if (pathToRead is null)
            {
                return new AppSettings();
            }

            await using FileStream stream = File.OpenRead(pathToRead);
            AppSettings? loaded = await JsonSerializer
                .DeserializeAsync<AppSettings>(stream, SerializerOptions, cancellationToken)
                .ConfigureAwait(false);
            return loaded ?? new AppSettings();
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
            string? directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                EnsureRestrictiveDirectory(directory);
            }

            string tmpPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await using (FileStream stream = CreateRestrictiveFileStream(tmpPath))
                {
                    await JsonSerializer
                        .SerializeAsync(stream, settings, SerializerOptions, cancellationToken)
                        .ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                File.Move(tmpPath, _filePath, overwrite: true);
                if (!OperatingSystem.IsWindows())
                {
                    TryApplyUnixOwnerReadWrite(_filePath);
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
        finally
        {
            _ioGate.Release();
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
