using System.Text.RegularExpressions;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Alignment;

/// <summary>
/// Reconhece o primeiro slide quando ele só apresenta a música (título, com ou sem o artista) e não é cantado.
/// </summary>
public static partial class TitleSlide
{
    /// <summary>Índice do slide de título, ou -1 quando o primeiro slide já é letra.</summary>
    public static int FindIndex(Song song)
    {
        ArgumentNullException.ThrowIfNull(song);
        Slide? first = song.Items.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.Text));
        return first is not null
            && song.Items.Any(s => s.Index != first.Index && !string.IsNullOrWhiteSpace(s.Text))
            && IsTitleOnly(first.Text, song)
                ? first.Index
                : -1;
    }

    private static bool IsTitleOnly(string text, Song song)
    {
        string[] title = TextNormalizer.Tokenize(Parentheses().Replace(song.Title, " "));
        List<string> remaining = [.. TextNormalizer.Tokenize(text)];
        if (title.Length == 0 || !title.All(remaining.Remove))
        {
            return false;
        }

        // Além do título, só o que o cadastro já informa. Título repetido é refrão, não apresentação.
        List<string> credits =
        [
            .. Parentheses().Matches(song.Title).SelectMany(m => TextNormalizer.Tokenize(m.Value)),
            .. TextNormalizer.Tokenize(song.Artist),
            "ministerio", "autor", "letra", "musica", "por"
        ];
        return remaining.All(credits.Remove);
    }

    [GeneratedRegex(@"[\(\[][^\)\]]*[\)\]]")]
    private static partial Regex Parentheses();
}
