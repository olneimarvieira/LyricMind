using System.Diagnostics;
using System.Globalization;
using AgenteMultimidia.Infrastructure.Audio;
using AgenteMultimidia.Infrastructure.Stt;
using Avalonia;

namespace AgenteMultimidia.Desktop;

internal static class Program
{
    private const string DefaultDiagPrompt =
        "Ao romper da nova aurora ergue-se a nossa voz em paz cada passo em Teu caminho";

    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Contains("--diag", StringComparer.OrdinalIgnoreCase))
        {
            RunDiagnosticsAsync(args).GetAwaiter().GetResult();
            return;
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static string? GetArgValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static async Task RunDiagnosticsAsync(string[] args)
    {
        Console.WriteLine("=== LyricMind Native Diagnostics ===");
        Console.WriteLine($"ModelPath: {NativeWhisperSession.ResolveModelPath()}");
        Console.WriteLine($"ModelExists: {File.Exists(NativeWhisperSession.ResolveModelPath())}");

        IReadOnlyList<AudioInputDeviceInfo> devices = SoundFlowAudioCapture.ListInputDevices();
        Console.WriteLine($"Audio capture devices ({devices.Count}):");
        foreach (AudioInputDeviceInfo d in devices)
        {
            Console.WriteLine($"  - {d.Name} (IsDefault={d.IsDefault})");
        }

        try
        {
            await using SoundFlowAudioCapture cap = new(null, windowSeconds: 4.0);
            Console.WriteLine($"Opened capture device: {cap.ActiveDeviceName}");
            cap.Start();
            float[] buf = new float[16000 * 2];
            for (int i = 0; i < 4; i++)
            {
                await Task.Delay(500);
                int count = cap.CopyLatestWindow(buf, out float rms);
                Console.WriteLine($"  t={(i + 1) * 500}ms: filled={count}, currentRms={cap.CurrentRms:F6}, windowRms={rms:F6}");
            }

            cap.Stop();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"AudioCapture ERROR: {ex}");
        }

        try
        {
            await using NativeWhisperSession session = new();
            Stopwatch sw = Stopwatch.StartNew();
            await session.EnsureModelLoadedAsync(ev => Console.WriteLine($"  [whisper] {ev.Type}: {ev.Message} ({ev.LatencyMs:0}ms)"), CancellationToken.None);
            Console.WriteLine($"Model loaded in {sw.ElapsedMilliseconds}ms");

            string? wavArg = GetArgValue(args, "--wav") ?? Environment.GetEnvironmentVariable("LYRICMIND_SAMPLE_WAV");
            string? wav = !string.IsNullOrWhiteSpace(wavArg)
                ? (File.Exists(wavArg) ? wavArg : NativeWhisperSession.ResolveProjectFile(wavArg))
                : null;

            if (wav is not null)
            {
                double startSec = double.TryParse(GetArgValue(args, "--start"), CultureInfo.InvariantCulture, out double parsedStart)
                    ? parsedStart
                    : 0.0;
                double durationSec = double.TryParse(GetArgValue(args, "--duration"), CultureInfo.InvariantCulture, out double parsedDur)
                    ? parsedDur
                    : 5.0;
                string prompt = GetArgValue(args, "--prompt") ?? DefaultDiagPrompt;

                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(15));
                float[] samples = await AudioFileLibrary.LoadAsync(wav, cts.Token);
                int first = (int)Math.Clamp(startSec * AudioFileLibrary.SampleRate, 0, samples.Length);
                int last = durationSec > 0
                    ? (int)Math.Clamp(first + (durationSec * AudioFileLibrary.SampleRate), first, samples.Length)
                    : samples.Length;
                await session.RunReplayAsync(
                    new AudioReplay(samples[first..last]),
                    promptText: prompt,
                    onEvent: ev =>
                    {
                        if (ev.Type is "chunk" or "status" or "silence" or "done" or "error")
                        {
                            Console.WriteLine($"  [wav] {ev.Type} t={ev.TimestampSeconds:F1}s lat={ev.LatencyMs:0}ms text='{ev.FullText ?? ev.Text ?? ev.Message}'");
                        }
                    },
                    cancellationToken: cts.Token);
            }
            else
            {
                Console.WriteLine("  [wav] Nenhum WAV informado. Opcional: passe --wav <caminho.wav> --start 0 --duration 5 para testar transcrição de arquivo.");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Whisper ERROR: {ex}");
        }
    }
}
