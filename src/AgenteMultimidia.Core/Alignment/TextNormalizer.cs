using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AgenteMultimidia.Core.Alignment;

public static partial class TextNormalizer
{
    [GeneratedRegex(@"[^a-z0-9\s]+", RegexOptions.Compiled)]
    private static partial Regex NonAlnumRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex WhitespaceRegex();

    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string decomposed = text.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        StringBuilder sb = new(decomposed.Length);
        foreach (char ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }

        string cleaned = NonAlnumRegex().Replace(sb.ToString(), " ");
        return WhitespaceRegex().Replace(cleaned, " ").Trim();
    }

    public static string[] Tokenize(string? text)
    {
        string normalized = Normalize(text);
        return normalized.Length == 0 ? [] : normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// Similaridade normalizada entre 0.0 e 1.0 baseada em distância de Levenshtein.
    /// </summary>
    public static double SimilarityRatio(string? a, string? b)
    {
        string na = Normalize(a);
        string nb = Normalize(b);
        if (na.Length == 0 || nb.Length == 0)
        {
            return 0.0;
        }

        if (na == nb)
        {
            return 1.0;
        }

        int distance = LevenshteinDistance(na, nb);
        int maxLen = Math.Max(na.Length, nb.Length);
        return 1.0 - ((double)distance / maxLen);
    }

    /// <summary>
    /// Similaridade entre dois tokens individuais já normalizados.
    /// Tokens curtos (&lt; 4 caracteres) exigem igualdade exata para evitar ruído em artigos/preposições;
    /// palavras de 4+ caracteres aceitam pequenas variações fonéticas/STT (&gt;= 0.72).
    /// </summary>
    public static double TokenFuzzySimilarity(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
        {
            return 0.0;
        }

        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return 1.0;
        }

        if (Math.Min(a.Length, b.Length) < 4)
        {
            return 0.0;
        }

        int distance = LevenshteinDistance(a, b);
        int maxLen = Math.Max(a.Length, b.Length);
        double ratio = 1.0 - ((double)distance / maxLen);
        return ratio >= 0.72 ? ratio : 0.0;
    }

    /// <summary>
    /// Alinhamento monotônico (preservando ordem) entre sequências de tokens, tolerando
    /// 1 palavra trocada, ausente ou inserida sem dar pontuação alta a palavras soltas fora de contexto.
    /// Exige pelo menos 2 tokens alinhados e ao menos 1 palavra de conteúdo (&gt;= 4 caracteres).
    /// </summary>
    public static double OrderedTokenSimilarity(ReadOnlySpan<string> queryTokens, ReadOnlySpan<string> targetTokens)
    {
        int n = queryTokens.Length;
        int m = targetTokens.Length;
        if (n < 3 || m < 3)
        {
            return 0.0;
        }

        int stride = m + 1;
        Span<double> prevScore = stride <= 65 ? stackalloc double[stride] : new double[stride];
        Span<double> currScore = stride <= 65 ? stackalloc double[stride] : new double[stride];
        Span<int> prevMatch = stride <= 65 ? stackalloc int[stride] : new int[stride];
        Span<int> currMatch = stride <= 65 ? stackalloc int[stride] : new int[stride];
        Span<int> prevContent = stride <= 65 ? stackalloc int[stride] : new int[stride];
        Span<int> currContent = stride <= 65 ? stackalloc int[stride] : new int[stride];

        prevScore.Clear();
        prevMatch.Clear();
        prevContent.Clear();

        for (int i = 1; i <= n; i++)
        {
            currScore[0] = 0.0;
            currMatch[0] = 0;
            currContent[0] = 0;

            for (int j = 1; j <= m; j++)
            {
                double bestScore = prevScore[j];
                int bestMatches = prevMatch[j];
                int bestContent = prevContent[j];

                if (currScore[j - 1] > bestScore)
                {
                    bestScore = currScore[j - 1];
                    bestMatches = currMatch[j - 1];
                    bestContent = currContent[j - 1];
                }

                double tokSim = TokenFuzzySimilarity(queryTokens[i - 1], targetTokens[j - 1]);
                if (tokSim > 0.0)
                {
                    double diagScore = prevScore[j - 1] + tokSim;
                    if (diagScore > bestScore)
                    {
                        bestScore = diagScore;
                        bestMatches = prevMatch[j - 1] + 1;
                        bestContent = prevContent[j - 1]
                            + (Math.Max(queryTokens[i - 1].Length, targetTokens[j - 1].Length) >= 4 ? 1 : 0);
                    }
                }

                currScore[j] = bestScore;
                currMatch[j] = bestMatches;
                currContent[j] = bestContent;
            }

            currScore.CopyTo(prevScore);
            currMatch.CopyTo(prevMatch);
            currContent.CopyTo(prevContent);
        }

        int matched = prevMatch[m];
        int contentMatched = prevContent[m];
        if (matched < 2 || contentMatched < 1)
        {
            return 0.0;
        }

        int denom = Math.Max(n, m);
        return Math.Clamp(prevScore[m] / denom, 0.0, 1.0);
    }

    /// <summary>
    /// Mede o quanto <paramref name="query"/> ocorre dentro de <paramref name="target"/> (janela por palavras),
    /// combinando Levenshtein em caracteres e alinhamento ordenado de tokens com tolerância a ±1 palavra
    /// (cobrindo 1 palavra omitida, inserida ou confundida pelo STT).
    /// </summary>
    public static double PartialSimilarity(string? query, string? target)
    {
        string nq = Normalize(query);
        string nt = Normalize(target);
        if (nq.Length == 0 || nt.Length == 0)
        {
            return 0.0;
        }

        string[] qWords = nq.Split(' ');
        string[] tWords = nt.Split(' ');

        if (qWords.Length >= tWords.Length)
        {
            double direct = Math.Max(
                SimilarityRatio(nq, nt),
                OrderedTokenSimilarity(qWords, tWords));

            // Se o slide alvo é curto (>= 3 palavras) e `query` tem palavras antigas sobrando no início,
            // desliza a janela do tamanho do slide (±1) sobre `query` para não penalizar o slide curto.
            if (tWords.Length >= 3 && qWords.Length > tWords.Length)
            {
                double sliding = BestSubspanSimilarity(tWords, qWords);
                return Math.Max(direct, sliding);
            }

            return direct;
        }

        return BestSubspanSimilarity(qWords, tWords);
    }

    private static double BestSubspanSimilarity(string[] shorter, string[] longer)
    {
        double best = 0.0;
        int baseWin = shorter.Length;
        string shorterJoined = string.Join(' ', shorter);

        int minWin = baseWin >= 3 ? Math.Max(2, baseWin - 1) : baseWin;
        int maxWin = baseWin >= 3 ? Math.Min(longer.Length, baseWin + 1) : baseWin;

        for (int win = minWin; win <= maxWin; win++)
        {
            for (int start = 0; start <= longer.Length - win; start++)
            {
                string span = string.Join(' ', longer, start, win);
                double charScore = SimilarityRatio(shorterJoined, span);
                double tokScore = OrderedTokenSimilarity(shorter, longer.AsSpan(start, win));
                double score = Math.Max(charScore, tokScore);

                // Pequena penalização de 0.02 apenas quando precisou ajustar o tamanho da janela (±1)
                if (win != baseWin)
                {
                    score = Math.Max(0.0, score - 0.02);
                }

                if (score > best)
                {
                    best = score;
                    if (best >= 0.999)
                    {
                        return best;
                    }
                }
            }
        }

        return best;
    }

    public static IReadOnlyList<string> ExtractUniqueKeyterms(IEnumerable<string> texts, int limit = 80, int minLength = 4)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<string> result = [];
        foreach (string text in texts)
        {
            foreach (string word in Tokenize(text))
            {
                if (word.Length < minLength || !seen.Add(word))
                {
                    continue;
                }

                result.Add(word);
                if (result.Count >= limit)
                {
                    return result;
                }
            }
        }

        return result;
    }

    private static int LevenshteinDistance(string s, string t)
    {
        int n = s.Length;
        int m = t.Length;
        int stride = m + 1;
        Span<int> prev = stride <= 256 ? stackalloc int[stride] : new int[stride];
        Span<int> curr = stride <= 256 ? stackalloc int[stride] : new int[stride];

        for (int j = 0; j <= m; j++)
        {
            prev[j] = j;
        }

        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = s[i - 1] == t[j - 1] ? 0 : 1;
                curr[j] = Math.Min(
                    Math.Min(curr[j - 1] + 1, prev[j] + 1),
                    prev[j - 1] + cost);
            }

            curr.CopyTo(prev);
        }

        return prev[m];
    }
}
