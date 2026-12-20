using AgenteMultimidia.Core.Alignment;

namespace AgenteMultimidia.Infrastructure.Stt;

/// <summary>
/// Deduplica janelas deslizantes sobrepostas e filtra alucinações clássicas do Whisper em silêncio.
/// </summary>
public static class TranscriptDeltaExtractor
{
    private static readonly string[] Hallucinations =
    [
        "obrigado por assistir",
        "legendas pela comunidade",
        "inscreva se no canal",
        "amara org",
        "subtitles by",
        "tchau",
        "musica",
        "aplausos"
    ];

    public static bool IsHallucination(string? text)
    {
        string normalized = TextNormalizer.Normalize(text);
        if (normalized.Length < 2)
        {
            return true;
        }

        foreach (string phrase in Hallucinations)
        {
            if (normalized.Contains(phrase, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static string ExtractDelta(string previousText, string currentText)
    {
        string[] prevTokens = TextNormalizer.Tokenize(previousText);
        string[] currRaw = currentText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] currTokens = TextNormalizer.Tokenize(currentText);

        if (currTokens.Length == 0)
        {
            return string.Empty;
        }

        if (prevTokens.Length == 0)
        {
            return currentText.Trim();
        }

        int maxOverlap = Math.Min(prevTokens.Length, currTokens.Length);
        int overlap = 0;
        for (int k = maxOverlap; k >= 1; k--)
        {
            bool match = true;
            for (int i = 0; i < k; i++)
            {
                if (!string.Equals(prevTokens[prevTokens.Length - k + i], currTokens[i], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                overlap = k;
                break;
            }
        }

        if (overlap == currTokens.Length)
        {
            return string.Empty;
        }

        if (overlap > 0 && overlap < currRaw.Length)
        {
            return string.Join(' ', currRaw[overlap..]).Trim();
        }

        if (overlap > 0)
        {
            return string.Empty;
        }

        // Sem sobreposição exata (ex.: mudança de frase ou leve correção): emite as últimas 4 palavras
        int take = Math.Min(4, currRaw.Length);
        return string.Join(' ', currRaw[^take..]).Trim();
    }
}
