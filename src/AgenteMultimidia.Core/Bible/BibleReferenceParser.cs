using System.Globalization;
using System.Text.RegularExpressions;
using AgenteMultimidia.Core.Alignment;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Bible;

/// <summary>
/// Extrai referências bíblicas faladas ou digitadas em PT-BR com memória de contexto
/// em até 3 etapas (livro -> capítulo -> versículo), suporte a números por extenso (1..176),
/// livros de capítulo único, intervalos (ex.: 3:16-18 / 1 ao 4) e validação de limites de capítulo.
/// Ignora menções genéricas e evita falsos positivos em nomes próprios comuns.
/// </summary>
public sealed partial class BibleReferenceParser
{
    private static readonly Dictionary<string, string> BookAliases = new(StringComparer.Ordinal)
    {
        ["genesis"] = "Gênesis", ["gn"] = "Gênesis",
        ["exodo"] = "Êxodo", ["ex"] = "Êxodo",
        ["levitico"] = "Levítico", ["lv"] = "Levítico",
        ["numeros"] = "Números", ["nm"] = "Números",
        ["deuteronomio"] = "Deuteronômio", ["dt"] = "Deuteronômio",
        ["josue"] = "Josué", ["js"] = "Josué",
        ["juizes"] = "Juízes", ["jz"] = "Juízes",
        ["rute"] = "Rute", ["rt"] = "Rute",
        ["1 samuel"] = "1 Samuel", ["1sm"] = "1 Samuel",
        ["2 samuel"] = "2 Samuel", ["2sm"] = "2 Samuel",
        ["1 reis"] = "1 Reis", ["1rs"] = "1 Reis",
        ["2 reis"] = "2 Reis", ["2rs"] = "2 Reis",
        ["1 cronicas"] = "1 Crônicas", ["1cr"] = "1 Crônicas",
        ["2 cronicas"] = "2 Crônicas", ["2cr"] = "2 Crônicas",
        ["esdras"] = "Esdras", ["neemias"] = "Neemias", ["ester"] = "Ester",
        ["jo"] = "Jó",
        ["salmo"] = "Salmos", ["salmos"] = "Salmos", ["sl"] = "Salmos",
        ["proverbios"] = "Provérbios", ["pv"] = "Provérbios",
        ["eclesiastes"] = "Eclesiastes", ["ec"] = "Eclesiastes",
        ["cantares"] = "Cantares", ["cantares de salomao"] = "Cantares", ["cantico dos canticos"] = "Cantares",
        ["isaias"] = "Isaías", ["is"] = "Isaías",
        ["jeremias"] = "Jeremias", ["jr"] = "Jeremias",
        ["lamentacoes"] = "Lamentações", ["lamentacoes de jeremias"] = "Lamentações",
        ["ezequiel"] = "Ezequiel", ["ez"] = "Ezequiel",
        ["daniel"] = "Daniel", ["dn"] = "Daniel",
        ["oseias"] = "Oséias", ["joel"] = "Joel", ["amos"] = "Amós", ["obadias"] = "Obadias",
        ["jonas"] = "Jonas", ["miqueias"] = "Miquéias", ["naum"] = "Naum", ["habacuque"] = "Habacuque",
        ["sofonias"] = "Sofonias", ["ageu"] = "Ageu", ["zacarias"] = "Zacarias", ["malaquias"] = "Malaquias",
        ["mateus"] = "Mateus", ["mt"] = "Mateus",
        ["marcos"] = "Marcos", ["mc"] = "Marcos",
        ["lucas"] = "Lucas", ["lc"] = "Lucas",
        ["joao"] = "João", ["evangelho de joao"] = "João",
        ["atos"] = "Atos", ["atos dos apostolos"] = "Atos", ["at"] = "Atos",
        ["romanos"] = "Romanos", ["rm"] = "Romanos",
        ["1 corintios"] = "1 Coríntios", ["1co"] = "1 Coríntios",
        ["2 corintios"] = "2 Coríntios", ["2co"] = "2 Coríntios",
        ["galatas"] = "Gálatas", ["gl"] = "Gálatas",
        ["efesios"] = "Efésios", ["ef"] = "Efésios",
        ["filipenses"] = "Filipenses", ["fp"] = "Filipenses",
        ["colossenses"] = "Colossenses", ["cl"] = "Colossenses",
        ["1 tessalonicenses"] = "1 Tessalonicenses", ["1ts"] = "1 Tessalonicenses",
        ["2 tessalonicenses"] = "2 Tessalonicenses", ["2ts"] = "2 Tessalonicenses",
        ["1 timoteo"] = "1 Timóteo", ["1tm"] = "1 Timóteo",
        ["2 timoteo"] = "2 Timóteo", ["2tm"] = "2 Timóteo",
        ["tito"] = "Tito", ["filemom"] = "Filemom",
        ["hebreus"] = "Hebreus", ["hb"] = "Hebreus",
        ["tiago"] = "Tiago", ["tg"] = "Tiago",
        ["1 pedro"] = "1 Pedro", ["1pe"] = "1 Pedro",
        ["2 pedro"] = "2 Pedro", ["2pe"] = "2 Pedro",
        ["1 joao"] = "1 João", ["1jo"] = "1 João",
        ["2 joao"] = "2 João", ["2jo"] = "2 João",
        ["3 joao"] = "3 João", ["3jo"] = "3 João",
        ["judas"] = "Judas",
        ["apocalipse"] = "Apocalipse", ["ap"] = "Apocalipse"
    };

    private static readonly HashSet<string> ShortAbbrevAliases = new(StringComparer.Ordinal)
    {
        "gn", "ex", "lv", "nm", "dt", "js", "jz", "rt", "jo", "sl", "pv", "ec", "is",
        "jr", "ez", "dn", "mt", "mc", "lc", "at", "rm", "gl", "ef", "fp", "cl", "hb", "tg", "ap"
    };

    private static readonly HashSet<string> NumberedBooks = new(StringComparer.Ordinal)
    {
        "samuel", "reis", "cronicas", "corintios", "tessalonicenses", "timoteo", "pedro", "joao"
    };

    private static readonly HashSet<string> PersonNameBooks = new(StringComparer.Ordinal)
    {
        "joao", "marcos", "lucas", "mateus", "pedro", "tiago", "daniel", "rute", "ester",
        "jonas", "joel", "amos", "tito", "judas", "josue", "esdras", "neemias",
        "samuel", "jeremias", "isaias", "ezequiel", "oseias", "jo"
    };

    private static readonly HashSet<string> NonBiblicalFollowingNouns = new(StringComparer.Ordinal)
    {
        "dia", "dias", "vez", "vezes", "homem", "homens", "irmao", "irmaos", "ano", "anos",
        "hora", "horas", "coisa", "coisas", "mundo", "palavra", "palavras", "exemplo",
        "momento", "tempo", "povo", "lugar", "coracao", "passo", "passos", "caminho", "vida", "historia"
    };

    // Unidades e substantivos contáveis que, depois de um número, indicam quantidade e não capítulo
    // ("Lucas 12 anos", "Daniel 3 dias"). Substantivos no singular ficam de fora: "João 14 caminho, verdade e vida".
    private static readonly HashSet<string> CountedNouns = new(StringComparer.Ordinal)
    {
        "dias", "vezes", "homens", "mulheres", "irmaos", "irmas", "anos", "aninhos", "horas", "coisas", "palavras",
        "momentos", "passos", "minutos", "segundos", "semanas", "meses", "filhos", "filhas", "pessoas", "jovens",
        "criancas", "amigos", "reais", "mil", "milhoes", "quilos", "metros", "quilometros", "moedas", "pontos"
    };

    // Artigos, possessivos e tratamentos que, antes de um nome próprio, indicam a pessoa e não o livro.
    private static readonly HashSet<string> PersonCuesBeforeName = new(StringComparer.Ordinal)
    {
        "o", "a", "ao", "do", "da", "meu", "minha", "nosso", "seu", "sua", "filho", "filha", "irmao", "irma",
        "pastor", "pastora", "amigo", "menino", "jovem", "senhor", "e", "com", "para", "pro", "que", "chamado"
    };

    private static readonly HashSet<string> ReadingCuesBeforeBook = new(StringComparer.Ordinal)
    {
        "em", "no", "na", "livro", "evangelho", "carta", "epistola", "profeta", "texto", "leitura", "ler", "leia",
        "leiam", "lemos", "lendo", "abra", "abram", "abrir", "abrindo", "biblia", "referencia", "segundo", "conforme"
    };

    private static readonly HashSet<string> ReadingCuesAfterReference = new(StringComparer.Ordinal)
    {
        "diz", "dizem", "dizia", "fala", "afirma", "declara", "ensina", "relata", "narra", "registra", "mostra",
        "esta", "a", "do", "da", "na", "no", "nvi", "ara", "acf", "ntlh", "aa", "arc", "nvt", "kjv", "naa"
    };

    private static readonly Dictionary<string, int> UnitWords = new(StringComparer.Ordinal)
    {
        ["um"] = 1, ["uma"] = 1, ["primeiro"] = 1, ["primeira"] = 1,
        ["dois"] = 2, ["duas"] = 2, ["segundo"] = 2, ["segunda"] = 2,
        ["tres"] = 3, ["terceiro"] = 3, ["terceira"] = 3,
        ["quatro"] = 4, ["quarto"] = 4, ["quarta"] = 4,
        ["cinco"] = 5, ["quinto"] = 5, ["quinta"] = 5,
        ["seis"] = 6, ["sexto"] = 6, ["sexta"] = 6,
        ["sete"] = 7, ["setimo"] = 7, ["setima"] = 7,
        ["oito"] = 8, ["oitavo"] = 8, ["oitava"] = 8,
        ["nove"] = 9, ["nono"] = 9, ["nona"] = 9
    };

    private static readonly Dictionary<string, int> TeenWords = new(StringComparer.Ordinal)
    {
        ["dez"] = 10, ["decimo"] = 10, ["decima"] = 10,
        ["onze"] = 11, ["doze"] = 12, ["treze"] = 13,
        ["quatorze"] = 14, ["catorze"] = 14, ["quinze"] = 15,
        ["dezesseis"] = 16, ["dezessete"] = 17, ["dezoito"] = 18, ["dezenove"] = 19
    };

    private static readonly Dictionary<string, int> TensWords = new(StringComparer.Ordinal)
    {
        ["vinte"] = 20, ["trinta"] = 30, ["quarenta"] = 40, ["cinquenta"] = 50,
        ["sessenta"] = 60, ["setenta"] = 70, ["oitenta"] = 80, ["noventa"] = 90
    };

    private static readonly string[] SortedBookAliases =
        [.. BookAliases.Keys.OrderByDescending(k => k.Length)];

    private static readonly Regex FullRefRegex = BuildFullRefRegex();
    private static readonly Regex SingleChapterVerseRegex = BuildSingleChapterVerseRegex();
    private static readonly Regex BookOpeningCueRegex = BuildBookOpeningCueRegex();

    [GeneratedRegex(@"(\d{1,3})\s*:\s*(\d{1,3})\s*[-–]\s*(\d{1,3})", RegexOptions.Compiled)]
    private static partial Regex ColonRangePreRegex();

    [GeneratedRegex(@"(\d{1,3})\s*:\s*(\d{1,3})", RegexOptions.Compiled)]
    private static partial Regex ColonPreRegex();

    [GeneratedRegex(@"\b(vers[ií]culos?|versos?)\s+(\d{1,3})\s*[-–]\s*(\d{1,3})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex VerseDashRangePreRegex();

    [GeneratedRegex(@"\b([123])\s*[ªº°]\s*", RegexOptions.Compiled)]
    private static partial Regex OrdinalDigitPreRegex();

    [GeneratedRegex(@"\b(?:do\s+)?(?:versiculos?|versos?)\s+(\d{1,3})(?:\s+(?:a|ao|ate(?:\s+o)?)\s+(\d{1,3}))?\b", RegexOptions.Compiled)]
    private static partial Regex ContextVerseRegex();

    [GeneratedRegex(@"\b(?:capitulo)\s+(\d{1,3})(?!\s+(?:da\s+nossa|da\s+vida|da\s+historia|do\s+livro))\b", RegexOptions.Compiled)]
    private static partial Regex ContextChapterRegex();

    [GeneratedRegex(@"\b(nvi|ara|acf|ntlh|aa|arc|nvt|kjv)\b", RegexOptions.Compiled)]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"\bj[oó]\s+\d", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex JobDigitRegex();

    private readonly double _contextTtlSeconds;
    private readonly string _defaultVersion;

    public BibleReferenceParser(string defaultVersion = "ARA", double contextTtlSeconds = 300.0)
    {
        _defaultVersion = defaultVersion;
        _contextTtlSeconds = contextTtlSeconds;
    }

    public string? LastBook { get; private set; }
    public int? LastChapter { get; private set; }
    public double LastContextTimestampSeconds => _lastContextTs;
    private double _lastContextTs = -1e9;

    public void ClearContext()
    {
        LastBook = null;
        LastChapter = null;
        _lastContextTs = -1e9;
    }

    /// <summary>
    /// Prepara o contexto apenas com o livro (ex.: "abra no livro de Romanos") para resolver
    /// o capítulo/versículo nos trechos seguintes.
    /// </summary>
    public void PrimeBookContext(string book, double timestampSeconds)
    {
        if (string.IsNullOrWhiteSpace(book))
        {
            return;
        }

        LastBook = book;
        LastChapter = null;
        _lastContextTs = timestampSeconds;
    }

    public void SetContext(string book, int chapter, double timestampSeconds)
    {
        if (string.IsNullOrWhiteSpace(book) || !BibleCanon.IsValidChapter(book, chapter))
        {
            return;
        }

        LastBook = book;
        LastChapter = chapter;
        _lastContextTs = timestampSeconds;
    }

    public BibleReference? Parse(string transcript, double timestampSeconds)
    {
        if (string.IsNullOrWhiteSpace(transcript))
        {
            return null;
        }

        // Reinício de relógio (timestamp menor que o último contexto) expira contexto anterior da outra sessão
        if (_lastContextTs > -1e8 && timestampSeconds < _lastContextTs)
        {
            ClearContext();
        }

        string prepared = PrepareTranscript(transcript);
        if (prepared.Length == 0)
        {
            return null;
        }

        string version = ExtractVersion(prepared);

        // 1A. Livro de capítulo único com palavra "versículo" (ex.: "Judas versículo 24", "Filemom verso 6")
        Match singleChap = SingleChapterVerseRegex.Match(prepared);
        if (singleChap.Success)
        {
            string alias = singleChap.Groups["book"].Value.Trim();
            string book = BookAliases[alias];
            int vStart = int.Parse(singleChap.Groups["verse"].Value, CultureInfo.InvariantCulture);
            int? vEnd = ParseOptionalVerseEnd(singleChap.Groups["verse_end"], vStart);
            if (IsValidVerse(vStart))
            {
                LastBook = book;
                LastChapter = 1;
                _lastContextTs = timestampSeconds;
                return new BibleReference(book, 1, vStart, vEnd, version, ResolvedFromContext: false, IsImplicitVerseOne: false);
            }
        }

        // 1B. Referência completa: "isaias 55", "joao 3:16-18", "salmos 23 versiculo 1 ao 4", "romanos oito vinte e oito"
        //     Percorre todas as ocorrências: um "Lucas 12 anos" não pode esconder um "Romanos 8:28" mais adiante.
        for (Match full = FullRefRegex.Match(prepared); full.Success; full = full.NextMatch())
        {
            if (IsColloquialNumberAfterName(prepared, full))
            {
                continue;
            }

            string alias = full.Groups["book"].Value.Trim();
            if (IsAllowedAliasMatch(alias, transcript, prepared, full))
            {
                string book = BookAliases[alias];
                int firstNum = int.Parse(full.Groups["chapter"].Value, CultureInfo.InvariantCulture);

                // Livro de capítulo único citado como "Judas 24" ou "Filemom 6" (sem versículo explícito e número > 1)
                if (BibleCanon.IsSingleChapterBook(book) && !full.Groups["verse"].Success && firstNum > 1 && IsValidVerse(firstNum))
                {
                    LastBook = book;
                    LastChapter = 1;
                    _lastContextTs = timestampSeconds;
                    return new BibleReference(book, 1, firstNum, null, version, ResolvedFromContext: false, IsImplicitVerseOne: false);
                }

                if (BibleCanon.IsValidChapter(book, firstNum))
                {
                    if (full.Groups["verse"].Success)
                    {
                        int vStart = int.Parse(full.Groups["verse"].Value, CultureInfo.InvariantCulture);
                        if (IsValidVerse(vStart))
                        {
                            int? vEnd = ParseOptionalVerseEnd(full.Groups["verse_end"], vStart);
                            LastBook = book;
                            LastChapter = firstNum;
                            _lastContextTs = timestampSeconds;
                            return new BibleReference(book, firstNum, vStart, vEnd, version, ResolvedFromContext: false, IsImplicitVerseOne: false);
                        }
                    }
                    else
                    {
                        // Apenas livro + capítulo (ex.: "Isaías 55 diz assim...") — salva contexto e abre no v.1 marcando IsImplicitVerseOne=true
                        LastBook = book;
                        LastChapter = firstNum;
                        _lastContextTs = timestampSeconds;
                        return new BibleReference(book, firstNum, 1, null, version, ResolvedFromContext: false, IsImplicitVerseOne: true);
                    }
                }
            }
        }

        // 1C. Abertura explícita apenas com o livro (ex.: "abra no livro de Romanos", "vamos ler em Isaías")
        //     Prepara `LastBook` em memória sem projetar nem gerar referência prematura.
        Match bookCue = BookOpeningCueRegex.Match(prepared);
        if (bookCue.Success)
        {
            string alias = bookCue.Groups["book"].Value.Trim();
            if (!ShortAbbrevAliases.Contains(alias) && BookAliases.TryGetValue(alias, out string? primedBook))
            {
                LastBook = primedBook;
                LastChapter = BibleCanon.IsSingleChapterBook(primedBook) ? 1 : null;
                _lastContextTs = timestampSeconds;
            }
        }

        bool contextValid = LastBook is not null && (timestampSeconds - _lastContextTs) <= _contextTtlSeconds;
        if (!contextValid)
        {
            return null;
        }

        // 2. Atualização de capítulo no contexto ativo: "capítulo 56" ou "capítulo 8 versículo 28"
        bool chapterUpdatedInThisCall = false;
        Match chapMatch = ContextChapterRegex().Match(prepared);
        if (chapMatch.Success)
        {
            int parsedChapter = int.Parse(chapMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            if (BibleCanon.IsValidChapter(LastBook!, parsedChapter))
            {
                LastChapter = parsedChapter;
                _lastContextTs = timestampSeconds;
                chapterUpdatedInThisCall = true;
            }
        }

        // 3. Apenas versículo no contexto ativo: "versículo 3" ou "versos 3 a 5" ou "versículo primeiro"
        if (LastChapter is int activeChapter)
        {
            Match verseMatch = ContextVerseRegex().Match(prepared);
            if (verseMatch.Success)
            {
                int vStart = int.Parse(verseMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                if (IsValidVerse(vStart))
                {
                    _lastContextTs = timestampSeconds;
                    int? vEnd = ParseOptionalVerseEnd(verseMatch.Groups[2], vStart);
                    return new BibleReference(LastBook!, activeChapter, vStart, vEnd, version, ResolvedFromContext: true, IsImplicitVerseOne: false);
                }
            }

            // Se o capítulo foi atualizado explicitamente no contexto (ex.: "capítulo 56" após "Isaías"),
            // abre no v.1 com IsImplicitVerseOne=true de forma consistente com "Isaías 55".
            if (chapterUpdatedInThisCall)
            {
                return new BibleReference(LastBook!, activeChapter, 1, null, version, ResolvedFromContext: true, IsImplicitVerseOne: true);
            }
        }

        return null;
    }

    /// <summary>
    /// Normaliza pontuação bíblica (3:16-18, 1ª Coríntios) e converte números falados por extenso
    /// em PT-BR apenas em posições bíblicas seguras (evitando "João um dia" ou "um versículo").
    /// </summary>
    internal static string PrepareTranscript(string rawTranscript)
    {
        string pre = OrdinalDigitPreRegex().Replace(rawTranscript, "$1 ");
        pre = ColonRangePreRegex().Replace(pre, "$1 versiculo $2 a $3");
        pre = ColonPreRegex().Replace(pre, "$1 versiculo $2");
        pre = VerseDashRangePreRegex().Replace(pre, "$1 $2 a $3");

        string normalized = TextNormalizer.Normalize(pre);
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        string[] tokens = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        tokens = NormalizeOrdinalBookPrefixes(tokens);
        tokens = ConvertSpokenNumbersInBiblicalPositions(tokens);
        return string.Join(' ', tokens);
    }

    private static string[] NormalizeOrdinalBookPrefixes(string[] tokens)
    {
        List<string> result = new(tokens.Length);
        for (int i = 0; i < tokens.Length; i++)
        {
            string tok = tokens[i];
            int? ordinalPrefix = tok switch
            {
                "primeiro" or "primeira" => 1,
                "segundo" or "segunda" => 2,
                "terceiro" or "terceira" => 3,
                _ => null
            };

            if (ordinalPrefix is int ord)
            {
                // "primeira corintios", "primeira carta aos corintios", "segunda carta a timoteo"
                int lookAhead = i + 1;
                if (lookAhead < tokens.Length && tokens[lookAhead] is "carta" or "epistola" or "livro")
                {
                    lookAhead++;
                    if (lookAhead < tokens.Length && tokens[lookAhead] is "a" or "ao" or "aos" or "de")
                    {
                        lookAhead++;
                    }
                }

                if (lookAhead < tokens.Length && NumberedBooks.Contains(tokens[lookAhead])
                    && (ord <= 2 || tokens[lookAhead] == "joao"))
                {
                    result.Add(ord.ToString(CultureInfo.InvariantCulture));
                    result.Add(tokens[lookAhead]);
                    i = lookAhead;
                    continue;
                }
            }

            result.Add(tok);
        }

        return [.. result];
    }

    private static string[] ConvertSpokenNumbersInBiblicalPositions(string[] tokens)
    {
        List<string> result = new(tokens.Length);
        int i = 0;
        while (i < tokens.Length)
        {
            // Caso 1: após "capitulo", "versiculo(s)", "verso(s)"
            if (tokens[i] is "capitulo" or "versiculo" or "versiculos" or "verso" or "versos")
            {
                string keyword = tokens[i];
                result.Add(keyword);
                i++;

                if (TryParseSpokenNumber(tokens, i, out int num, out int consumed, out _))
                {
                    result.Add(num.ToString(CultureInfo.InvariantCulture));
                    i += consumed;
                    i = ConsumeOptionalRangeNumber(tokens, i, result);
                }

                continue;
            }

            // Caso 2: após nome de livro bíblico reconhecido (ex.: "salmo vinte e tres", "joao tres dezesseis")
            if (TryMatchBookAliasAt(tokens, i, out string matchedAlias, out int bookTokensCount))
            {
                for (int k = 0; k < bookTokensCount; k++)
                {
                    result.Add(tokens[i + k]);
                }

                i += bookTokensCount;

                // Se veio "capitulo" logo em seguida, deixa o Caso 1 tratar
                if (i < tokens.Length && tokens[i] == "capitulo")
                {
                    continue;
                }

                // Se já veio dígito (ex.: "joao 3 do 16 ao 18" ou "romanos 8 vinte e oito")
                if (i < tokens.Length && int.TryParse(tokens[i], out _))
                {
                    result.Add(tokens[i]);
                    i++;
                    i = ConsumeOptionalPostChapterVerse(tokens, i, result);
                    continue;
                }

                // Tenta número falado para o capítulo (com proteção contra "João um dia", "Marcos duas vezes")
                if (!ShortAbbrevAliases.Contains(matchedAlias)
                    && TryParseSpokenNumber(tokens, i, out int chapNum, out int chapConsumed, out bool isAmbiguousArticle))
                {
                    bool blockedByColloquial = IsBlockedColloquialAfterBook(matchedAlias, tokens, i, chapConsumed, isAmbiguousArticle);
                    if (!blockedByColloquial)
                    {
                        result.Add(chapNum.ToString(CultureInfo.InvariantCulture));
                        i += chapConsumed;
                        i = ConsumeOptionalPostChapterVerse(tokens, i, result);
                        continue;
                    }
                }

                continue;
            }

            result.Add(tokens[i]);
            i++;
        }

        return [.. result];
    }

    private static int ConsumeOptionalPostChapterVerse(string[] tokens, int i, List<string> result)
    {
        if (i >= tokens.Length)
        {
            return i;
        }

        // "do 16 ao 18" ou "do dezesseis ao dezoito"
        if (tokens[i] == "do")
        {
            int nextIdx = i + 1;
            if (nextIdx < tokens.Length && (int.TryParse(tokens[nextIdx], out int d1) || TryParseSpokenNumber(tokens, nextIdx, out d1, out _, out _)))
            {
                int v1Consumed = int.TryParse(tokens[nextIdx], out _) ? 1 : GetSpokenConsumed(tokens, nextIdx);
                int afterV1 = nextIdx + v1Consumed;
                if (afterV1 < tokens.Length && tokens[afterV1] is "a" or "ao" or "ate")
                {
                    result.Add("versiculo");
                    result.Add(d1.ToString(CultureInfo.InvariantCulture));
                    return ConsumeOptionalRangeNumber(tokens, afterV1, result);
                }
            }
        }

        // "versiculo ..." fica para o loop principal, mas "e <num>" (ex.: "romanos 8 e 28") ou "<num>" direto ("joao tres dezesseis")
        if (tokens[i] is "versiculo" or "versiculos" or "verso" or "versos")
        {
            return i;
        }

        if (TryParseSpokenNumber(tokens, i, out int verseNum, out int vConsumed, out bool vAmbiguous))
        {
            int afterIdx = i + vConsumed;
            bool followedByNonBiblical = afterIdx < tokens.Length && NonBiblicalFollowingNouns.Contains(tokens[afterIdx]);
            if (!vAmbiguous || !followedByNonBiblical)
            {
                result.Add("versiculo");
                result.Add(verseNum.ToString(CultureInfo.InvariantCulture));
                i += vConsumed;
                i = ConsumeOptionalRangeNumber(tokens, i, result);
            }
        }
        else if (int.TryParse(tokens[i], out _))
        {
            result.Add(tokens[i]);
            i++;
            i = ConsumeOptionalRangeNumber(tokens, i, result);
        }

        return i;
    }

    private static int ConsumeOptionalRangeNumber(string[] tokens, int i, List<string> result)
    {
        if (i >= tokens.Length || tokens[i] is not ("a" or "ao" or "ate"))
        {
            return i;
        }

        int numIdx = i + 1;
        if (tokens[i] == "ate" && numIdx < tokens.Length && tokens[numIdx] == "o")
        {
            numIdx++;
        }

        if (numIdx < tokens.Length && int.TryParse(tokens[numIdx], out _))
        {
            result.Add("a");
            result.Add(tokens[numIdx]);
            return numIdx + 1;
        }

        if (numIdx < tokens.Length && TryParseSpokenNumber(tokens, numIdx, out int endNum, out int endConsumed, out _))
        {
            result.Add("a");
            result.Add(endNum.ToString(CultureInfo.InvariantCulture));
            return numIdx + endConsumed;
        }

        return i;
    }

    private static bool IsBlockedColloquialAfterBook(
        string alias,
        string[] tokens,
        int startIndex,
        int consumed,
        bool isAmbiguousArticle)
    {
        int afterIdx = startIndex + consumed;
        string? nextTok = afterIdx < tokens.Length ? tokens[afterIdx] : null;

        if (nextTok is not null && NonBiblicalFollowingNouns.Contains(nextTok))
        {
            return true;
        }

        // Após nome próprio bíblico ("João um ...", "Marcos uma ..."), só aceita "um/uma" se seguido de versículo/número
        if (isAmbiguousArticle && PersonNameBooks.Contains(alias))
        {
            bool followedByVerseSignal = nextTok is "versiculo" or "versiculos" or "verso" or "versos"
                || (nextTok is not null && (int.TryParse(nextTok, out _) || TryParseSpokenNumber(tokens, afterIdx, out _, out _, out _)));
            if (!followedByVerseSignal)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Decide se "livro + número" é conversa comum ("meu filho Lucas 12 anos") e não referência.
    /// Quem diz "capítulo" ou "versículo" sempre é aceito. Livros que também são nomes de pessoas precisam ainda
    /// de um sinal de leitura, a não ser que a referência encerre o trecho ("... Isaías 55").
    /// </summary>
    private static bool IsColloquialNumberAfterName(string prepared, Match match)
    {
        if (match.Value.Contains("capitulo", StringComparison.Ordinal)
            || match.Value.Contains("versiculo", StringComparison.Ordinal)
            || match.Value.Contains("verso", StringComparison.Ordinal))
        {
            return false;
        }

        string[] before = prepared[..match.Index].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] after = prepared[(match.Index + match.Length)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (after.Length > 0 && CountedNouns.Contains(after[0]))
        {
            return true;
        }

        if (match.Groups["verse"].Success || !PersonNameBooks.Contains(match.Groups["book"].Value))
        {
            return false;
        }

        // Até 3 palavras antes: "abra em João 3", "no evangelho de Lucas 12", "no livro do profeta Daniel 3".
        bool cueBefore = before.TakeLast(3).Any(ReadingCuesBeforeBook.Contains);
        bool verseLater = after.Any(t => t is "capitulo" or "versiculo" or "versiculos" or "verso" or "versos");
        if (cueBefore || verseLater)
        {
            return false;
        }

        bool namesPerson = before.Length > 0 && PersonCuesBeforeName.Contains(before[^1]);
        bool cueAfter = after.Length > 0 && ReadingCuesAfterReference.Contains(after[0]);
        return namesPerson || !(after.Length == 0 || cueAfter);
    }

    private static bool TryMatchBookAliasAt(string[] tokens, int startIndex, out string alias, out int tokenCount)
    {
        // Testa janelas de 3, 2 e 1 token para pegar "1 corintios", "atos dos apostolos", "salmos", etc.
        int maxLen = Math.Min(3, tokens.Length - startIndex);
        for (int len = maxLen; len >= 1; len--)
        {
            string candidate = string.Join(' ', tokens, startIndex, len);
            if (BookAliases.ContainsKey(candidate))
            {
                alias = candidate;
                tokenCount = len;
                return true;
            }
        }

        alias = string.Empty;
        tokenCount = 0;
        return false;
    }

    private static int GetSpokenConsumed(string[] tokens, int startIndex) =>
        TryParseSpokenNumber(tokens, startIndex, out _, out int consumed, out _) ? consumed : 0;

    internal static bool TryParseSpokenNumber(
        string[] tokens,
        int startIndex,
        out int value,
        out int consumed,
        out bool isAmbiguousArticle)
    {
        value = 0;
        consumed = 0;
        isAmbiguousArticle = false;
        if (startIndex >= tokens.Length)
        {
            return false;
        }

        string first = tokens[startIndex];
        if (first == "cem")
        {
            value = 100;
            consumed = 1;
            return true;
        }

        if (first == "cento")
        {
            int idx = startIndex + 1;
            if (idx < tokens.Length && tokens[idx] == "e")
            {
                idx++;
            }

            if (TryParseUnder100(tokens, idx, out int sub, out int subConsumed) && sub > 0 && (100 + sub) <= BibleCanon.MaxVerseInBible)
            {
                value = 100 + sub;
                consumed = (idx - startIndex) + subConsumed;
                return true;
            }

            return false;
        }

        if (TryParseUnder100(tokens, startIndex, out int under, out int underConsumed))
        {
            value = under;
            consumed = underConsumed;
            isAmbiguousArticle = underConsumed == 1 && first is "um" or "uma" or "dois" or "duas";
            return true;
        }

        return false;
    }

    private static bool TryParseUnder100(string[] tokens, int startIndex, out int value, out int consumed)
    {
        value = 0;
        consumed = 0;
        if (startIndex >= tokens.Length)
        {
            return false;
        }

        string tok = tokens[startIndex];
        if (TensWords.TryGetValue(tok, out int tens))
        {
            if (startIndex + 2 < tokens.Length
                && tokens[startIndex + 1] == "e"
                && UnitWords.TryGetValue(tokens[startIndex + 2], out int unit))
            {
                value = tens + unit;
                consumed = 3;
                return true;
            }

            value = tens;
            consumed = 1;
            return true;
        }

        if (TeenWords.TryGetValue(tok, out int teen))
        {
            value = teen;
            consumed = 1;
            return true;
        }

        if (UnitWords.TryGetValue(tok, out int u))
        {
            value = u;
            consumed = 1;
            return true;
        }

        return false;
    }

    private static bool IsAllowedAliasMatch(string alias, string rawTranscript, string prepared, Match match)
    {
        if (!ShortAbbrevAliases.Contains(alias))
        {
            return true;
        }

        // Para "Jó" (livro), aceita quando havia acento "Jó" ou quando veio com "capítulo"/"versículo" ou dígito direto
        if (alias == "jo")
        {
            return rawTranscript.Contains("Jó", StringComparison.OrdinalIgnoreCase)
                || prepared[match.Index..].Contains("capitulo", StringComparison.Ordinal)
                || prepared[match.Index..].Contains("versiculo", StringComparison.Ordinal)
                || JobDigitRegex().IsMatch(rawTranscript);
        }

        // Abreviações de 2 letras (ex.: "Rm 8:28", "Sl 23", "Is 55") exigem dígito no texto original
        return Regex.IsMatch(rawTranscript, $@"\b{Regex.Escape(alias)}\.?\s+\d", RegexOptions.IgnoreCase);
    }

    private static bool IsValidVerse(int verse) =>
        verse >= 1 && verse <= BibleCanon.MaxVerseInBible;

    private static int? ParseOptionalVerseEnd(Group group, int verseStart)
    {
        if (!group.Success)
        {
            return null;
        }

        int end = int.Parse(group.Value, CultureInfo.InvariantCulture);
        return end > verseStart && end <= BibleCanon.MaxVerseInBible ? end : null;
    }

    public static string? TryExtractExplicitVersion(string? transcript)
    {
        if (string.IsNullOrWhiteSpace(transcript))
        {
            return null;
        }

        string normalized = TextNormalizer.Normalize(transcript);
        if (normalized.Contains("nova versao internacional", StringComparison.Ordinal))
        {
            return "NVI";
        }

        if (normalized.Contains("almeida revista e atualizada", StringComparison.Ordinal)
            || normalized.Contains("revista e atualizada", StringComparison.Ordinal))
        {
            return "ARA";
        }

        if (normalized.Contains("almeida corrigida fiel", StringComparison.Ordinal)
            || normalized.Contains("corrigida fiel", StringComparison.Ordinal))
        {
            return "ACF";
        }

        if (normalized.Contains("nova traducao na linguagem de hoje", StringComparison.Ordinal)
            || normalized.Contains("linguagem de hoje", StringComparison.Ordinal))
        {
            return "NTLH";
        }

        if (normalized.Contains("nova versao transformadora", StringComparison.Ordinal))
        {
            return "NVT";
        }

        if (normalized.Contains("almeida revista e corrigida", StringComparison.Ordinal)
            || normalized.Contains("revista e corrigida", StringComparison.Ordinal))
        {
            return "ARC";
        }

        if (normalized.Contains("nova almeida atualizada", StringComparison.Ordinal))
        {
            return "NAA";
        }

        Match m = VersionRegex().Match(normalized);
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
    }

    private string ExtractVersion(string normalized) =>
        TryExtractExplicitVersion(normalized) ?? _defaultVersion;

    private static Regex BuildFullRefRegex()
    {
        string booksPattern = string.Join('|', SortedBookAliases.Select(Regex.Escape));
        string pattern =
            $@"\b(?<book>{booksPattern})\s+(?:capitulo\s+)?(?<chapter>\d{{1,3}})" +
            @"(?:\s+(?:versiculos?|versos?)\s+(?<verse>\d{1,3})(?:\s+(?:a|ao|ate(?:\s+o)?)\s+(?<verse_end>\d{1,3}))?" +
            @"|\s+(?<verse>\d{1,3})(?:\s+(?:a|ao|ate(?:\s+o)?)\s+(?<verse_end>\d{1,3}))?)?\b";
        return new Regex(pattern, RegexOptions.Compiled);
    }

    private static Regex BuildSingleChapterVerseRegex()
    {
        string singleBooks = string.Join(
            '|',
            BookAliases
                .Where(kv => BibleCanon.IsSingleChapterBook(kv.Value))
                .Select(kv => kv.Key)
                .OrderByDescending(k => k.Length)
                .Select(Regex.Escape));

        string pattern =
            $@"\b(?<book>{singleBooks})\s+(?:versiculos?|versos?)\s+(?<verse>\d{{1,3}})" +
            @"(?:\s+(?:a|ao|ate(?:\s+o)?)\s+(?<verse_end>\d{1,3}))?\b";
        return new Regex(pattern, RegexOptions.Compiled);
    }

    private static Regex BuildBookOpeningCueRegex()
    {
        string fullBooks = string.Join(
            '|',
            SortedBookAliases.Where(k => !ShortAbbrevAliases.Contains(k)).Select(Regex.Escape));

        string pattern =
            $@"\b(?:livro\s+de|carta\s+(?:a|ao|aos|de)|epistola\s+(?:a|ao|aos|de)|evangelho\s+(?:de|segundo)|" +
            $@"abra(?:m)?\s+(?:em|no|na|no\s+livro\s+de)|abrir\s+(?:em|no|na|no\s+livro\s+de)|" +
            $@"leia(?:m)?\s+(?:em|no|na)|ler\s+(?:em|no|na)|texto\s+(?:em|de|no|na)|palavra\s+(?:em|de|no|na))\s+(?<book>{fullBooks})\b";
        return new Regex(pattern, RegexOptions.Compiled);
    }
}
