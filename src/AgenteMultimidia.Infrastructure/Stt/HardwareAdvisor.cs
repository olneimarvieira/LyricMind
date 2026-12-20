using System.Runtime.InteropServices;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Infrastructure.Stt;

public sealed record HardwareRecommendation(SttProviderKind RecommendedProvider, string Summary);

public static class HardwareAdvisor
{
    public static HardwareRecommendation Evaluate()
    {
        bool isAppleSilicon = RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            && RuntimeInformation.OSArchitecture == Architecture.Arm64;
        long ramGb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024 * 1024);

        if (isAppleSilicon && ramGb >= 12)
        {
            return new HardwareRecommendation(
                SttProviderKind.WhisperLocal,
                $"Apple Silicon ({ramGb} GB RAM) detectado — Whisper local recomendado (offline, US$ 0).");
        }

        if (ramGb >= 16)
        {
            return new HardwareRecommendation(
                SttProviderKind.WhisperLocal,
                $"{ramGb} GB RAM detectados — Whisper local suportado (recomenda-se GPU NVIDIA no Windows) ou Groq.");
        }

        return new HardwareRecommendation(
            SttProviderKind.Groq,
            $"{ramGb} GB RAM detectados — recomenda-se Groq (louvor) / Deepgram (Palavra) para menor latência.");
    }
}
