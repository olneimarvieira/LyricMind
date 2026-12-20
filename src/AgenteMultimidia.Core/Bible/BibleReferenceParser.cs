using System.Globalization;
using System.Text.RegularExpressions;
using AgenteMultimidia.Core.Alignment;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Bible;

/// <summary>
/// Extrai referências bíblicas faladas em PT-BR com memória de contexto (livro/capítulo)
/// e ignora menções genéricas ("a Bíblia fala", "pega aquele versículo").
/// </summary>
public sealed partial class BibleReferenceParser
{
    private static readonly Dictionary<string, string> BookAliases = new(StringComparer.Ordinal)
    {
        ["genesis"] = "Gênesis", ["gn"] = "Gênesis",
        ["exodo"] = "Êxodo", ["levitico"] = "Levítico", ["numeros"] = "Números", ["deuteronomio"] = "Deuteronômio",
        ["josue"] = "Josué", ["juizes"] = "Juízes", ["rute"] = "Rute",
        ["1 samuel"] = "1 Samuel", ["primeiro samuel"] = "1 Samuel", ["primeira samuel"] = "1 Samuel",
        ["2 samuel"] = "2 Samuel", ["segundo samuel"] = "2 Samuel",
        ["1 reis"] = "1 Reis", ["2 reis"] = "2 Reis",
        ["1 cronicas"] = "1 Crônicas", ["2 cronicas"] = "2 Crônicas",
        ["esdras"] = "Esdras", ["neemias"] = "Neemias", ["ester"] = "Ester", ["jo"] = "Jó",
        ["salmo"] = "Salmos", ["salmos"] = "Salmos", ["sl"] = "Salmos",
        ["proverbios"] = "Provérbios", ["eclesiastes"] = "Eclesiastes", ["cantares"] = "Cantares",
        ["isaias"] = "Isaías", ["is"] = "Isaías",
        ["jeremias"] = "Jeremias", ["lamentacoes"] = "Lamentações", ["ezequiel"] = "Ezequiel", ["daniel"] = "Daniel",
        ["oseias"] = "Oséias", ["joel"] = "Joel", ["amos"] = "Amós", ["obadias"] = "Obadias",
        ["jonas"] = "Jonas", ["miqueias"] = "Miquéias", ["naum"] = "Naum", ["habacuque"] = "Habacuque",
        ["sofonias"] = "Sofonias", ["ageu"] = "Ageu", ["zacarias"] = "Zacarias", ["malaquias"] = "Malaquias",
        ["mateus"] = "Mateus", ["mt"] = "Mateus", ["marcos"] = "Marcos", ["lucas"] = "Lucas",
        ["joao"] = "João", ["atos"] = "Atos", ["romanos"] = "Romanos", ["rm"] = "Romanos",
        ["1 corintios"] = "1 Coríntios", ["primeira corintios"] = "1 Coríntios",
        ["2 corintios"] = "2 Coríntios", ["segunda corintios"] = "2 Coríntios",
        ["galatas"] = "Gálatas", ["efesios"] = "Efésios", ["filipenses"] = "Filipenses", ["colossenses"] = "Colossenses",
        ["1 tessalonicenses"] = "1 Tessalonicenses", ["2 tessalonicenses"] = "2 Tessalonicenses",
        ["1 timoteo"] = "1 Timóteo", ["primeira timoteo"] = "1 Timóteo",
        ["2 timoteo"] = "2 Timóteo", ["segunda timoteo"] = "2 Timóteo",
        ["tito"] = "Tito", ["filemom"] = "Filemom", ["hebreus"] = "Hebreus", ["tiago"] = "Tiago",
        ["1 pedro"] = "1 Pedro", ["primeira pedro"] = "1 Pedro",
        ["2 pedro"] = "2 Pedro", ["segunda pedro"] = "2 Pedro",
        ["1 joao"] = "1 João", ["2 joao"] = "2 João", ["3 joao"] = "3 João",
        ["judas"] = "Judas", ["apocalipse"] = "Apocalipse", ["ap"] = "Apocalipse"
    };

    private static readonly Regex FullRefRegex = BuildFullRefRegex();

    [GeneratedRegex(@"\b(?:versiculos?|versos?)\s+(\d{1,3})(?:\s*(?:a|ao|ate)\s*(\d{1,3}))?\b", RegexOptions.Compiled)]
    private static partial Regex ContextVerseRegex();

    [GeneratedRegex(@"\b(?:capitulo)\s+(\d{1,3})\b", RegexOptions.Compiled)]
    private static partial Regex ContextChapterRegex();

    [GeneratedRegex(@"\b(nvi|ara|acf|ntlh|aa|arc|nvt|kjv)\b", RegexOptions.Compiled)]
    private static partial Regex VersionRegex();

    private readonly double _contextTtlSeconds;
    private readonly string _defaultVersion;

    public BibleReferenceParser(string defaultVersion = "ARA", double contextTtlSeconds = 300.0)
    {
        _defaultVersion = defaultVersion;
        _contextTtlSeconds = contextTtlSeconds;
    }

    public string? LastBook { get; private set; }
    public int? LastChapter { get; private set; }
    private double _lastContextTs = -1e9;

    public void ClearContext()
    {
        LastBook = null;
        LastChapter = null;
    }

    public BibleReference? Parse(string transcript, double timestampSeconds)
    {
        string normalized = TextNormalizer.Normalize(transcript);
        if (normalized.Length == 0)
        {
            return null;
        }

        string version = ExtractVersion(normalized);

        // 1. Referência completa: "isaias 55", "joao 3 16", "salmos 23 versiculo 1 ao 4"
        Match full = FullRefRegex.Match(normalized);
        if (full.Success)
        {
            string alias = full.Groups["book"].Value.Trim();
            string book = BookAliases[alias];
            int chapter = int.Parse(full.Groups["chapter"].Value, CultureInfo.InvariantCulture);

            LastBook = book;
            LastChapter = chapter;
            _lastContextTs = timestampSeconds;

            if (full.Groups["verse"].Success)
            {
                int vStart = int.Parse(full.Groups["verse"].Value, CultureInfo.InvariantCulture);
                int? vEnd = full.Groups["verse_end"].Success
                    ? int.Parse(full.Groups["verse_end"].Value, CultureInfo.InvariantCulture)
                    : null;
                return new BibleReference(book, chapter, vStart, vEnd, version, ResolvedFromContext: false);
            }

            // Apenas livro + capítulo (ex.: "Isaías 55 diz assim...") — salva contexto e abre no v.1
            return new BibleReference(book, chapter, 1, null, version, ResolvedFromContext: false);
        }

        bool contextValid = LastBook is not null && (timestampSeconds - _lastContextTs) <= _contextTtlSeconds;
        if (!contextValid)
        {
            return null;
        }

        // 2. Atualização apenas de capítulo: "capítulo 56"
        Match chapMatch = ContextChapterRegex().Match(normalized);
        if (chapMatch.Success)
        {
            LastChapter = int.Parse(chapMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            _lastContextTs = timestampSeconds;
        }

        // 3. Apenas versículo no contexto ativo: "versículo 3" ou "versos 3 a 5"
        if (LastChapter is int activeChapter)
        {
            Match verseMatch = ContextVerseRegex().Match(normalized);
            if (verseMatch.Success)
            {
                _lastContextTs = timestampSeconds;
                int vStart = int.Parse(verseMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                int? vEnd = verseMatch.Groups[2].Success
                    ? int.Parse(verseMatch.Groups[2].Value, CultureInfo.InvariantCulture)
                    : null;
                return new BibleReference(LastBook!, activeChapter, vStart, vEnd, version, ResolvedFromContext: true);
            }
        }

        return null;
    }

    private string ExtractVersion(string normalized)
    {
        Match m = VersionRegex().Match(normalized);
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : _defaultVersion;
    }

    private static Regex BuildFullRefRegex()
    {
        string booksPattern = string.Join(
            '|',
            BookAliases.Keys.OrderByDescending(k => k.Length).Select(Regex.Escape));

        string pattern = $@"\b(?<book>{booksPattern})\s+(?:capitulo\s+)?(?<chapter>\d{{1,3}})(?:\s+(?:versiculos?|versos?)\s+(?<verse>\d{{1,3}})(?:\s+(?:a|ao|ate)\s+(?<verse_end>\d{{1,3}}))?|\s+(?<verse>\d{{1,3}}))?\b";
        return new Regex(pattern, RegexOptions.Compiled);
    }
}
