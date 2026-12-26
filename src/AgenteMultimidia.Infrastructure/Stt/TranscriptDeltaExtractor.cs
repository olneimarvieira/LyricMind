using AgenteMultimidia.Core.Alignment;

namespace AgenteMultimidia.Infrastructure.Stt;

/// <summary>
/// Deduplica janelas deslizantes sobrepostas e filtra alucinações clássicas do Whisper em silêncio.
/// </summary>
public static class TranscriptDeltaExtractor
{
    private const int MaxSungWordsPerWindow = 20;

    // Frases que ninguém canta nem prega: basta aparecerem no trecho.
    private static readonly string[] HallucinatedPhrases =
    [
        "obrigado por assistir",
        "legendas pela comunidade",
        "inscreva se no canal",
        "amara org",
        "a cidade no brasil",
        "subtitles by"
    ];

    // Palavras comuns em louvor e pregação: só são alucinação quando o trecho não tem mais nada ("[Música] [Música]").
    private static readonly HashSet<string> HallucinatedWords = new(StringComparer.Ordinal)
    {
        "tchau", "musica", "aplausos", "e", "ai"
    };

    public static bool IsHallucination(string? text)
    {
        string normalized = TextNormalizer.Normalize(text);
        if (normalized.Length < 2)
        {
            return true;
        }

        foreach (string phrase in HallucinatedPhrases)
        {
            if (normalized.Contains(phrase, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return TextNormalizer.Tokenize(normalized).All(HallucinatedWords.Contains);
    }

    /// <summary>
    /// O Whisper travou repetindo o mesmo trecho: mais palavras do que cabem numa janela de 4 s, quase todas iguais.
    /// </summary>
    public static bool IsRepetitionLoop(string? text)
    {
        string[] tokens = TextNormalizer.Tokenize(text);
        return tokens.Length > MaxSungWordsPerWindow
            && tokens.Distinct(StringComparer.Ordinal).Count() * 2 <= tokens.Length;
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

        if (overlap > 0)
        {
            int rawStart = MapTokenIndexToRawWordIndex(currRaw, overlap);
            return rawStart < currRaw.Length
                ? string.Join(' ', currRaw[rawStart..]).Trim()
                : string.Empty;
        }

        // Proteção contra tremor de 1 palavra no início da janela deslizante de 4s do Whisper:
        // se o final de `currTokens` já coincide com o final de `prevTokens`, não há palavras novas.
        int endCheck = Math.Min(3, Math.Min(prevTokens.Length, currTokens.Length));
        if (endCheck >= 2 && SuffixEquals(prevTokens, currTokens, endCheck))
        {
            return string.Empty;
        }

        // Busca âncora interna (2+ palavras consecutivas da metade final de `prevTokens` dentro de `currTokens`)
        // para extrair apenas o que realmente veio DEPOIS, sem reemitir a cauda antiga.
        int minAnchor = Math.Min(2, Math.Min(prevTokens.Length, currTokens.Length));
        int bestAnchorEndInCurr = -1;
        int bestAnchorLen = 0;
        int prevSearchStart = Math.Max(0, prevTokens.Length - Math.Max(8, currTokens.Length));
        for (int pStart = prevSearchStart; pStart <= prevTokens.Length - minAnchor; pStart++)
        {
            for (int cStart = 0; cStart <= currTokens.Length - minAnchor; cStart++)
            {
                int len = 0;
                while (pStart + len < prevTokens.Length
                    && cStart + len < currTokens.Length
                    && string.Equals(prevTokens[pStart + len], currTokens[cStart + len], StringComparison.Ordinal))
                {
                    len++;
                }

                if (len >= minAnchor && (len > bestAnchorLen || (len == bestAnchorLen && cStart + len > bestAnchorEndInCurr)))
                {
                    bestAnchorLen = len;
                    bestAnchorEndInCurr = cStart + len;
                }
            }
        }

        if (bestAnchorLen >= minAnchor)
        {
            int rawStart = MapTokenIndexToRawWordIndex(currRaw, bestAnchorEndInCurr);
            if (rawStart >= currRaw.Length)
            {
                return string.Empty;
            }

            return string.Join(' ', currRaw[rawStart..]).Trim();
        }

        // Sem sobreposição nem âncora (frase realmente nova): emite as últimas 4 palavras
        int take = Math.Min(4, currRaw.Length);
        return string.Join(' ', currRaw[^take..]).Trim();
    }

    private static int MapTokenIndexToRawWordIndex(string[] rawWords, int tokenCountToSkip)
    {
        int consumed = 0;
        for (int i = 0; i < rawWords.Length; i++)
        {
            if (consumed >= tokenCountToSkip)
            {
                return i;
            }

            consumed += TextNormalizer.Tokenize(rawWords[i]).Length;
        }

        return rawWords.Length;
    }

    private static bool SuffixEquals(string[] a, string[] b, int count)
    {
        for (int i = 1; i <= count; i++)
        {
            if (!string.Equals(a[^i], b[^i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
