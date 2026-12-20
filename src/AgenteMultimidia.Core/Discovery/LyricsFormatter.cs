using System.Text.RegularExpressions;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Discovery;

public static partial class LyricsFormatter
{
    [GeneratedRegex(@"^\s*\[([^\]]+)\]\s*$", RegexOptions.Compiled)]
    private static partial Regex SectionHeaderRegex();

    public static IReadOnlyList<Slide> Format(
        string rawLyrics,
        int maxLinesPerSlide = 4,
        Func<string, string>? llmCleaner = null)
    {
        if (string.IsNullOrWhiteSpace(rawLyrics))
        {
            return [];
        }

        string text = llmCleaner is not null ? llmCleaner(rawLyrics) : rawLyrics;
        List<Slide> slides = [];
        List<string> buffer = [];
        string? currentSection = null;

        void Flush()
        {
            if (buffer.Count == 0)
            {
                return;
            }

            for (int start = 0; start < buffer.Count; start += maxLinesPerSlide)
            {
                int count = Math.Min(maxLinesPerSlide, buffer.Count - start);
                slides.Add(new Slide(slides.Count, string.Join('\n', buffer.GetRange(start, count)), currentSection));
            }

            buffer.Clear();
        }

        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
            {
                Flush();
                continue;
            }

            Match header = SectionHeaderRegex().Match(line);
            if (header.Success)
            {
                Flush();
                currentSection = header.Groups[1].Value.Trim();
                continue;
            }

            buffer.Add(line);
        }

        Flush();
        return slides;
    }
}
