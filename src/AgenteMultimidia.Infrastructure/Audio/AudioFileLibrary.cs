using System.Buffers.Binary;
using System.Diagnostics;
using AgenteMultimidia.Infrastructure.Persistence;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Structs;

namespace AgenteMultimidia.Infrastructure.Audio;

/// <summary>
/// Áudios de teste do Laboratório: decodifica os formatos aceitos e guarda uma cópia WAV 16 kHz mono
/// na pasta do app, que passa a ser independente do arquivo original.
/// </summary>
public static class AudioFileLibrary
{
    public const int SampleRate = 16000;

    /// <summary>Limite de 3 h por arquivo, para não esgotar a memória com uma gravação enorme.</summary>
    private const int MaxSamples = SampleRate * 60 * 60 * 3;

    private const int WavHeaderSize = 44;

    /// <summary>AAC/M4A dependem do conversor nativo do macOS (afconvert).</summary>
    public static IReadOnlyList<string> SupportedExtensions { get; } = OperatingSystem.IsMacOS()
        ? [".wav", ".mp3", ".flac", ".m4a", ".aac", ".aiff", ".aif"]
        : [".wav", ".mp3", ".flac"];

    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LyricMind", "audio");

    public static bool IsInLibrary(string path, string? directory = null) =>
        string.Equals(
            Path.GetDirectoryName(Path.GetFullPath(path)),
            Path.GetFullPath(directory ?? DefaultDirectory),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>Converte o arquivo e devolve o caminho da cópia. Nunca sobrescreve um áudio existente.</summary>
    public static async Task<string> ImportAsync(string sourcePath, string? directory = null, CancellationToken cancellationToken = default)
    {
        string targetDirectory = directory ?? DefaultDirectory;
        float[] samples = await LoadAsync(sourcePath, cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(targetDirectory);

        string tempPath = Path.Combine(targetDirectory, $".{Guid.NewGuid():N}.importing");
        try
        {
            await using (FileStream stream = JsonSettingsStore.CreateRestrictiveFileStream(tempPath))
            {
                await WriteWavAsync(stream, samples, cancellationToken).ConfigureAwait(false);
            }

            string baseName = Path.GetFileNameWithoutExtension(sourcePath);
            for (int suffix = 1; ; suffix++)
            {
                string candidate = Path.Combine(targetDirectory, suffix == 1 ? $"{baseName}.wav" : $"{baseName} ({suffix}).wav");
                if (File.Exists(candidate))
                {
                    continue;
                }

                File.Move(tempPath, candidate, overwrite: false);
                return candidate;
            }
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    /// <summary>Lê o arquivo inteiro como amostras 16 kHz mono.</summary>
    public static async Task<float[]> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (!SupportedExtensions.Contains(extension))
        {
            throw new NotSupportedException($"Formato {extension} não suportado. Use {string.Join(", ", SupportedExtensions)}.");
        }

        if (extension is ".wav" or ".mp3" or ".flac")
        {
            return await Task.Run(() => Decode(path, cancellationToken), cancellationToken).ConfigureAwait(false);
        }

        string converted = Path.Combine(Path.GetTempPath(), $"lyricmind_{Guid.NewGuid():N}.wav");
        try
        {
            await ConvertWithAfconvertAsync(path, converted, cancellationToken).ConfigureAwait(false);
            return await Task.Run(() => Decode(converted, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(converted);
        }
    }

    /// <summary>Duração lida só do cabeçalho; zero quando o arquivo não é um WAV reconhecível.</summary>
    public static double ReadWavDurationSeconds(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            using BinaryReader reader = new(stream);
            if (stream.Length < WavHeaderSize || !reader.ReadBytes(4).AsSpan().SequenceEqual("RIFF"u8))
            {
                return 0;
            }

            stream.Position = 12;
            int bytesPerSecond = 0;
            while (stream.Position + 8 <= stream.Length)
            {
                byte[] id = reader.ReadBytes(4);
                uint size = reader.ReadUInt32();
                long next = stream.Position + size + (size & 1);
                if (id.AsSpan().SequenceEqual("fmt "u8) && size >= 12)
                {
                    stream.Position += 8;
                    bytesPerSecond = reader.ReadInt32();
                }
                else if (id.AsSpan().SequenceEqual("data"u8))
                {
                    long available = Math.Min(size, stream.Length - stream.Position);
                    return bytesPerSecond > 0 ? available / (double)bytesPerSecond : 0;
                }

                stream.Position = next;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A reprodução informa o erro real; aqui só falta o rótulo de duração.
        }

        return 0;
    }

    private static float[] Decode(string path, CancellationToken cancellationToken)
    {
        using MiniAudioEngine engine = new();
        using FileStream stream = File.OpenRead(path);
        AudioFormat target = new() { Format = SampleFormat.F32, Channels = 1, SampleRate = SampleRate };
        using ISoundDecoder decoder = OpenDecoder(engine, stream, target, path);
        if (decoder.Channels != 1 || decoder.SampleRate != SampleRate)
        {
            throw new InvalidDataException($"Não foi possível converter {Path.GetFileName(path)} para 16 kHz mono.");
        }

        List<float[]> blocks = [];
        int total = 0;
        float[] buffer = new float[SampleRate];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = decoder.Decode(buffer);
            if (read <= 0)
            {
                break;
            }

            blocks.Add(buffer[..read]);
            total += read;
            if (total > MaxSamples)
            {
                throw new InvalidDataException("O áudio passa de 3 horas. Use um trecho menor.");
            }
        }

        if (total == 0)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} não tem áudio legível.");
        }

        float[] samples = new float[total];
        int offset = 0;
        foreach (float[] block in blocks)
        {
            block.CopyTo(samples, offset);
            offset += block.Length;
        }

        return samples;
    }

    private static ISoundDecoder OpenDecoder(MiniAudioEngine engine, Stream stream, AudioFormat target, string path)
    {
        try
        {
            return engine.CreateDecoder(stream, out _, target);
        }
        catch (NotSupportedException ex)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} não é um áudio válido ou está corrompido.", ex);
        }
    }

    private static async Task ConvertWithAfconvertAsync(string source, string target, CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = new("/usr/bin/afconvert")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string argument in new[] { "-f", "WAVE", "-d", $"LEI16@{SampleRate}", "-c", "1", Path.GetFullPath(source), target })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("Não foi possível abrir o conversor de áudio.");
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            throw;
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidDataException($"{Path.GetFileName(source)} não pôde ser convertido. O arquivo pode estar corrompido.");
        }
    }

    private static async Task WriteWavAsync(Stream stream, float[] samples, CancellationToken cancellationToken)
    {
        int dataSize = samples.Length * 2;
        byte[] wav = new byte[WavHeaderSize + dataSize];
        Span<byte> header = wav;
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], 36 + dataSize);
        "WAVEfmt "u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(header[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(header[22..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..], SampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(header[32..], 2);
        BinaryPrimitives.WriteInt16LittleEndian(header[34..], 16);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..], dataSize);
        for (int i = 0; i < samples.Length; i++)
        {
            short value = (short)Math.Clamp(samples[i] * 32768f, short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(WavHeaderSize + (i * 2)), value);
        }

        await stream.WriteAsync(wav, cancellationToken).ConfigureAwait(false);
    }
}
