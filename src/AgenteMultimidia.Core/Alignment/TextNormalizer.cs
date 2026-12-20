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
    /// Mede o quanto <paramref name="query"/> ocorre dentro de <paramref name="target"/> (janela por palavras).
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
            return SimilarityRatio(nq, nt);
        }

        double best = 0.0;
        int window = qWords.Length;
        for (int start = 0; start <= tWords.Length - window; start++)
        {
            string span = string.Join(' ', tWords, start, window);
            double score = SimilarityRatio(nq, span);
            if (score > best)
            {
                best = score;
                if (best >= 0.999)
                {
                    break;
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
        int[] prev = new int[m + 1];
        int[] curr = new int[m + 1];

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

            (prev, curr) = (curr, prev);
        }

        return prev[m];
    }
}
