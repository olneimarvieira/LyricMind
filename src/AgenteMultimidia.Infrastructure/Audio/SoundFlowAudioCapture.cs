using System.Runtime.CompilerServices;
using System.Threading.Channels;
using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Models;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Enums;
using SoundFlow.Structs;

namespace AgenteMultimidia.Infrastructure.Audio;

public sealed record AudioInputDeviceInfo(string Name, bool IsDefault)
{
    public string DisplayName => IsDefault ? $"{Name} (Padrão)" : Name;
}

/// <summary>
/// Captura de áudio 100% nativa multiplataforma (macOS CoreAudio ARM64 e Windows WASAPI)
/// via SoundFlow / miniaudio, mantendo buffer circular de 16 kHz mono + nível VU em tempo real.
/// </summary>
public sealed class SoundFlowAudioCapture : IAudioSource
{
    public const int DefaultSampleRate = 16000;

    private readonly MiniAudioEngine _engine;
    private readonly AudioCaptureDevice _device;
    private readonly float[] _ring;
    private readonly object _ringLock = new();
    private readonly Channel<ReadOnlyMemory<byte>> _pcmChannel;
    private int _writePos;
    private int _filled;
    private float _currentRms;
    private float _maxObservedRms;
    private long _callbackCount;
    private volatile bool _hasStreamConsumer;
    private bool _disposed;

    public SoundFlowAudioCapture(
        string? preferredDeviceName = null,
        double windowSeconds = 4.0,
        AudioProfile profile = AudioProfile.FullMix)
    {
        SampleRate = DefaultSampleRate;
        Profile = profile;
        _ring = new float[Math.Max(DefaultSampleRate, (int)(DefaultSampleRate * windowSeconds))];
        _pcmChannel = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(32)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        });

        _engine = new MiniAudioEngine();
        _engine.UpdateAudioDevicesInfo();

        DeviceInfo? selected = FindDevice(_engine.CaptureDevices, preferredDeviceName);

        AudioFormat format = new()
        {
            Format = SampleFormat.F32,
            Channels = 1,
            SampleRate = DefaultSampleRate
        };

        try
        {
            _device = _engine.InitializeCaptureDevice(selected, format);
            ActiveDeviceName = selected?.Name ?? ResolveDefaultName(_engine.CaptureDevices);
        }
        catch when (selected is not null)
        {
            // Fallback seguro para o dispositivo padrão do SO caso o dispositivo escolhido falhe
            _device = _engine.InitializeCaptureDevice(null, format);
            ActiveDeviceName = ResolveDefaultName(_engine.CaptureDevices);
        }

        _device.OnAudioProcessed += HandleAudio;
    }

    public int SampleRate { get; }
    public AudioProfile Profile { get; }
    public string ActiveDeviceName { get; }
    public float CurrentRms => Volatile.Read(ref _currentRms);
    public float MaxObservedRms => Volatile.Read(ref _maxObservedRms);
    public long CallbackCount => Interlocked.Read(ref _callbackCount);

    public static IReadOnlyList<AudioInputDeviceInfo> ListInputDevices()
    {
        try
        {
            using MiniAudioEngine engine = new();
            engine.UpdateAudioDevicesInfo();
            return engine.CaptureDevices
                .Select(d => new AudioInputDeviceInfo(d.Name, d.IsDefault))
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public void Start() => _device.Start();

    public void Stop() => _device.Stop();

    public int CopyLatestWindow(float[] destination, out float windowRms) =>
        CopyLatestWindow(destination, out windowRms, out _);

    public int CopyLatestWindow(float[] destination, out float windowRms, out float recentRms)
    {
        lock (_ringLock)
        {
            int count = Math.Min(_filled, destination.Length);
            if (count == 0)
            {
                windowRms = 0f;
                recentRms = 0f;
                return 0;
            }

            int start = (_writePos - count + _ring.Length) % _ring.Length;
            int firstPart = Math.Min(count, _ring.Length - start);
            Array.Copy(_ring, start, destination, 0, firstPart);
            int remaining = count - firstPart;
            if (remaining > 0)
            {
                Array.Copy(_ring, 0, destination, firstPart, remaining);
            }

            double sumSq = 0.0;
            for (int i = 0; i < count; i++)
            {
                double v = destination[i];
                sumSq += v * v;
            }

            windowRms = (float)Math.Sqrt(sumSq / count);

            // Calcula também o RMS dos últimos ~1,5s para não diluir falas curtas na janela de 4s
            int recentLen = Math.Min(count, (int)(DefaultSampleRate * 1.5));
            int recentStart = count - recentLen;
            double recentSq = 0.0;
            for (int i = recentStart; i < count; i++)
            {
                double v = destination[i];
                recentSq += v * v;
            }

            recentRms = (float)Math.Sqrt(recentSq / recentLen);
            return count;
        }
    }

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        _hasStreamConsumer = true;
        try
        {
            await foreach (ReadOnlyMemory<byte> chunk in _pcmChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }
        finally
        {
            _hasStreamConsumer = false;
        }
    }

    private void HandleAudio(Span<float> samples, Capability capability)
    {
        if (samples.IsEmpty || _disposed)
        {
            return;
        }

        Interlocked.Increment(ref _callbackCount);

        double sumSq = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            double v = samples[i];
            sumSq += v * v;
        }

        float rms = (float)Math.Sqrt(sumSq / samples.Length);
        Volatile.Write(ref _currentRms, rms);
        if (rms > Volatile.Read(ref _maxObservedRms))
        {
            Volatile.Write(ref _maxObservedRms, rms);
        }

        lock (_ringLock)
        {
            int n = samples.Length;
            if (n >= _ring.Length)
            {
                samples[^_ring.Length..].CopyTo(_ring);
                _writePos = 0;
                _filled = _ring.Length;
            }
            else
            {
                int first = Math.Min(n, _ring.Length - _writePos);
                samples[..first].CopyTo(_ring.AsSpan(_writePos, first));
                int rem = n - first;
                if (rem > 0)
                {
                    samples[first..].CopyTo(_ring.AsSpan(0, rem));
                }

                _writePos = (_writePos + n) % _ring.Length;
                _filled = Math.Min(_ring.Length, _filled + n);
            }
        }

        // Zero alocação na thread de áudio em tempo real quando não há consumidor de stream PCM16 ativo
        // (ex.: fluxo padrão do Whisper.net que lê diretamente do ring buffer float[] via CopyLatestWindow).
        if (_hasStreamConsumer && _pcmChannel.Reader.Count < 16)
        {
            byte[] pcm16 = new byte[samples.Length * 2];
            for (int i = 0; i < samples.Length; i++)
            {
                short s16 = (short)Math.Clamp(samples[i] * 32767f, short.MinValue, short.MaxValue);
                pcm16[i * 2] = (byte)(s16 & 0xFF);
                pcm16[(i * 2) + 1] = (byte)((s16 >> 8) & 0xFF);
            }

            _pcmChannel.Writer.TryWrite(pcm16);
        }
    }

    private static string ResolveDefaultName(DeviceInfo[] devices)
    {
        foreach (DeviceInfo dev in devices)
        {
            if (dev.IsDefault && !string.IsNullOrWhiteSpace(dev.Name))
            {
                return dev.Name;
            }
        }

        return "Dispositivo padrão do sistema";
    }

    private static DeviceInfo? FindDevice(DeviceInfo[] devices, string? preferredName)
    {
        if (devices.Length == 0)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(preferredName)
            || preferredName.Equals("default", StringComparison.OrdinalIgnoreCase)
            || preferredName.StartsWith("Padrão", StringComparison.OrdinalIgnoreCase))
        {
            // null instrui o miniaudio a abrir o dispositivo padrão real do SO
            return null;
        }

        string clean = preferredName.Replace(" (Padrão)", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        foreach (DeviceInfo dev in devices)
        {
            if (dev.Name.Equals(clean, StringComparison.OrdinalIgnoreCase))
            {
                return dev;
            }
        }

        foreach (DeviceInfo dev in devices)
        {
            if (dev.Name.Contains(clean, StringComparison.OrdinalIgnoreCase))
            {
                return dev;
            }
        }

        // Fallback seguro: usa o dispositivo padrão do SO
        return null;
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        _pcmChannel.Writer.TryComplete();
        try
        {
            _device.OnAudioProcessed -= HandleAudio;
            _device.Stop();
            _device.Dispose();
        }
        catch
        {
            // Encerramento limpo.
        }

        _engine.Dispose();
        return ValueTask.CompletedTask;
    }
}
