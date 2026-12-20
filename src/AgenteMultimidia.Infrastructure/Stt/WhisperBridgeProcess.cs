using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AgenteMultimidia.Infrastructure.Stt;

public sealed record WhisperBridgeEvent(
    string Type,
    string? Message = null,
    string? Text = null,
    string? FullText = null,
    double TimestampSeconds = 0.0,
    double LatencyMs = 0.0);

public sealed record WhisperBridgeStartOptions(
    string Mode,
    string? AudioPath = null,
    double StartSeconds = 0.0,
    double DurationSeconds = 0.0,
    string? Device = null,
    double WindowSeconds = 4.0,
    double StepSeconds = 1.2,
    string? PromptText = null);

/// <summary>
/// Inicia e gerencia o processo `scripts/whisper_live_bridge.py` (mlx-whisper local)
/// comunicando via NDJSON em stdout, garantindo encerramento limpo ao parar ou fechar o app.
/// </summary>
public sealed class WhisperBridgeProcess : IAsyncDisposable, IDisposable
{
    private Process? _process;
    private string? _promptFilePath;
    private bool _disposed;

    public bool IsRunning => _process is { HasExited: false };

    public static string? FindRepositoryRoot()
    {
        foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                string python = Path.Combine(dir.FullName, ".venv", "bin", "python");
                string script = Path.Combine(dir.FullName, "scripts", "whisper_live_bridge.py");
                if (File.Exists(python) && File.Exists(script))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }

    public async Task RunAsync(
        WhisperBridgeStartOptions options,
        Action<WhisperBridgeEvent> onEvent,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(onEvent);

        string? root = FindRepositoryRoot();
        if (root is null)
        {
            onEvent(new WhisperBridgeEvent("error", "Não foi possível localizar .venv/bin/python e scripts/whisper_live_bridge.py."));
            return;
        }

        string pythonPath = Path.Combine(root, ".venv", "bin", "python");
        string scriptPath = Path.Combine(root, "scripts", "whisper_live_bridge.py");

        List<string> args =
        [
            "-u",
            scriptPath,
            "--mode", options.Mode,
            "--window", options.WindowSeconds.ToString(CultureInfo.InvariantCulture),
            "--step", options.StepSeconds.ToString(CultureInfo.InvariantCulture)
        ];

        if (!string.IsNullOrWhiteSpace(options.AudioPath))
        {
            string fullAudio = Path.IsPathRooted(options.AudioPath)
                ? options.AudioPath
                : Path.Combine(root, options.AudioPath);
            args.AddRange(["--audio", fullAudio]);
            args.AddRange(["--start-seconds", options.StartSeconds.ToString(CultureInfo.InvariantCulture)]);
            if (options.DurationSeconds > 0)
            {
                args.AddRange(["--duration-seconds", options.DurationSeconds.ToString(CultureInfo.InvariantCulture)]);
            }
        }

        if (!string.IsNullOrWhiteSpace(options.Device))
        {
            args.AddRange(["--device", options.Device]);
        }

        if (!string.IsNullOrWhiteSpace(options.PromptText))
        {
            _promptFilePath = Path.Combine(Path.GetTempPath(), $"agm_prompt_{Guid.NewGuid():N}.txt");
            await File.WriteAllTextAsync(_promptFilePath, options.PromptText, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            args.AddRange(["--prompt-file", _promptFilePath]);
        }

        ProcessStartInfo psi = new()
        {
            FileName = pythonPath,
            WorkingDirectory = root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        _process = new Process { StartInfo = psi };
        if (!_process.Start())
        {
            onEvent(new WhisperBridgeEvent("error", "Falha ao iniciar o processo Python do Whisper."));
            return;
        }

        StringBuilder stderr = new();
        Task stderrTask = Task.Run(async () =>
        {
            try
            {
                string? errLine;
                while ((errLine = await _process.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false)) is not null)
                {
                    if (stderr.Length < 1500)
                    {
                        stderr.AppendLine(errLine);
                    }
                }
            }
            catch
            {
                // Ignora ao encerrar processo.
            }
        }, CancellationToken.None);

        using CancellationTokenRegistration reg = cancellationToken.Register(Stop);

        try
        {
            string? line;
            while ((line = await _process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is not null)
            {
                if (string.IsNullOrWhiteSpace(line) || !line.StartsWith('{'))
                {
                    continue;
                }

                WhisperBridgeEvent? ev = ParseEvent(line);
                if (ev is not null)
                {
                    onEvent(ev);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Parada solicitada pelo usuário.
        }
        finally
        {
            Stop();
            await stderrTask.ConfigureAwait(false);
            if (_process is { HasExited: true, ExitCode: not 0 } && !cancellationToken.IsCancellationRequested && stderr.Length > 0)
            {
                string snippet = stderr.ToString().Trim();
                if (snippet.Length > 260)
                {
                    snippet = snippet[^260..];
                }

                onEvent(new WhisperBridgeEvent("error", $"Whisper encerrou ({_process.ExitCode}): {snippet}"));
            }

            CleanupTempFile();
        }
    }

    public void Stop()
    {
        Process? proc = _process;
        if (proc is null)
        {
            return;
        }

        try
        {
            if (!proc.HasExited)
            {
                try
                {
                    proc.StandardInput.WriteLine("stop");
                    proc.StandardInput.Close();
                }
                catch
                {
                    // Stdin já fechado.
                }

                if (!proc.WaitForExit(800))
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
        }
        catch
        {
            // Processo já encerrado.
        }
    }

    private void CleanupTempFile()
    {
        if (_promptFilePath is null)
        {
            return;
        }

        try
        {
            if (File.Exists(_promptFilePath))
            {
                File.Delete(_promptFilePath);
            }
        }
        catch
        {
            // Melhor esforço.
        }

        _promptFilePath = null;
    }

    private static WhisperBridgeEvent? ParseEvent(string jsonLine)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonLine);
            JsonElement root = doc.RootElement;
            string type = root.TryGetProperty("type", out JsonElement t) ? t.GetString() ?? "" : "";
            if (type.Length == 0)
            {
                return null;
            }

            string? message = root.TryGetProperty("message", out JsonElement m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            string? text = root.TryGetProperty("text", out JsonElement tx) && tx.ValueKind == JsonValueKind.String ? tx.GetString() : null;
            string? fullText = root.TryGetProperty("full_text", out JsonElement ft) && ft.ValueKind == JsonValueKind.String ? ft.GetString() : null;
            double ts = root.TryGetProperty("timestamp", out JsonElement tsEl) && tsEl.ValueKind == JsonValueKind.Number ? tsEl.GetDouble() : 0.0;
            double lat = root.TryGetProperty("latency_ms", out JsonElement lEl) && lEl.ValueKind == JsonValueKind.Number ? lEl.GetDouble() : 0.0;
            if (lat <= 0 && root.TryGetProperty("warmup_ms", out JsonElement wEl) && wEl.ValueKind == JsonValueKind.Number)
            {
                lat = wEl.GetDouble();
            }

            return new WhisperBridgeEvent(type, message, text, fullText, ts, lat);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
        _process?.Dispose();
        _process = null;
        CleanupTempFile();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
