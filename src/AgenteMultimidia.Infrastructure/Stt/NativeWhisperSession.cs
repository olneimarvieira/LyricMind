using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using AgenteMultimidia.Infrastructure.Audio;
using AgenteMultimidia.Infrastructure.Persistence;
using Whisper.net;
using Whisper.net.Ggml;

namespace AgenteMultimidia.Infrastructure.Stt;

public sealed record NativeWhisperEvent(
    string Type,
    string? Message = null,
    string? Text = null,
    string? FullText = null,
    double TimestampSeconds = 0.0,
    double LatencyMs = 0.0,
    double VuPercent = 0.0);

/// <summary>
/// Motor Whisper 100% nativo em C# (Whisper.net + Metal no Apple Silicon / CPU no Windows),
/// sem nenhuma dependência de Python. Suporta captura ao vivo via SoundFlow e replay de arquivo WAV.
/// </summary>
public sealed partial class NativeWhisperSession : IAsyncDisposable
{
    private const string ModelFileName = "ggml-large-v3-turbo-q5_0.bin";
    private const int SampleRate = 16000;
    private const float SilenceRmsThreshold = 0.0009f;

    [GeneratedRegex(@"\[[^\]]+\]", RegexOptions.Compiled)]
    private static partial Regex SectionTagRegex();

    private WhisperFactory? _factory;
    private string? _loadedModelPath;
    private bool _disposed;

    public static string ResolveModelPath()
    {
        // 1. Procura pasta `models/` no repositório (desenvolvimento)
        foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "AgenteMultimidia.sln")))
                {
                    return Path.Combine(dir.FullName, "models", ModelFileName);
                }

                dir = dir.Parent;
            }
        }

        // 2. Fallback padrão de usuário (standalone)
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "LyricMind", "models", ModelFileName);
    }

    public static string? ResolveProjectFile(string relativePath)
    {
        foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                string candidate = Path.Combine(dir.FullName, relativePath);
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }

    public static IReadOnlyList<string> DiscoverLocalWavFiles(string? explicitDirectory = null)
    {
        List<string> results = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        void TryAddFile(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return;
            }

            string full = Path.GetFullPath(path);
            if (seen.Add(full))
            {
                results.Add(full);
            }
        }

        void ScanDir(string dirPath)
        {
            if (!Directory.Exists(dirPath))
            {
                return;
            }

            try
            {
                foreach (string file in Directory.EnumerateFiles(dirPath, "*.wav", SearchOption.TopDirectoryOnly)
                    .OrderBy(f => string.Equals(Path.GetFileName(f), "sample.wav", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    TryAddFile(file);
                }
            }
            catch
            {
                // Ignora diretórios sem permissão de leitura.
            }
        }

        if (!string.IsNullOrWhiteSpace(explicitDirectory))
        {
            ScanDir(explicitDirectory);
            return results;
        }

        TryAddFile(Environment.GetEnvironmentVariable("LYRICMIND_SAMPLE_WAV"));

        foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                ScanDir(Path.Combine(dir.FullName, "data", "audio"));
                dir = dir.Parent;
            }
        }

        return results;
    }

    public async Task EnsureModelLoadedAsync(Action<NativeWhisperEvent> onEvent, CancellationToken cancellationToken)
    {
        string modelPath = ResolveModelPath();
        if (_factory is not null && string.Equals(_loadedModelPath, modelPath, StringComparison.Ordinal))
        {
            return;
        }

        if (!File.Exists(modelPath))
        {
            string? dir = Path.GetDirectoryName(modelPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmpPath = modelPath + ".downloading";
            onEvent(new NativeWhisperEvent("status", "Baixando modelo Whisper.net (large-v3-turbo-q5_0, ~574 MB) — só na 1ª vez..."));

            using Stream remote = await WhisperGgmlDownloader.Default
                .GetGgmlModelAsync(GgmlType.LargeV3Turbo, QuantizationType.Q5_0, cancellationToken)
                .ConfigureAwait(false);

            long downloadedBytes = 0;
            try
            {
                await using (FileStream local = JsonSettingsStore.CreateRestrictiveFileStream(tmpPath))
                {
                    byte[] buffer = new byte[128 * 1024];
                    long lastReportedMb = -1;
                    int read;
                    while ((read = await remote.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        await local.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        downloadedBytes += read;
                        long mb = downloadedBytes / (1024 * 1024);
                        if (mb >= lastReportedMb + 15)
                        {
                            lastReportedMb = mb;
                            onEvent(new NativeWhisperEvent("status", $"Baixando Whisper.net (Q5_0): {mb} MB / ~574 MB..."));
                        }
                    }

                    await local.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                // Validação mínima de integridade (~574 MB esperados; bloqueia arquivos truncados)
                const long MinValidModelBytes = 150L * 1024 * 1024;
                if (downloadedBytes < MinValidModelBytes)
                {
                    throw new InvalidDataException($"Download do modelo Whisper incompleto ({downloadedBytes / (1024 * 1024)} MB recebidos).");
                }

                File.Move(tmpPath, modelPath, overwrite: true);
            }
            catch
            {
                if (File.Exists(tmpPath))
                {
                    try
                    {
                        File.Delete(tmpPath);
                    }
                    catch
                    {
                        // Melhor esforço na limpeza do download parcial.
                    }
                }

                throw;
            }
        }

        onEvent(new NativeWhisperEvent("status", "Carregando Whisper.net nativo (Metal/CPU)..."));
        Stopwatch sw = Stopwatch.StartNew();
        _factory?.Dispose();
        _factory = WhisperFactory.FromPath(modelPath);
        _loadedModelPath = modelPath;
        onEvent(new NativeWhisperEvent("ready", "Whisper.net nativo pronto!", LatencyMs: sw.Elapsed.TotalMilliseconds));
    }

    public async Task RunMicrophoneAsync(
        string? preferredDeviceName,
        Func<string?> promptProvider,
        Action<NativeWhisperEvent> onEvent,
        double windowSeconds = 4.0,
        double stepSeconds = 0.85,
        CancellationToken cancellationToken = default)
    {
        await EnsureModelLoadedAsync(onEvent, cancellationToken).ConfigureAwait(false);
        if (_factory is null)
        {
            return;
        }

        await using SoundFlowAudioCapture capture = new(preferredDeviceName, windowSeconds);
        capture.Start();
        onEvent(new NativeWhisperEvent("status", $"Escutando (C# nativo): {capture.ActiveDeviceName}"));

        // Task leve de atualização do VU meter (~12 fps) com curva perceptual para feedback imediato
        using CancellationTokenSource vuCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task vuTask = Task.Run(async () =>
        {
            while (!vuCts.Token.IsCancellationRequested)
            {
                double pct = ComputeVuPercent(capture.CurrentRms);
                onEvent(new NativeWhisperEvent("vu", VuPercent: pct));
                try
                {
                    await Task.Delay(80, vuCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, CancellationToken.None);

        int maxSamples = (int)(SampleRate * windowSeconds);
        float[] windowBuffer = new float[maxSamples];
        float[] preparedFullBuffer = new float[maxSamples];
        string prevText = string.Empty;
        string? activePrompt = null;
        WhisperProcessor? processor = null;
        Stopwatch clock = Stopwatch.StartNew();
        double nextTickSeconds = stepSeconds;
        bool warnedNoSignal = false;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                double waitSeconds = nextTickSeconds - clock.Elapsed.TotalSeconds;
                if (waitSeconds > 0.01)
                {
                    await Task.Delay(TimeSpan.FromSeconds(waitSeconds), cancellationToken).ConfigureAwait(false);
                }

                double nowSec = clock.Elapsed.TotalSeconds;
                nextTickSeconds = Math.Max(nextTickSeconds + stepSeconds, nowSec + 0.12);

                int count = capture.CopyLatestWindow(windowBuffer, out float windowRms, out float recentRms);
                float effectiveRms = Math.Max(windowRms, recentRms);

                if (!warnedNoSignal && nowSec >= 4.0 && capture.MaxObservedRms <= 0.000001f)
                {
                    warnedNoSignal = true;
                    onEvent(new NativeWhisperEvent(
                        "warning",
                        "Sinal de microfone zerado — autorize o LyricMind em Ajustes do Sistema > Privacidade e Segurança > Microfone ou troque a entrada no Setup."));
                }

                if (count < SampleRate || effectiveRms < SilenceRmsThreshold)
                {
                    // Janela inteira em silêncio: limpa `prevText` para permitir uma nova ordem idêntica intencional após pausa.
                    prevText = string.Empty;
                    onEvent(new NativeWhisperEvent("silence", TimestampSeconds: nowSec));
                    continue;
                }

                string? desiredPrompt = CleanPrompt(promptProvider());
                if (processor is null || !string.Equals(desiredPrompt, activePrompt, StringComparison.Ordinal))
                {
                    processor?.Dispose();
                    processor = BuildProcessor(_factory, desiredPrompt);
                    activePrompt = desiredPrompt;
                }

                // Reutiliza `preparedFullBuffer` quando a janela de 4s já está cheia (99% do culto — zero alocação de 256 KB por ciclo!)
                float[] slice = PrepareSamplesForWhisper(windowBuffer, preparedFullBuffer, count);
                (string fullText, double latMs) = await TranscribeAsync(processor, slice, cancellationToken).ConfigureAwait(false);

                // Se a inferência demorou mais que o esperado, reajusta o próximo tick sem empilhar chamadas
                double afterInferSec = clock.Elapsed.TotalSeconds;
                if (nextTickSeconds < afterInferSec + 0.10)
                {
                    nextTickSeconds = afterInferSec + 0.10;
                }

                if (string.IsNullOrWhiteSpace(fullText))
                {
                    // Fala anterior já saiu completamente da janela de 4s: limpa `prevText` para não engolir repetição intencional.
                    prevText = string.Empty;
                    onEvent(new NativeWhisperEvent("silence", TimestampSeconds: nowSec, LatencyMs: latMs));
                    continue;
                }

                string delta = TranscriptDeltaExtractor.ExtractDelta(prevText, fullText);
                prevText = fullText;
                if (delta.Length > 0)
                {
                    onEvent(new NativeWhisperEvent("chunk", Text: delta, FullText: fullText, TimestampSeconds: nowSec, LatencyMs: latMs));
                }
                else
                {
                    onEvent(new NativeWhisperEvent("silence", TimestampSeconds: nowSec, LatencyMs: latMs));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Parado pelo usuário.
        }
        finally
        {
            await vuCts.CancelAsync().ConfigureAwait(false);
            await vuTask.ConfigureAwait(false);
            processor?.Dispose();
            onEvent(new NativeWhisperEvent("vu", VuPercent: 0.0));
        }
    }

    public async Task RunWavFileAsync(
        string wavPath,
        double startSeconds,
        double durationSeconds,
        string? promptText,
        Action<NativeWhisperEvent> onEvent,
        double windowSeconds = 4.0,
        double stepSeconds = 1.2,
        CancellationToken cancellationToken = default,
        bool playAudio = true)
    {
        await EnsureModelLoadedAsync(onEvent, cancellationToken).ConfigureAwait(false);
        if (_factory is null)
        {
            return;
        }

        (float[] samples, byte[] clipWavBytes) = ReadWavSlice16kMono(wavPath, startSeconds, durationSeconds);
        double clipDuration = samples.Length / (double)SampleRate;
        string tmpWav = Path.Combine(Path.GetTempPath(), $"lyricmind_play_{Guid.NewGuid():N}.wav");
        await using (FileStream tmpStream = JsonSettingsStore.CreateRestrictiveFileStream(tmpWav))
        {
            await tmpStream.WriteAsync(clipWavBytes, cancellationToken).ConfigureAwait(false);
            await tmpStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        Process? player = null;
        using WhisperProcessor processor = BuildProcessor(_factory, CleanPrompt(promptText));

        try
        {
            if (playAudio && RuntimeInformation.IsOSPlatform(OSPlatform.OSX) && File.Exists("/usr/bin/afplay"))
            {
                ProcessStartInfo afplayPsi = new()
                {
                    FileName = "/usr/bin/afplay",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                afplayPsi.ArgumentList.Add(tmpWav);
                player = Process.Start(afplayPsi);
            }

            onEvent(new NativeWhisperEvent("status", $"Tocando culto real ({clipDuration:0}s) via Whisper.net nativo..."));
            Stopwatch clock = Stopwatch.StartNew();
            double nextTick = 1.6;
            string prevText = string.Empty;
            int winLen = (int)(SampleRate * windowSeconds);

            while (!cancellationToken.IsCancellationRequested)
            {
                double elapsed = playAudio ? clock.Elapsed.TotalSeconds : nextTick;
                if (elapsed >= clipDuration + 0.4 || (player is not null && player.HasExited))
                {
                    break;
                }

                if (playAudio && elapsed < nextTick)
                {
                    await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                int endIdx = Math.Min(samples.Length, (int)(elapsed * SampleRate));
                int startIdx = Math.Max(0, endIdx - winLen);
                int len = endIdx - startIdx;
                if (len >= SampleRate)
                {
                    float[] window = samples[startIdx..endIdx];
                    double sumSq = 0.0;
                    for (int i = 0; i < window.Length; i++)
                    {
                        sumSq += window[i] * window[i];
                    }

                    float rms = (float)Math.Sqrt(sumSq / window.Length);
                    onEvent(new NativeWhisperEvent("vu", VuPercent: ComputeVuPercent(rms)));

                    if (rms >= SilenceRmsThreshold)
                    {
                        (string fullText, double latMs) = await TranscribeAsync(processor, window, cancellationToken).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(fullText))
                        {
                            string delta = TranscriptDeltaExtractor.ExtractDelta(prevText, fullText);
                            prevText = fullText;
                            if (delta.Length > 0)
                            {
                                onEvent(new NativeWhisperEvent("chunk", Text: delta, FullText: fullText, TimestampSeconds: elapsed, LatencyMs: latMs));
                            }
                            else
                            {
                                onEvent(new NativeWhisperEvent("silence", TimestampSeconds: elapsed, LatencyMs: latMs));
                            }
                        }
                        else
                        {
                            prevText = string.Empty;
                            onEvent(new NativeWhisperEvent("silence", TimestampSeconds: elapsed, LatencyMs: latMs));
                        }
                    }
                    else
                    {
                        prevText = string.Empty;
                        onEvent(new NativeWhisperEvent("silence", TimestampSeconds: elapsed));
                    }
                }

                nextTick = playAudio
                    ? Math.Max(nextTick + stepSeconds, clock.Elapsed.TotalSeconds + 0.15)
                    : nextTick + stepSeconds;
            }

            onEvent(new NativeWhisperEvent("done"));
        }
        catch (OperationCanceledException)
        {
            // Parado pelo usuário.
        }
        finally
        {
            if (player is not null)
            {
                try
                {
                    if (!player.HasExited)
                    {
                        player.Kill(entireProcessTree: true);
                    }

                    player.Dispose();
                }
                catch
                {
                    // Ignora.
                }
            }

            try
            {
                File.Delete(tmpWav);
            }
            catch
            {
                // Ignora.
            }

            onEvent(new NativeWhisperEvent("vu", VuPercent: 0.0));
        }
    }

    private static double ComputeVuPercent(float rms)
    {
        if (rms <= 0.00005f)
        {
            return 0.0;
        }

        // Curva raiz quadrada para refletir percepção humana de volume no microfone
        return Math.Clamp(Math.Sqrt(rms) * 210.0, 2.0, 100.0);
    }

    private static float[] PrepareSamplesForWhisper(float[] source, float[] reusableFullBuffer, int count)
    {
        float[] target = count == reusableFullBuffer.Length ? reusableFullBuffer : new float[count];
        float peak = 0f;
        for (int i = 0; i < count; i++)
        {
            float abs = MathF.Abs(source[i]);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        // Ganho automático suave para microfones com ganho baixo (MacBook Pro / AirPods)
        float gain = peak is > 0.001f and < 0.25f ? Math.Min(6.0f, 0.35f / peak) : 1.0f;
        for (int i = 0; i < count; i++)
        {
            target[i] = Math.Clamp(source[i] * gain, -1.0f, 1.0f);
        }

        return target;
    }

    private static WhisperProcessor BuildProcessor(WhisperFactory factory, string? prompt)
    {
        WhisperProcessorBuilder builder = factory.CreateBuilder()
            .WithLanguage("pt")
            .WithNoContext();

        if (!string.IsNullOrWhiteSpace(prompt))
        {
            builder = builder.WithPrompt(prompt);
        }

        return builder.Build();
    }

    private static async Task<(string Text, double LatencyMs)> TranscribeAsync(
        WhisperProcessor processor,
        float[] samples,
        CancellationToken cancellationToken)
    {
        Stopwatch sw = Stopwatch.StartNew();
        StringBuilder sb = new();
        await foreach (SegmentData seg in processor.ProcessAsync(samples, cancellationToken).ConfigureAwait(false))
        {
            string txt = seg.Text.Trim();
            if (txt.Length == 0 || TranscriptDeltaExtractor.IsHallucination(txt))
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append(' ');
            }

            sb.Append(txt);
        }

        return (sb.ToString().Trim(), sw.Elapsed.TotalMilliseconds);
    }

    private static string? CleanPrompt(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string noTags = SectionTagRegex().Replace(raw, " ");
        string[] words = noTags.Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 ? null : string.Join(' ', words.Take(100));
    }

    private static (float[] Samples, byte[] ClipWavBytes) ReadWavSlice16kMono(string wavPath, double startSeconds, double durationSeconds)
    {
        byte[] all = File.ReadAllBytes(wavPath);
        int pos = 12;
        int dataOffset = -1;
        int dataSize = 0;
        while (pos + 8 <= all.Length)
        {
            string chunkId = Encoding.ASCII.GetString(all, pos, 4);
            int chunkSize = BitConverter.ToInt32(all, pos + 4);
            if (chunkId == "data")
            {
                dataOffset = pos + 8;
                dataSize = Math.Min(chunkSize, all.Length - dataOffset);
                break;
            }

            pos += 8 + chunkSize + (chunkSize & 1);
        }

        if (dataOffset < 0)
        {
            throw new InvalidDataException("Chunk 'data' não encontrado no WAV.");
        }

        int totalSamples = dataSize / 2;
        int startSample = Math.Clamp((int)(startSeconds * SampleRate), 0, totalSamples);
        int sliceSamples = durationSeconds > 0
            ? Math.Min((int)(durationSeconds * SampleRate), totalSamples - startSample)
            : totalSamples - startSample;

        float[] floats = new float[sliceSamples];
        int byteStart = dataOffset + (startSample * 2);
        int byteLen = sliceSamples * 2;
        for (int i = 0; i < sliceSamples; i++)
        {
            short s16 = BitConverter.ToInt16(all, byteStart + (i * 2));
            floats[i] = s16 / 32768f;
        }

        // Reconstrói um WAV PCM16 mono 16 kHz válido para playback
        byte[] wav = new byte[44 + byteLen];
        using (MemoryStream ms = new(wav))
        using (BinaryWriter bw = new(ms))
        {
            bw.Write("RIFF"u8);
            bw.Write(36 + byteLen);
            bw.Write("WAVE"u8);
            bw.Write("fmt "u8);
            bw.Write(16);
            bw.Write((short)1);
            bw.Write((short)1);
            bw.Write(SampleRate);
            bw.Write(SampleRate * 2);
            bw.Write((short)2);
            bw.Write((short)16);
            bw.Write("data"u8);
            bw.Write(byteLen);
            bw.Write(all, byteStart, byteLen);
        }

        return (floats, wav);
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        _factory?.Dispose();
        _factory = null;
        return ValueTask.CompletedTask;
    }
}
