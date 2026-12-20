using AgenteMultimidia.Core.Alignment;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Discovery;

public sealed class SongIdentifier
{
    private readonly IReadOnlyList<Song> _catalog;

    public SongIdentifier(IEnumerable<Song> catalog)
    {
        _catalog = [.. catalog];
    }

    public IReadOnlyList<MatchCandidate> Identify(
        string transcript,
        int minWords = 3,
        double minScore = 0.65,
        int topK = 3)
    {
        if (TextNormalizer.Tokenize(transcript).Length < minWords)
        {
            return [];
        }

        List<MatchCandidate> candidates = [];
        foreach (Song song in _catalog)
        {
            double bestScore = 0.0;
            int bestSlide = 0;
            foreach (Slide slide in song.Items)
            {
                double score = TextNormalizer.PartialSimilarity(transcript, slide.Text);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestSlide = slide.Index;
                }
            }

            if (bestScore >= minScore)
            {
                candidates.Add(new MatchCandidate(song, Math.Round(bestScore, 4), bestSlide));
            }
        }

        return candidates
            .OrderByDescending(c => c.Score)
            .Take(topK)
            .ToList();
    }
}
