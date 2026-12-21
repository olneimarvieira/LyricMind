using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Alignment;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Bible;

public sealed record BibleVersionSuggestion(
    string SuggestedVersion,
    double SuggestedScore,
    string CurrentVersion,
    double CurrentScore,
    string Summary);

/// <summary>
/// Compara a leitura falada do pregador contra catálogos locais verificados de versões bíblicas
/// (quando presentes em <see cref="IBibleTextProvider"/>) e sugere outra versão apenas quando
/// houver vantagem clara e margem segura sobre a versão selecionada.
/// </summary>
public static class BibleVersionDetector
{
    public const int MinSpokenTokens = 4;
    public const double MinSuggestedScore = 0.58;
    public const double MinMarginOverCurrent = 0.14;

    public static async Task<BibleVersionSuggestion?> DetectBetterVersionAsync(
        BibleReference currentReference,
        string spokenTranscript,
        string currentVersion,
        IReadOnlyList<string> candidateVersions,
        IBibleTextProvider textProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(currentReference);
        ArgumentNullException.ThrowIfNull(candidateVersions);
        ArgumentNullException.ThrowIfNull(textProvider);

        string[] spokenTokens = TextNormalizer.Tokenize(spokenTranscript);
        if (spokenTokens.Length < MinSpokenTokens || candidateVersions.Count < 2)
        {
            return null;
        }

        string activeVersion = string.IsNullOrWhiteSpace(currentVersion)
            ? (currentReference.Version ?? "ARA")
            : currentVersion.Trim().ToUpperInvariant();

        string? bestVersion = null;
        double bestScore = 0.0;
        double currentScore = 0.0;
        int availableVersions = 0;

        foreach (string rawCandidate in candidateVersions)
        {
            if (string.IsNullOrWhiteSpace(rawCandidate))
            {
                continue;
            }

            string candidate = rawCandidate.Trim().ToUpperInvariant();
            BibleReference probe = currentReference with { Version = candidate };
            BibleTextLookupResult lookup = await textProvider.GetVerseTextAsync(probe, cancellationToken).ConfigureAwait(false);
            if (lookup.Status != BibleTextLookupStatus.Found || string.IsNullOrWhiteSpace(lookup.Text))
            {
                continue;
            }

            availableVersions++;
            double score = ComputeReadingSimilarity(spokenTokens, lookup.Text);

            if (string.Equals(candidate, activeVersion, StringComparison.OrdinalIgnoreCase))
            {
                currentScore = score;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestVersion = candidate;
            }
        }

        if (availableVersions < 2
            || bestVersion is null
            || string.Equals(bestVersion, activeVersion, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (bestScore < MinSuggestedScore || (bestScore - currentScore) < MinMarginOverCurrent)
        {
            return null;
        }

        string summary = $"Leitura mais compatível com {bestVersion} ({bestScore * 100:0}% vs. {currentScore * 100:0}% em {activeVersion}).";
        return new BibleVersionSuggestion(
            SuggestedVersion: bestVersion,
            SuggestedScore: Math.Round(bestScore, 4),
            CurrentVersion: activeVersion,
            CurrentScore: Math.Round(currentScore, 4),
            Summary: summary);
    }

    internal static double ComputeReadingSimilarity(string[] spokenTokens, string verseText)
    {
        string[] verseTokens = TextNormalizer.Tokenize(verseText);
        if (spokenTokens.Length == 0 || verseTokens.Length == 0)
        {
            return 0.0;
        }

        // Mede quanto da fala lida casa com o texto do versículo (tolerando pequenas variações de STT),
        // combinado com precisão/cobertura sobre palavras distintivas (> 2 letras).
        int matched = 0;
        foreach (string spoken in spokenTokens)
        {
            double bestWord = 0.0;
            foreach (string vt in verseTokens)
            {
                double sim = TextNormalizer.TokenFuzzySimilarity(spoken, vt);
                if (sim > bestWord)
                {
                    bestWord = sim;
                    if (bestWord >= 0.99)
                    {
                        break;
                    }
                }
            }

            if (bestWord >= 0.80)
            {
                matched++;
            }
        }

        return matched / (double)spokenTokens.Length;
    }
}
