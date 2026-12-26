using SoundFlow.Abstracts;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Enums;
using SoundFlow.Structs;

namespace AgenteMultimidia.Infrastructure.Audio;

/// <summary>
/// Linha do tempo de um áudio de teste. A saída de som consome <see cref="Render"/>, e a transcrição lê a mesma
/// posição, por isso pausa e saltos valem para os dois ao mesmo tempo.
/// </summary>
public sealed class AudioReplay
{
    private readonly float[] _samples;
    private readonly object _lock = new();
    private int _position;
    private int _segmentStart;
    private long _played;
    private int _seekVersion;
    private bool _isPlaying = true;

    public AudioReplay(float[] samples, double startSeconds = 0)
    {
        ArgumentNullException.ThrowIfNull(samples);
        _samples = samples;
        _position = _segmentStart = ToSample(startSeconds);
    }

    public double DurationSeconds => _samples.Length / (double)AudioFileLibrary.SampleRate;

    public double PositionSeconds
    {
        get { lock (_lock) { return _position / (double)AudioFileLibrary.SampleRate; } }
    }

    /// <summary>Tempo realmente tocado. Não anda na pausa nem volta em um salto para trás.</summary>
    public double PlayedSeconds
    {
        get { lock (_lock) { return _played / (double)AudioFileLibrary.SampleRate; } }
    }

    /// <summary>Muda a cada salto; permite descartar uma transcrição do trecho anterior.</summary>
    public int SeekVersion
    {
        get { lock (_lock) { return _seekVersion; } }
    }

    public bool HasEnded
    {
        get { lock (_lock) { return _position >= _samples.Length; } }
    }

    public bool IsPlaying
    {
        get { lock (_lock) { return _isPlaying; } }
        set { lock (_lock) { _isPlaying = value; } }
    }

    public void Seek(double seconds)
    {
        lock (_lock)
        {
            _position = _segmentStart = ToSample(seconds);
            _seekVersion++;
        }
    }

    /// <summary>Preenche o próximo bloco mono; silêncio quando pausado ou no fim.</summary>
    public void Render(Span<float> output)
    {
        lock (_lock)
        {
            int count = _isPlaying ? Math.Min(output.Length, _samples.Length - _position) : 0;
            _samples.AsSpan(_position, count).CopyTo(output);
            output[count..].Clear();
            _position += count;
            _played += count;
        }
    }

    /// <summary>Últimos segundos tocados, sem misturar com o que veio antes de um salto.</summary>
    public float[] CopyRecentWindow(int maxSamples, out int seekVersion)
    {
        lock (_lock)
        {
            seekVersion = _seekVersion;
            return _samples[Math.Max(_segmentStart, _position - maxSamples).._position];
        }
    }

    private int ToSample(double seconds) =>
        (int)Math.Clamp(seconds * AudioFileLibrary.SampleRate, 0, _samples.Length);
}

/// <summary>Toca um <see cref="AudioReplay"/> na saída padrão; sem saída de som, avança em silêncio no mesmo ritmo.</summary>
public sealed class AudioReplayOutput : IDisposable
{
    private readonly MiniAudioEngine? _engine;
    private readonly AudioPlaybackDevice? _device;
    private readonly ReplayComponent? _component;
    private readonly CancellationTokenSource _silentCts = new();

    public AudioReplayOutput(AudioReplay replay)
    {
        ArgumentNullException.ThrowIfNull(replay);
        AudioFormat format = new() { Format = SampleFormat.F32, Channels = 1, SampleRate = AudioFileLibrary.SampleRate };
        try
        {
            _engine = new MiniAudioEngine();
            _device = _engine.InitializePlaybackDevice(null, format);
            _component = new ReplayComponent(_engine, format, replay);
            _device.MasterMixer.AddComponent(_component);
            _device.Start();
            HasSound = true;
        }
        catch (Exception)
        {
            ReleaseDevice();
            _ = RunSilentClockAsync(replay, _silentCts.Token);
        }
    }

    public bool HasSound { get; }

    public void Dispose()
    {
        _silentCts.Cancel();
        _silentCts.Dispose();
        ReleaseDevice();
    }

    private void ReleaseDevice()
    {
        try
        {
            _device?.Stop();
            _device?.Dispose();
            _component?.Dispose();
        }
        catch (Exception)
        {
            // Dispositivo já removido pelo sistema: não há mais nada a liberar.
        }

        _engine?.Dispose();
    }

    private static async Task RunSilentClockAsync(AudioReplay replay, CancellationToken cancellationToken)
    {
        float[] discard = new float[AudioFileLibrary.SampleRate];
        long last = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            while (true)
            {
                await Task.Delay(40, cancellationToken).ConfigureAwait(false);
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                int count = (int)(System.Diagnostics.Stopwatch.GetElapsedTime(last, now).TotalSeconds * AudioFileLibrary.SampleRate);
                last = now;
                replay.Render(discard.AsSpan(0, Math.Min(count, discard.Length)));
            }
        }
        catch (OperationCanceledException)
        {
            // Reprodução encerrada.
        }
    }

    private sealed class ReplayComponent(AudioEngine engine, AudioFormat format, AudioReplay replay) : SoundComponent(engine, format)
    {
        public override string Name { get; set; } = "LyricMind Replay";

        protected override void GenerateAudio(Span<float> buffer, int channels) => replay.Render(buffer);
    }
}
