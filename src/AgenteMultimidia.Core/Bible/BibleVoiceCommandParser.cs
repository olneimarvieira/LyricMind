using System.Text.RegularExpressions;
using AgenteMultimidia.Core.Alignment;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Bible;

/// <summary>
/// Interpreta comandos contextuais falados pelo pregador para navegar versículos no modo Palavra
/// (ex.: "próximo versículo", "avança", "volta um versículo"), diferenciando pedidos reais de
/// frases narrativas, negadas, parciais ou contraditórias (inclusive quando divididas entre
/// `deltaText` e `fullContextText` na janela deslizante do STT).
/// </summary>
public static partial class BibleVoiceCommandParser
{
    private const int MaxVoiceSteps = 5;

    // Fillers estritamente de cortesia / direcionamento à cabine para diretivas curtas sem "versículo".
    // Intencionalmente EXCLUI "vamos", "vai", "ir", "igreja", "a", "o" para não disparar em
    // trechos parciais/narrativos como "vamos passar [por dificuldades]" ou "a igreja avança".
    private static readonly HashSet<string> ShortDirectiveFillers = new(StringComparer.Ordinal)
    {
        "por", "favor", "pode", "poderia", "ai", "la", "agora", "entao", "ta", "ok", "so",
        "projecao", "midia", "telao", "slide", "pessoal", "irmaos"
    };

    // Fillers aceitos ao redor de frases explícitas com "versículo/verso" isoladas (ex.: "irmãos, próximo versículo por favor")
    private static readonly HashSet<string> ExplicitStandaloneFillers = new(StringComparer.Ordinal)
    {
        "por", "favor", "pode", "poderia", "ai", "la", "agora", "entao", "ta", "ok", "so",
        "o", "a", "projecao", "midia", "telao", "slide", "pessoal", "irmaos", "amem"
    };

    private static readonly HashSet<string> NavigationLeadVerbs = new(StringComparer.Ordinal)
    {
        "vai", "va", "vamos", "ir", "passa", "passe", "passar", "avanca", "avance", "avancar",
        "volta", "volte", "voltar", "retorna", "retorne", "retornar", "recua", "recue",
        "pula", "pule", "pular", "coloca", "coloque", "colocar", "poe", "ponha", "bota",
        "mostra", "mostre", "mostrar", "projeta", "projete", "projetar",
        "abre", "abra", "abrir", "leia", "ler", "pode", "poderia", "joga", "muda", "mude", "segue", "siga"
    };

    private static readonly HashSet<string> PrepositionBridgeWords = new(StringComparer.Ordinal)
    {
        "para", "pro", "pra", "ao", "no", "na", "o", "a", "em", "ate", "ai", "la", "agora", "ja"
    };

    private static readonly HashSet<string> NegationTokens = new(StringComparer.Ordinal)
    {
        "nao", "nem", "nunca", "jamais", "sem"
    };

    // Palavras imediatamente anteriores que indicam menção narrativa/comentário e NÃO pedido de projeção
    private static readonly HashSet<string> NarrativePreTokens = new(StringComparer.Ordinal)
    {
        "sobre", "antes", "ha", "tem", "existe", "existir", "havia", "tinha",
        "vimos", "lemos", "disse", "falou", "escreveu", "mostrou", "explicou", "falar", "falando", "falamos",
        "trata", "tratar", "comentar", "comentando", "explicar", "explicando", "entender", "entendendo",
        "comparar", "comparando", "qual", "onde", "como", "porque", "pois"
    };

    // Palavras imediatamente posteriores que caracterizam frase declarativa sobre o versículo
    // (ex.: "o próximo versículo fala de amor", "no próximo versículo Paulo explica")
    private static readonly HashSet<string> NarrativePostTokens = new(StringComparer.Ordinal)
    {
        "fala", "diz", "mostra", "ensina", "explica", "lembra", "traz", "cita", "conta",
        "responde", "completa", "continua", "confirma", "revela", "aponta", "promete",
        "declara", "escreve", "afirma", "e", "eh", "foi", "era", "sera", "esta", "estava",
        "vai", "vem", "tem", "ha", "paulo", "pedro", "joao", "jesus", "cristo", "deus", "ele", "nos"
    };

    private static readonly HashSet<string> SelfCorrectionTokens = new(StringComparer.Ordinal)
    {
        "nao", "digo", "melhor", "desculpa", "desculpe", "perdao", "ops", "espera", "pera"
    };

    private static readonly Dictionary<string, int> StepWords = new(StringComparer.Ordinal)
    {
        ["1"] = 1, ["um"] = 1, ["uma"] = 1,
        ["2"] = 2, ["dois"] = 2, ["duas"] = 2,
        ["3"] = 3, ["tres"] = 3,
        ["4"] = 4, ["quatro"] = 4,
        ["5"] = 5, ["cinco"] = 5
    };

    private static readonly HashSet<string> BareInfinitiveCommands = new(StringComparer.Ordinal)
    {
        "avancar", "passar", "voltar", "retornar"
    };

    private static readonly HashSet<string> InfinitiveEnablers = new(StringComparer.Ordinal)
    {
        "pode", "poderia", "projecao", "midia", "telao", "slide"
    };

    [GeneratedRegex(@"\b(?:(?:proximo|seguinte)\s+(?:versiculo|verso)|(?:versiculo|verso)\s+(?:seguinte|proximo))\b", RegexOptions.Compiled)]
    private static partial Regex ExplicitNextVerseRegex();

    [GeneratedRegex(@"\b(?:avanca|avance|avancar|passa|passe|passar|pula|pule|pular|anda|ande)\s+(?:(?<n>1|2|3|4|5|um|uma|dois|duas|tres|quatro|cinco)\s+)?(?:versiculos?|versos?)\b", RegexOptions.Compiled)]
    private static partial Regex ExplicitAdvanceVersesRegex();

    [GeneratedRegex(@"\b(?:(?:versiculo|verso)\s+anterior|anterior\s+(?:versiculo|verso))\b", RegexOptions.Compiled)]
    private static partial Regex ExplicitPrevVerseRegex();

    [GeneratedRegex(@"\b(?:volta|volte|voltar|retorna|retorne|retornar|recua|recue)\s+(?:(?:para\s+o|pro|ao|no|o)\s+)?(?:(?<n>1|2|3|4|5|um|uma|dois|duas|tres|quatro|cinco)\s+)?(?:versiculos?|versos?)(?:\s+anterior)?\b", RegexOptions.Compiled)]
    private static partial Regex ExplicitBackVersesRegex();

    [GeneratedRegex(@"\b(?:avanca|avance|avancar|passa|passe|passar|volta|volte|voltar|retorna|retorne|retornar|proximo|seguinte|anterior)(?:\s+um)?\b", RegexOptions.Compiled)]
    private static partial Regex ShortDirectiveTokenRegex();

    private static readonly string[][] ShortNextPhrases =
    [
        ["avanca", "um"],
        ["avancar", "um"],
        ["avance", "um"],
        ["passa", "um"],
        ["passar", "um"],
        ["avanca"],
        ["avance"],
        ["avancar"],
        ["passa"],
        ["passe"],
        ["passar"],
        ["proximo"],
        ["seguinte"]
    ];

    private static readonly string[][] ShortPrevPhrases =
    [
        ["volta", "um"],
        ["volte", "um"],
        ["voltar", "um"],
        ["retorna", "um"],
        ["retorne", "um"],
        ["volta"],
        ["volte"],
        ["voltar"],
        ["retorna"],
        ["retorne"],
        ["anterior"]
    ];

    private sealed record CommandCandidate(
        BibleNavigationDirection Direction,
        int Steps,
        string MatchedPhrase,
        int StartTokenIndex,
        int EndTokenIndex,
        bool IsExplicitVerseCommand);

    public static BibleVoiceCommand? Parse(string? deltaText, string? fullContextText = null)
    {
        string deltaNorm = TextNormalizer.Normalize(deltaText);
        if (deltaNorm.Length == 0)
        {
            return null;
        }

        // Quando `fullContextText` está disponível, usa a cláusula final ativa (após último `. ? ! ;`)
        // para detectar negações ou contexto narrativo que começaram no tick anterior
        // (ex.: tick 1 "não há" -> tick 2 full="não há próximo versículo", delta="próximo versículo").
        string activeClauseRaw = !string.IsNullOrWhiteSpace(fullContextText)
            ? ExtractTrailingClause(fullContextText)
            : ExtractTrailingClause(deltaText!);

        string clauseNorm = TextNormalizer.Normalize(activeClauseRaw);
        if (clauseNorm.Length == 0)
        {
            clauseNorm = deltaNorm;
        }

        // Se a cláusula ativa de fullContextText NÃO contém o delta normalizado (ex.: delta veio após ponto
        // ou fullContext estava vazio/desalinhado), avalia diretamente sobre `deltaNorm`.
        bool usingFullClause = !string.Equals(clauseNorm, deltaNorm, StringComparison.Ordinal)
            && clauseNorm.Contains(deltaNorm, StringComparison.Ordinal);

        string evalText = usingFullClause ? clauseNorm : deltaNorm;
        string[] evalTokens = evalText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (evalTokens.Length == 0)
        {
            return null;
        }

        // 1. Procura todos os comandos explícitos com "versículo/verso" presentes na fala
        List<CommandCandidate> explicitHits = CollectExplicitVerseCandidates(evalText, evalTokens);

        // Quando há texto anterior no fullContext, só aceita se o comando escolhido realmente pertence ao novo `deltaNorm`
        if (explicitHits.Count > 0)
        {
            CommandCandidate? resolved = ResolveMultipleCandidates(explicitHits, evalTokens);
            if (resolved is null)
            {
                return null;
            }

            if (usingFullClause && !deltaNorm.Contains(resolved.MatchedPhrase, StringComparison.Ordinal))
            {
                return null;
            }

            if (!ValidateExplicitCandidate(resolved, evalTokens, hasEarlierOpposingCandidate: explicitHits.Count > 1))
            {
                return null;
            }

            return new BibleVoiceCommand(resolved.Direction, resolved.Steps, resolved.MatchedPhrase);
        }

        // 2. Diretivas curtas sem "versículo" ("avança", "pode passar", "volta aí", "volta um", "próximo", "anterior").
        //    Verifica múltiplas diretivas contraditórias na mesma fala (ex.: "avança e depois volta").
        List<CommandCandidate> shortHits = CollectShortDirectiveHits(evalText, evalTokens);
        if (shortHits.Count > 1)
        {
            CommandCandidate? resolvedShort = ResolveMultipleCandidates(shortHits, evalTokens);
            if (resolvedShort is null)
            {
                return null;
            }

            bool allSameDirection = shortHits.All(h => h.Direction == resolvedShort.Direction);
            if (allSameDirection)
            {
                // Mesma direção reforçada num único fôlego (ex.: "avança, avança"):
                // garante que não há negação nem palavras narrativas além das repetições + fillers, aplicando UMA única vez.
                if (evalTokens.Length <= 5 && !evalTokens.Any(NegationTokens.Contains))
                {
                    bool allCoveredOrFiller = true;
                    for (int idx = 0; idx < evalTokens.Length; idx++)
                    {
                        bool inHit = shortHits.Any(h => idx >= h.StartTokenIndex && idx < h.EndTokenIndex);
                        if (!inHit && !ShortDirectiveFillers.Contains(evalTokens[idx]))
                        {
                            allCoveredOrFiller = false;
                            break;
                        }
                    }

                    if (allCoveredOrFiller
                        && (!BareInfinitiveCommands.Contains(resolvedShort.MatchedPhrase.Split(' ')[0])
                            || evalTokens.Any(InfinitiveEnablers.Contains))
                        && (!usingFullClause || deltaNorm.Contains(resolvedShort.MatchedPhrase, StringComparison.Ordinal)))
                    {
                        return new BibleVoiceCommand(resolvedShort.Direction, 1, resolvedShort.MatchedPhrase);
                    }
                }

                return null;
            }

            // Autocorreção explícita entre direções opostas ("volta, não, avança"): valida apenas a parte posterior à correção
            string[] tailTokens = evalTokens[resolvedShort.StartTokenIndex..];
            if (tailTokens.Length <= 5
                && !IsNegatedBefore(evalTokens, resolvedShort.StartTokenIndex, allowSelfCorrectionPrefix: true)
                && IsValidShortDirectiveTokens(tailTokens, resolvedShort.Direction, out string? correctedPhrase))
            {
                if (!usingFullClause || deltaNorm.Contains(correctedPhrase!, StringComparison.Ordinal))
                {
                    return new BibleVoiceCommand(resolvedShort.Direction, 1, correctedPhrase!);
                }
            }

            return null;
        }

        // Diretiva curta isolada: exige que TODA a cláusula ativa seja curta (<= 5 tokens) e composta
        // apenas por fillers de cortesia/cabine + comando (bloqueia "vamos passar", "a igreja avança", "não volta").
        if (evalTokens.Length > 5)
        {
            return null;
        }

        if (evalTokens.Any(NegationTokens.Contains))
        {
            return null;
        }

        if (IsValidShortDirectiveTokens(evalTokens, BibleNavigationDirection.Previous, out string? prevPhrase))
        {
            return !usingFullClause || deltaNorm.Contains(prevPhrase!, StringComparison.Ordinal)
                ? new BibleVoiceCommand(BibleNavigationDirection.Previous, 1, prevPhrase!)
                : null;
        }

        if (IsValidShortDirectiveTokens(evalTokens, BibleNavigationDirection.Next, out string? nextPhrase))
        {
            return !usingFullClause || deltaNorm.Contains(nextPhrase!, StringComparison.Ordinal)
                ? new BibleVoiceCommand(BibleNavigationDirection.Next, 1, nextPhrase!)
                : null;
        }

        return null;
    }

    private static string ExtractTrailingClause(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        // Ignora pontuação terminal no fim da string e recorta após a última quebra de frase anterior
        int scanEnd = trimmed.Length - 1;
        while (scanEnd >= 0 && trimmed[scanEnd] is '.' or '?' or '!' or ';' or '…' or ' ')
        {
            scanEnd--;
        }

        if (scanEnd < 0)
        {
            return string.Empty;
        }

        int lastBreak = trimmed.LastIndexOfAny(['.', '?', '!', ';'], scanEnd);
        return lastBreak >= 0 ? trimmed[(lastBreak + 1)..(scanEnd + 1)].Trim() : trimmed[..(scanEnd + 1)].Trim();
    }

    private static List<CommandCandidate> CollectExplicitVerseCandidates(string evalText, string[] evalTokens)
    {
        List<CommandCandidate> hits = [];

        AddMatches(ExplicitBackVersesRegex(), BibleNavigationDirection.Previous, hasStepGroup: true);
        AddMatches(ExplicitPrevVerseRegex(), BibleNavigationDirection.Previous, hasStepGroup: false);
        AddMatches(ExplicitAdvanceVersesRegex(), BibleNavigationDirection.Next, hasStepGroup: true);
        AddMatches(ExplicitNextVerseRegex(), BibleNavigationDirection.Next, hasStepGroup: false);

        // Remove sobreposições (ex.: "volta para o versículo anterior" casa BackVerses e PrevVerse -> mantém o mais longo)
        List<CommandCandidate> ordered = [.. hits.OrderBy(h => h.StartTokenIndex).ThenByDescending(h => h.EndTokenIndex - h.StartTokenIndex)];
        List<CommandCandidate> deduped = [];
        foreach (CommandCandidate cand in ordered)
        {
            if (deduped.Count > 0 && cand.StartTokenIndex < deduped[^1].EndTokenIndex)
            {
                if ((cand.EndTokenIndex - cand.StartTokenIndex) > (deduped[^1].EndTokenIndex - deduped[^1].StartTokenIndex))
                {
                    deduped[^1] = cand;
                }

                continue;
            }

            deduped.Add(cand);
        }

        return deduped;

        void AddMatches(Regex regex, BibleNavigationDirection direction, bool hasStepGroup)
        {
            foreach (Match m in regex.Matches(evalText))
            {
                (int startTok, int endTok) = MapCharRangeToTokenRange(evalText, m.Index, m.Length, evalTokens.Length);
                int steps = hasStepGroup ? ParseSteps(m.Groups["n"].Value) : 1;
                hits.Add(new CommandCandidate(direction, steps, m.Value, startTok, endTok, IsExplicitVerseCommand: true));
            }
        }
    }

    private static List<CommandCandidate> CollectShortDirectiveHits(string evalText, string[] evalTokens)
    {
        List<CommandCandidate> hits = [];
        foreach (Match m in ShortDirectiveTokenRegex().Matches(evalText))
        {
            string val = m.Value;
            string first = val.Split(' ')[0];
            BibleNavigationDirection dir = first is "volta" or "volte" or "voltar" or "retorna" or "retorne" or "retornar" or "anterior"
                ? BibleNavigationDirection.Previous
                : BibleNavigationDirection.Next;
            (int startTok, int endTok) = MapCharRangeToTokenRange(evalText, m.Index, m.Length, evalTokens.Length);
            hits.Add(new CommandCandidate(dir, 1, val, startTok, endTok, IsExplicitVerseCommand: false));
        }

        return hits;
    }

    private static CommandCandidate? ResolveMultipleCandidates(List<CommandCandidate> hits, string[] evalTokens)
    {
        if (hits.Count == 1)
        {
            return hits[0];
        }

        bool hasNext = hits.Any(h => h.Direction == BibleNavigationDirection.Next);
        bool hasPrev = hits.Any(h => h.Direction == BibleNavigationDirection.Previous);

        if (hasNext && hasPrev)
        {
            // Duas ordens opostas na mesma fala: só honra a última se houver marcador explícito de autocorreção
            // entre a penúltima e a última (ex.: "volta um versículo, não, próximo versículo" / "quer dizer").
            CommandCandidate prev = hits[^2];
            CommandCandidate last = hits[^1];
            bool hasSelfCorrection = HasSelfCorrectionBetween(evalTokens, prev.EndTokenIndex, last.StartTokenIndex);
            return hasSelfCorrection ? last : null;
        }

        // Mesma direção repetida na mesma fala (ex.: "próximo versículo, pode avançar" ou "avança, avança"):
        // aplica de forma conservadora UMA única vez (mantendo steps explícitos se houver).
        return hits.OrderByDescending(h => h.Steps).ThenByDescending(h => h.EndTokenIndex - h.StartTokenIndex).First();
    }

    private static bool HasSelfCorrectionBetween(string[] tokens, int fromIdx, int toIdx)
    {
        int start = Math.Clamp(fromIdx, 0, tokens.Length);
        int end = Math.Clamp(toIdx, start, tokens.Length);
        for (int i = start; i < end; i++)
        {
            if (SelfCorrectionTokens.Contains(tokens[i]))
            {
                // Se "nao" for seguido por verbo auxiliar/existencial ("nao ha", "nao tem", "nao vamos", "nao pode"),
                // é negação da 2ª ordem, NÃO autocorreção!
                if (tokens[i] == "nao" && i + 1 < end && tokens[i + 1] is "ha" or "tem" or "existe" or "vamos" or "pode" or "precisa")
                {
                    return false;
                }

                return true;
            }

            if (tokens[i] == "quer" && i + 1 < end && tokens[i + 1] == "dizer")
            {
                return true;
            }
        }

        return false;
    }

    private static bool ValidateExplicitCandidate(
        CommandCandidate candidate,
        string[] tokens,
        bool hasEarlierOpposingCandidate)
    {
        // 1. Negação antes do comando ("não há próximo versículo", "não tem versículo anterior", "não vamos ao próximo versículo")
        if (IsNegatedBefore(tokens, candidate.StartTokenIndex, allowSelfCorrectionPrefix: hasEarlierOpposingCandidate))
        {
            return false;
        }

        // 2. Comando já contém verbo explícito de navegação ("volta um versículo", "avança dois versículos", "passa um versículo")
        string firstMatched = candidate.MatchedPhrase.Split(' ')[0];
        bool startsWithNavVerb = NavigationLeadVerbs.Contains(firstMatched);

        // Verifica janela de até 4 tokens imediatamente ANTES do comando
        int lookbackStart = Math.Max(0, candidate.StartTokenIndex - 4);
        bool hasNarrativePrefix = false;
        bool hasNavigationLead = startsWithNavVerb;

        for (int i = candidate.StartTokenIndex - 1; i >= lookbackStart; i--)
        {
            string tok = tokens[i];
            if (NarrativePreTokens.Contains(tok))
            {
                hasNarrativePrefix = true;
                break;
            }

            if (NavigationLeadVerbs.Contains(tok))
            {
                // Garante que entre o verbo de navegação ("vamos") e o comando só existam preposições/pontes
                // (ex.: "vamos para o próximo versículo" = OK; "vamos falar sobre o próximo versículo" já bateu em `falar`/`sobre` acima!)
                hasNavigationLead = true;
                break;
            }

            if (!PrepositionBridgeWords.Contains(tok))
            {
                // Token de conteúdo não-navegacional logo antes ("no" solto, "do", etc.) encerra a busca de lead
                if (tok is "do" or "da" or "dos" or "das" or "de" or "que" or "esse" or "este" or "aquele")
                {
                    hasNarrativePrefix = true;
                    break;
                }
            }
        }

        if (hasNarrativePrefix)
        {
            return false;
        }

        // 3. Se NÃO tem verbo de navegação liderando (ou seja, é "próximo versículo" / "versículo anterior" puro):
        //    - Rejeita se for seguido por verbo declarativo/sujeito narrativo ("o próximo versículo fala de amor", "no próximo versículo Paulo disse")
        //    - Rejeita se precedido por "no"/"na" sem verbo de navegação ("no versículo anterior...")
        //    - Exige que seja diretiva curta isolada (restante da cláusula composto só por fillers de cortesia/cabine).
        if (!hasNavigationLead)
        {
            if (candidate.StartTokenIndex > 0 && tokens[candidate.StartTokenIndex - 1] is "no" or "na")
            {
                return false;
            }

            if (candidate.EndTokenIndex < tokens.Length && NarrativePostTokens.Contains(tokens[candidate.EndTokenIndex]))
            {
                return false;
            }

            // Verifica que os demais tokens da cláusula são fillers de cortesia/cabine (ou autocorreção anterior)
            int nonFillerCount = 0;
            for (int i = 0; i < tokens.Length; i++)
            {
                if (i >= candidate.StartTokenIndex && i < candidate.EndTokenIndex)
                {
                    continue;
                }

                if (hasEarlierOpposingCandidate && i < candidate.StartTokenIndex)
                {
                    continue;
                }

                if (!ExplicitStandaloneFillers.Contains(tokens[i]))
                {
                    nonFillerCount++;
                }
            }

            if (nonFillerCount > 0)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsNegatedBefore(string[] tokens, int startTokenIndex, bool allowSelfCorrectionPrefix)
    {
        int lookbackStart = Math.Max(0, startTokenIndex - 4);
        for (int i = startTokenIndex - 1; i >= lookbackStart; i--)
        {
            string tok = tokens[i];
            if (!NegationTokens.Contains(tok))
            {
                continue;
            }

            // Em autocorreção explícita ("volta um versículo, não, próximo versículo"),
            // um "nao" solto imediatamente antes do 2º comando (sem "ha/tem/vamos/pode/precisa") é correção, não negação.
            if (allowSelfCorrectionPrefix && tok == "nao" && i == startTokenIndex - 1)
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static bool IsValidShortDirectiveTokens(
        string[] tokens,
        BibleNavigationDirection direction,
        out string? matchedPhrase)
    {
        string[][] phrases = direction == BibleNavigationDirection.Previous ? ShortPrevPhrases : ShortNextPhrases;
        foreach (string[] phrase in phrases)
        {
            if (phrase.Length > tokens.Length)
            {
                continue;
            }

            for (int start = 0; start <= tokens.Length - phrase.Length; start++)
            {
                bool match = true;
                for (int i = 0; i < phrase.Length; i++)
                {
                    if (!string.Equals(tokens[start + i], phrase[i], StringComparison.Ordinal))
                    {
                        match = false;
                        break;
                    }
                }

                if (!match)
                {
                    continue;
                }

                bool allOthersAreFillers = true;
                bool hasInfinitiveEnabler = false;
                for (int j = 0; j < tokens.Length; j++)
                {
                    if (j >= start && j < start + phrase.Length)
                    {
                        continue;
                    }

                    if (!ShortDirectiveFillers.Contains(tokens[j]))
                    {
                        allOthersAreFillers = false;
                        break;
                    }

                    if (InfinitiveEnablers.Contains(tokens[j]))
                    {
                        hasInfinitiveEnabler = true;
                    }
                }

                if (!allOthersAreFillers)
                {
                    continue;
                }

                // Infinitivos curtos ("passar", "voltar", "avancar", "retornar") exigem "pode"/"poderia" ou
                // endereço explícito à cabine ("mídia", "projeção", "slide") — nunca disparam em "vamos passar"!
                if (BareInfinitiveCommands.Contains(phrase[0]) && !hasInfinitiveEnabler)
                {
                    continue;
                }

                matchedPhrase = string.Join(' ', phrase);
                return true;
            }
        }

        matchedPhrase = null;
        return false;
    }

    private static (int StartTok, int EndTok) MapCharRangeToTokenRange(string normalized, int charIndex, int charLength, int totalTokens)
    {
        int startTok = 0;
        for (int i = 0; i < charIndex && i < normalized.Length; i++)
        {
            if (normalized[i] == ' ')
            {
                startTok++;
            }
        }

        int spacesInside = 0;
        int endChar = Math.Min(normalized.Length, charIndex + charLength);
        for (int i = charIndex; i < endChar; i++)
        {
            if (normalized[i] == ' ')
            {
                spacesInside++;
            }
        }

        int endTok = Math.Min(totalTokens, startTok + spacesInside + 1);
        return (startTok, endTok);
    }

    private static int ParseSteps(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 1;
        }

        return StepWords.TryGetValue(raw, out int n) ? Math.Clamp(n, 1, MaxVoiceSteps) : 1;
    }
}
