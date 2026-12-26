using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Alignment;

public sealed record SlideTrackerOptions
{
    public int WindowWords { get; init; } = 18;
    public int TailWords { get; init; } = 3;
    public int ShortRecentWords { get; init; } = 4;
    public int LongRecentWords { get; init; } = 8;
    public bool EnableAnticipation { get; init; }
    public double MinConfidence { get; init; } = 0.64;
    public double AnticipationConfidence { get; init; } = 0.72;
    public double ExactAdvanceConfidence { get; init; } = 0.74;
    public double FuzzyTailAdvanceConfidence { get; init; } = 0.76;
    public double NextOpeningAdvanceConfidence { get; init; } = 0.78;
    public double BackwardOpeningJumpConfidence { get; init; } = 0.84;
    public double JumpConfidence { get; init; } = 0.80;
    public int SingleHitJumpMinWords { get; init; } = 6;
    public double SingleHitJumpConfidence { get; init; } = 0.88;
    public double SingleHitJumpMargin { get; init; } = 0.16;
    public double ConfirmedJumpMargin { get; init; } = 0.10;
    public double RecentBackwardGuardSeconds { get; init; } = 6.0;

    /// <summary>Nota para voltar a um slide recém-cantado, menor que a de um pulo qualquer.</summary>
    public double BlockReturnConfidence { get; init; } = 0.70;
    public double BlockReturnMargin { get; init; } = 0.06;
    public int BlockReturnMaxSlides { get; init; } = 8;
    public double BlockReturnMaxSeconds { get; init; } = 60.0;

    /// <summary>Tempo em que o primeiro indício de um pulo continua valendo.</summary>
    public double PendingJumpSeconds { get; init; } = 5.0;
    public double WindowOverlapDedupeSeconds { get; init; } = 3.5;
    public double CooldownSeconds { get; init; } = 1.6;
    public double CurrentSlideBias { get; init; } = 0.08;
    public double NextSlideBias { get; init; } = 0.10;
    public double SectionJumpBias { get; init; } = 0.05;
}

public sealed record SlideTrackerState(
    int CurrentIndex,
    double LastChangeSeconds,
    double LastChunkSeconds,
    int RecentlyLeftSlideIndex,
    double RecentlyLeftSeconds,
    int PendingJumpTarget,
    int PendingJumpHits,
    double PendingJumpSeconds,
    string[] WindowSnapshot,
    int HeldWords,
    bool LastChangeWasManual);

/// <summary>
/// Alinhador em tempo real para passagem automática de slides (P0).
/// Inclui proteção contra oscilação (limpeza de janela + filtro de eco de cauda),
/// confirmação de saltos não-lineares, desempate por proximidade em slides repetidos,
/// deduplicação de janelas cumulativas e resiliência a reinício de relógio.
/// </summary>
public sealed class SlideTracker
{
    private static readonly HashSet<string> GenericTwoWordStopwords = new(StringComparer.Ordinal)
    {
        "para", "como", "mais", "isso", "esse", "essa", "este", "esta",
        "aqui", "voce", "pelo", "pela", "onde", "quem", "qual", "porque"
    };

    private const int MaxShortSlideWords = 6;

    private readonly Song _song;
    private readonly SlideTrackerOptions _options;
    private readonly Queue<string> _window = new();
    private readonly Dictionary<int, string[]> _slideTokens = [];
    private readonly List<SlideOpeningIndexEntry> _uniqueOpenings = [];
    private readonly Dictionary<(int From, int To), double> _learnedTransitionPriors = [];
    private readonly int _titleSlideIndex;
    private double _lastChangeSeconds = -1e9;
    private double _lastChunkSeconds = -1e9;
    private int _recentlyLeftSlideIndex = -1;
    private double _recentlyLeftSeconds = -1e9;
    private int _pendingJumpTarget = -1;
    private int _pendingJumpHits;
    private double _pendingJumpSeconds = -1e9;

    // Quando cada slide foi deixado pela última vez: repetir um bloco (ponte, refrão) volta a um slide recém-cantado.
    private readonly Dictionary<int, double> _leftAtSeconds = [];

    // Últimas palavras de `_window` que chegaram durante o cooldown e ainda não passaram pela avaliação completa.
    private int _heldWords;
    private bool _lastChangeWasManual;

    public SlideTracker(Song song, SlideTrackerOptions? options = null, int startIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(song);
        if (song.Items.Count == 0)
        {
            throw new ArgumentException("A música precisa ter pelo menos um slide.", nameof(song));
        }

        _song = song;
        _options = options ?? new SlideTrackerOptions();
        CurrentIndex = Math.Clamp(startIndex, 0, song.Items.Count - 1);
        _titleSlideIndex = TitleSlide.FindIndex(song);

        foreach (Slide slide in song.Items)
        {
            _slideTokens[slide.Index] = TextNormalizer.Tokenize(SungText(slide));
        }

        BuildUniqueOpeningIndex();
    }

    public int CurrentIndex { get; private set; }

    /// <summary>Há palavras ouvidas durante o cooldown à espera de <see cref="ReevaluateHeldWords"/>.</summary>
    public bool HasHeldWords => _heldWords > 0;

    public Song Song => _song;

    /// <summary>
    /// Aplica pesos de transição aprendidos pela igreja (ex.: carregados do SQLite local).
    /// Cada valor é rigidamente limitado a <see cref="SongTransitionWeights.MaxLearnedBonus"/> (+0.06).
    /// </summary>
    public void SetTransitionPriors(IReadOnlyDictionary<(int FromIndex, int ToIndex), double>? priors)
    {
        _learnedTransitionPriors.Clear();
        if (priors is null)
        {
            return;
        }

        foreach (((int from, int to), double bonus) in priors)
        {
            // O que foi aprendido quando o título ainda era confundido com a letra não vale.
            if (from == _titleSlideIndex || to == _titleSlideIndex)
            {
                continue;
            }

            if (from >= 0 && from < _song.Items.Count && to >= 0 && to < _song.Items.Count && from != to)
            {
                double clamped = Math.Clamp(bonus, 0.0, SongTransitionWeights.MaxLearnedBonus);
                if (clamped > 0.0)
                {
                    _learnedTransitionPriors[(from, to)] = clamped;
                }
            }
        }
    }

    // O slide que só traz o título não é cantado: sem letra, ele nunca vence o refrão que começa com o mesmo texto.
    private string SungText(Slide slide) => slide.Index == _titleSlideIndex ? string.Empty : slide.Text;

    private double GetLearnedTransitionBonus(int fromIndex, int toIndex) =>
        _learnedTransitionPriors.TryGetValue((fromIndex, toIndex), out double bonus) ? bonus : 0.0;

    public SlideTrackerState CaptureState() =>
        new(
            CurrentIndex,
            _lastChangeSeconds,
            _lastChunkSeconds,
            _recentlyLeftSlideIndex,
            _recentlyLeftSeconds,
            _pendingJumpTarget,
            _pendingJumpHits,
            _pendingJumpSeconds,
            [.. _window],
            _heldWords,
            _lastChangeWasManual);

    public void RestoreState(SlideTrackerState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        CurrentIndex = Math.Clamp(state.CurrentIndex, 0, _song.Items.Count - 1);
        _lastChangeSeconds = state.LastChangeSeconds;
        _lastChunkSeconds = state.LastChunkSeconds;
        _recentlyLeftSlideIndex = state.RecentlyLeftSlideIndex;
        _recentlyLeftSeconds = state.RecentlyLeftSeconds;
        _pendingJumpTarget = state.PendingJumpTarget;
        _pendingJumpHits = state.PendingJumpHits;
        _pendingJumpSeconds = state.PendingJumpSeconds;
        _heldWords = state.HeldWords;
        _lastChangeWasManual = state.LastChangeWasManual;
        _window.Clear();
        foreach (string word in state.WindowSnapshot)
        {
            _window.Enqueue(word);
        }
    }

    public void SetCurrentIndex(int index, double? timestampSeconds = null)
    {
        int clamped = Math.Clamp(index, 0, _song.Items.Count - 1);
        if (clamped != CurrentIndex)
        {
            _recentlyLeftSlideIndex = CurrentIndex;
            _recentlyLeftSeconds = timestampSeconds ?? _lastChunkSeconds;
            _leftAtSeconds[CurrentIndex] = _recentlyLeftSeconds;
        }

        CurrentIndex = clamped;
        ClearPendingJump();
        if (timestampSeconds.HasValue)
        {
            _lastChangeSeconds = timestampSeconds.Value;
            _lastChangeWasManual = true;
        }
    }

    public void ResetWindow()
    {
        _window.Clear();
        _heldWords = 0;
        ClearPendingJump();
    }

    /// <summary>
    /// Reinicia marcas temporais dependentes da sessão (ex.: ao reiniciar microfone/replay com relógio em 0s),
    /// evitando cooldown preso quando o novo relógio é menor que o timestamp da sessão anterior.
    /// </summary>
    public void ResetTiming()
    {
        _lastChangeSeconds = -1e9;
        _lastChunkSeconds = -1e9;
        _recentlyLeftSlideIndex = -1;
        _recentlyLeftSeconds = -1e9;
        _leftAtSeconds.Clear();
        _heldWords = 0;
        ClearPendingJump();
    }

    public AlignmentDecision Update(TranscriptChunk chunk, bool isRecoverySearch = false)
    {
        string[] incomingTokens = TextNormalizer.Tokenize(chunk.Text);
        if (incomingTokens.Length == 0)
        {
            return new AlignmentDecision(AlignmentAction.Hold, CurrentIndex, CurrentIndex, 0.0, "Trecho vazio");
        }

        // Detecta reinício de relógio (ex.: microfone/WAV reiniciado em 0.0s) para nunca travar em cooldown prolongado.
        if ((_lastChangeSeconds > -1e8 && chunk.TimestampSeconds < _lastChangeSeconds)
            || (_lastChunkSeconds > -1e8 && chunk.TimestampSeconds < _lastChunkSeconds))
        {
            ResetTiming();
        }

        bool inCooldown = _lastChangeSeconds > -1e8
            && (chunk.TimestampSeconds - _lastChangeSeconds) < _options.CooldownSeconds;

        // Durante cooldown imediatamente após trocar de slide, descarta eco atrasado da janela do slide recém-deixado
        // para não envenenar `_window` nem puxar o tracker de volta (ex.: oscilação 4 -> 5 -> 4).
        if (inCooldown && IsLaggingEchoOfPreviousSlide(incomingTokens))
        {
            _lastChunkSeconds = chunk.TimestampSeconds;
            return new AlignmentDecision(
                AlignmentAction.Hold,
                CurrentIndex,
                CurrentIndex,
                0.0,
                "Em cooldown (eco do slide anterior ignorado)") { IsCooldownHold = true };
        }

        bool withinOverlapWindow = _lastChunkSeconds > -1e8
            && (chunk.TimestampSeconds - _lastChunkSeconds) <= _options.WindowOverlapDedupeSeconds;
        int overlapCount = withinOverlapWindow ? ComputeWindowOverlap(incomingTokens) : 0;
        string[] freshTokens = overlapCount > 0 ? incomingTokens[overlapCount..] : incomingTokens;

        foreach (string word in freshTokens)
        {
            _window.Enqueue(word);
            while (_window.Count > _options.WindowWords)
            {
                _window.Dequeue();
            }
        }

        _lastChunkSeconds = chunk.TimestampSeconds;
        string[] windowWords = [.. _window];

        if (inCooldown)
        {
            _heldWords = Math.Min(_heldWords + freshTokens.Length, windowWords.Length);

            // Se a troca anterior saiu atrasada, o cantor já pode estar entrando no próximo slide: avançar é permitido.
            // Retornos e saltos esperam o fim do cooldown, e uma escolha manual do operador nunca é desfeita aqui.
            if (!_lastChangeWasManual && TryAdvanceDuringCooldown(windowWords, chunk.TimestampSeconds) is { } advance)
            {
                return advance;
            }

            double cooldownConfidence = windowWords.Length > 0
                ? EvaluateCurrentSlideRawScore(windowWords)
                : 0.0;
            return new AlignmentDecision(
                AlignmentAction.Hold,
                CurrentIndex,
                CurrentIndex,
                Math.Round(cooldownConfidence, 4),
                "Em cooldown após troca recente") { IsCooldownHold = true };
        }

        // O que chegou durante o cooldown também conta como evidência nova.
        int unevaluated = Math.Min(_heldWords + freshTokens.Length, windowWords.Length);
        _heldWords = 0;
        return Evaluate(windowWords, windowWords[^unevaluated..], chunk.TimestampSeconds, isRecoverySearch);
    }

    /// <summary>
    /// Reavalia, sem esperar palavras novas, o que foi ouvido durante o cooldown.
    /// Devolve <c>null</c> quando não há nada retido, o cooldown ainda vale ou o trecho já ficou velho.
    /// </summary>
    public AlignmentDecision? ReevaluateHeldWords(double timestampSeconds)
    {
        if (_heldWords == 0
            || timestampSeconds < _lastChunkSeconds
            || (timestampSeconds - _lastChangeSeconds) < _options.CooldownSeconds)
        {
            return null;
        }

        string[] windowWords = [.. _window];
        int held = Math.Min(_heldWords, windowWords.Length);
        _heldWords = 0;
        return (timestampSeconds - _lastChunkSeconds) > _options.WindowOverlapDedupeSeconds
            ? null
            : Evaluate(windowWords, windowWords[^held..], timestampSeconds, isRecoverySearch: false);
    }

    private AlignmentDecision? TryAdvanceDuringCooldown(string[] windowWords, double timestampSeconds)
    {
        if (CurrentIndex + 1 >= _song.Items.Count || _heldWords == 0 || windowWords.Length < 2)
        {
            return null;
        }

        string[] heldTokens = windowWords[^_heldWords..];
        double opening = ComputeNextSlideOpeningScore(windowWords, heldTokens, out double currentConflict);
        if (opening >= _options.NextOpeningAdvanceConfidence
            && (opening - currentConflict) >= 0.20
            && (opening - SimilarityToRecentlyLeftSlide(windowWords)) >= 0.20)
        {
            return CommitTransition(
                AlignmentAction.Advance,
                CurrentIndex + 1,
                timestampSeconds,
                Math.Round(opening, 4),
                "Início do próximo slide detectado logo após a troca anterior");
        }

        if (_options.EnableAnticipation && MatchesNextSlideFirstWords(windowWords, heldTokens) is double firstWords and > 0.0)
        {
            return CommitTransition(
                AlignmentAction.Advance,
                CurrentIndex + 1,
                timestampSeconds,
                Math.Round(firstWords, 4),
                "Primeiras palavras do próximo slide logo após a troca anterior");
        }

        if (TryMatchRecentlySungOpening(windowWords, heldTokens, timestampSeconds, out int repeated, out double repeatedScore))
        {
            return CommitTransition(
                AlignmentAction.Jump,
                repeated,
                timestampSeconds,
                Math.Round(repeatedScore, 4),
                $"Bloco repetido logo após a troca anterior: volta ao slide {repeated}");
        }

        // Só um slide muito curto pode ter sido cantado até o fim dentro do cooldown.
        if (_slideTokens[CurrentIndex].Length <= MaxShortSlideWords
            && EvaluateCurrentSlideRawScore(windowWords) >= 0.55
            && SimilarityToRecentlyLeftSlide(windowWords) < 0.55)
        {
            double tail = ComputeTailMatchScore(windowWords, heldTokens, requireUniqueInSlide: true);
            if (tail >= (_options.EnableAnticipation ? _options.AnticipationConfidence : 0.86))
            {
                return CommitTransition(
                    AlignmentAction.Advance,
                    CurrentIndex + 1,
                    timestampSeconds,
                    Math.Round(tail, 4),
                    "Fim do slide curto concluído logo após a troca anterior");
            }
        }

        // O trecho pode já ter passado das primeiras palavras do próximo slide. Aqui o viés de posição não conta.
        SlideRanking ranking = ScoreSlides(windowWords, ignorePositionalBias: true);
        double nextScore = ranking.RawScores[CurrentIndex + 1];

        // Duas palavras só bastam quando são longas e batem quase exatamente.
        double requiredScore = windowWords.Length >= 3 ? _options.ExactAdvanceConfidence
            : windowWords.Sum(w => w.Length) >= 8 ? 0.95
            : double.MaxValue;
        if (nextScore >= requiredScore
            && ranking.RawScores.All(s => s.Key == CurrentIndex + 1 || nextScore - s.Value >= 0.20))
        {
            return CommitTransition(
                AlignmentAction.Advance,
                CurrentIndex + 1,
                timestampSeconds,
                Math.Round(nextScore, 4),
                "Próximo slide reconhecido logo após a troca anterior",
                ranking.ClampedScores);
        }

        return null;
    }

    // Protege refrões repetidos: o eco do slide recém-deixado pode ser igual ao início do próximo.
    private double SimilarityToRecentlyLeftSlide(string[] windowWords)
    {
        if (_recentlyLeftSlideIndex < 0 || _recentlyLeftSlideIndex >= _song.Items.Count)
        {
            return 0.0;
        }

        string tail = string.Join(' ', windowWords[^Math.Min(5, windowWords.Length)..]);
        return TextNormalizer.PartialSimilarity(tail, SungText(_song.Items[_recentlyLeftSlideIndex]));
    }

    private AlignmentDecision Evaluate(string[] windowWords, string[] freshTokens, double timestampSeconds, bool isRecoverySearch)
    {
        bool hasFreshWords = freshTokens.Length > 0;

        // 1. Pontuação combinando cauda longa (8) e cauda curta (4), sem deixar Clamp(1.0) destruir desempates.
        //    Em modo de recuperação global (`isRecoverySearch`, quando o texto foi ocultado por descompasso F9),
        //    zera o viés posicional do slide antigo para reencontrar livremente qualquer slide da música.
        bool hasNext = CurrentIndex + 1 < _song.Items.Count;
        SlideRanking ranking = ScoreSlides(windowWords, ignorePositionalBias: isRecoverySearch);
        double currentScore = ranking.ClampedScores[CurrentIndex];
        double currentRaw = ranking.RawScores[CurrentIndex];
        double nextRaw = hasNext ? ranking.RawScores[CurrentIndex + 1] : 0.0;

        // 1B. Recuperação Global (F9 ativo por descompasso/pausa):
        //     Se o texto está oculto e a voz reencontra claramente qualquer slide da música com margem sólida,
        //     salta diretamente em 1 único chunk para o slide correto antes de reexibir o texto.
        if (isRecoverySearch && hasFreshWords && windowWords.Length >= 3)
        {
            double secondBestRaw = 0.0;
            foreach ((int idx, double score) in ranking.RawScores)
            {
                if (idx != ranking.BestIndex && score > secondBestRaw)
                {
                    secondBestRaw = score;
                }
            }

            if (ranking.BestIndex != CurrentIndex
                && ranking.BestRawScore >= 0.76
                && (ranking.BestRawScore - secondBestRaw) >= 0.14)
            {
                return CommitTransition(
                    AlignmentAction.Jump,
                    ranking.BestIndex,
                    timestampSeconds,
                    ranking.BestClampedScore,
                    $"Recuperação global: slide {ranking.BestIndex + 1} reencontrado",
                    ranking.ClampedScores);
            }
        }

        // 2. Antecipação inteligente no fim do slide atual (ativa quando Modo Exato está desligado):
        //    - Dispara no fim real do slide (exato/fuzzy) OU na penúltima cláusula (últimas 3 palavras antes da última)
        //      em slides de 7+ palavras, desde que o cantor já esteja firmemente no slide atual (`currentRaw >= 0.58`)
        //      e o trecho não se repita no meio do slide — compensando a latência do Whisper sem cortar a frase no meio.
        if (hasNext && _options.EnableAnticipation && hasFreshWords && windowWords.Length >= 3)
        {
            double antScore = ComputeTailMatchScore(windowWords, freshTokens, requireUniqueInSlide: true);
            if (antScore >= _options.AnticipationConfidence && currentRaw >= 0.50)
            {
                return CommitTransition(
                    AlignmentAction.Advance,
                    CurrentIndex + 1,
                    timestampSeconds,
                    Math.Round(antScore, 4),
                    $"Antecipação no fim do slide {CurrentIndex}",
                    ranking.ClampedScores);
            }

            if (currentRaw >= 0.58)
            {
                double penultimateScore = ComputePenultimateAnticipationScore(windowWords, freshTokens);
                if (penultimateScore >= 0.84)
                {
                    return CommitTransition(
                        AlignmentAction.Advance,
                        CurrentIndex + 1,
                        timestampSeconds,
                        Math.Round(penultimateScore, 4),
                        $"Antecipação na cláusula final do slide {CurrentIndex}",
                        ranking.ClampedScores);
                }

                double fuzzyEnd = ComputeFuzzyEndingMatchScore(windowWords, freshTokens, requireUniqueInSlide: true);
                if (fuzzyEnd >= _options.FuzzyTailAdvanceConfidence)
                {
                    return CommitTransition(
                        AlignmentAction.Advance,
                        CurrentIndex + 1,
                        timestampSeconds,
                        Math.Round(fuzzyEnd, 4),
                        $"Fim do slide {CurrentIndex} concluído por similaridade",
                        ranking.ClampedScores);
                }
            }
        }

        // No Modo Exato, avança ao concluir o fim do slide atual apenas com evidência nova,
        // correspondência real no slide atual e cauda não ambígua dentro do mesmo slide.
        // Aceita tanto cauda exata (>= 0.86) quanto alinhamento ordenado de cauda tolerando
        // 1 palavra trocada, omitida ou inserida pelo STT (>= FuzzyTailAdvanceConfidence).
        if (hasNext && !_options.EnableAnticipation && hasFreshWords && windowWords.Length >= 3 && currentRaw >= 0.55)
        {
            double exactTail = ComputeTailMatchScore(windowWords, freshTokens, requireUniqueInSlide: true);
            if (exactTail >= 0.86)
            {
                return CommitTransition(
                    AlignmentAction.Advance,
                    CurrentIndex + 1,
                    timestampSeconds,
                    Math.Round(exactTail, 4),
                    $"Fim exato do slide {CurrentIndex} concluído",
                    ranking.ClampedScores);
            }

            double fuzzyEnd = ComputeFuzzyEndingMatchScore(windowWords, freshTokens, requireUniqueInSlide: true);
            if (fuzzyEnd >= _options.FuzzyTailAdvanceConfidence)
            {
                return CommitTransition(
                    AlignmentAction.Advance,
                    CurrentIndex + 1,
                    timestampSeconds,
                    Math.Round(fuzzyEnd, 4),
                    $"Fim do slide {CurrentIndex} concluído por similaridade",
                    ranking.ClampedScores);
            }
        }

        // 2B. Detecção rápida do início do PRÓXIMO slide (`CurrentIndex + 1`) quando a janela ainda mistura
        //     palavras finais do slide atual com as primeiras 3-5 palavras do próximo (mesmo com 1 palavra trocada/omitida).
        //     Só atua para `CurrentIndex + 1`, exigindo margem clara sobre o slide atual para não disparar em slides parecidos.
        if (hasNext && hasFreshWords && windowWords.Length >= 3)
        {
            double nextOpening = ComputeNextSlideOpeningScore(windowWords, freshTokens, out double currentTailConflict);
            if (nextOpening >= _options.NextOpeningAdvanceConfidence
                && (nextOpening - currentTailConflict) >= 0.20)
            {
                return CommitTransition(
                    AlignmentAction.Advance,
                    CurrentIndex + 1,
                    timestampSeconds,
                    Math.Round(nextOpening, 4),
                    "Início do próximo slide detectado por similaridade",
                    ranking.ClampedScores);
            }
        }

        // 2B'. O próximo slide é o destino presumido: bastam as duas primeiras palavras dele, no fim do que foi ouvido,
        //      se elas não fizerem parte do slide atual nem do que acabou de sair.
        if (hasNext && _options.EnableAnticipation && hasFreshWords
            && MatchesNextSlideFirstWords(windowWords, freshTokens) is double firstWords and > 0.0)
        {
            return CommitTransition(
                AlignmentAction.Advance,
                CurrentIndex + 1,
                timestampSeconds,
                Math.Round(firstWords, 4),
                "Primeiras palavras do próximo slide",
                ranking.ClampedScores);
        }

        // 2B''. Repetição de um bloco (ponte, refrão): as primeiras palavras de um slide recém-cantado.
        if (hasFreshWords && TryMatchRecentlySungOpening(windowWords, freshTokens, timestampSeconds, out int repeated, out double repeatedScore))
        {
            return CommitTransition(
                AlignmentAction.Jump,
                repeated,
                timestampSeconds,
                Math.Round(repeatedScore, 4),
                $"Bloco repetido: volta ao slide {repeated}",
                ranking.ClampedScores);
        }

        // 2C. Via expressa de retorno pelo início pré-indexado de slide anterior (`target < CurrentIndex`):
        //     Roda ANTES da checagem de `ranking.BestIndex == CurrentIndex` para que palavras remanescentes
        //     do slide atual em `_window` não segurem o retorno por 1 tick extra.
        //     Suporta aberturas únicas (2 palavras fortes em alvos estruturais/aprendidos, 3 palavras fortes ou 4 palavras)
        //     e, no modo antecipação, também refrões repetidos (voltando ao exemplar anterior mais próximo).
        if (hasFreshWords && windowWords.Length >= (_options.EnableAnticipation ? 2 : 3)
            && TryMatchBackwardUniqueOpening(windowWords, freshTokens, timestampSeconds, out int fastReturnTarget, out double fastReturnScore))
        {
            return CommitTransition(
                AlignmentAction.Jump,
                fastReturnTarget,
                timestampSeconds,
                Math.Round(fastReturnScore, 4),
                $"Retorno rápido pelo início do slide {fastReturnTarget}",
                ranking.ClampedScores);
        }

        if (ranking.BestClampedScore < _options.MinConfidence)
        {
            ExpirePendingJump(timestampSeconds);
            return new AlignmentDecision(
                AlignmentAction.Hold,
                CurrentIndex,
                CurrentIndex,
                ranking.BestClampedScore,
                "Confiança baixa (possível espontâneo/ministração)",
                ranking.ClampedScores);
        }

        if (ranking.BestIndex == CurrentIndex)
        {
            ClearPendingJump();
            return new AlignmentDecision(
                AlignmentAction.Hold,
                CurrentIndex,
                CurrentIndex,
                ranking.BestClampedScore,
                "Permanece no slide atual",
                ranking.ClampedScores);
        }

        // 3. Avanço direto para o próximo slide (exige margem clara sobre o slide atual no modo exato)
        double minNextScore = _options.EnableAnticipation ? _options.MinConfidence : _options.ExactAdvanceConfidence;
        double minNextMargin = _options.EnableAnticipation ? 0.0 : 0.06;
        if (ranking.BestIndex == CurrentIndex + 1
            && ranking.BestClampedScore >= minNextScore
            && (ranking.BestRankedScore - ranking.CurrentRankedScore) >= minNextMargin)
        {
            return CommitTransition(
                AlignmentAction.Advance,
                ranking.BestIndex,
                timestampSeconds,
                ranking.BestClampedScore,
                "Início do próximo slide detectado",
                ranking.ClampedScores);
        }

        // 4. Pulo não-linear (ex.: volta ao refrão ou ponte):
        //    - Exige evidência longa e inequívoca para salto em 1 único chunk, OU 2 chunks consistentes para o mesmo slide.
        //    - Protege contra retorno imediato ao slide recém-deixado em 1 único trecho.
        bool isRecentBackward = ranking.BestIndex == _recentlyLeftSlideIndex
            && _recentlyLeftSeconds > -1e8
            && (timestampSeconds - _recentlyLeftSeconds) < _options.RecentBackwardGuardSeconds;

        double longMarginOverCurrent = ranking.BestLongRawScore - ranking.LongRawScores[CurrentIndex];
        double longMarginOverNext = hasNext
            ? ranking.BestLongRawScore - ranking.LongRawScores[CurrentIndex + 1]
            : ranking.BestLongRawScore;
        int targetTokenCount = _slideTokens.TryGetValue(ranking.BestIndex, out string[]? tTokens) ? tTokens.Length : 0;
        int requiredSingleHitWords = targetTokenCount is >= 4 and < 6
            ? targetTokenCount
            : _options.SingleHitJumpMinWords;

        // Salto em 1 único chunk exige correspondência na janela LONGA (`BestLongRawScore`, >= 6 palavras),
        // nunca apenas em `shortText` (3-4 palavras) misturado com palavras do slide anterior.
        bool strongSingleHitJump = !isRecentBackward
            && hasFreshWords
            && ranking.LongWindowWordCount >= requiredSingleHitWords
            && ranking.BestLongRawScore >= _options.SingleHitJumpConfidence
            && longMarginOverCurrent >= _options.SingleHitJumpMargin
            && longMarginOverNext >= 0.10;

        // As palavras novas precisam ser do slide de volta; senão, um ruído confirmaria o que sobrou na janela.
        bool isBlockReturn = !isRecentBackward
            && IsRecentlySung(ranking.BestIndex, timestampSeconds)
            && FreshTokensTouchSpan(freshTokens, _slideTokens[ranking.BestIndex]);
        bool qualifiesForJumpConfirmation =
            ranking.BestClampedScore >= (isBlockReturn ? _options.BlockReturnConfidence : _options.JumpConfidence)
            && (ranking.BestRankedScore - ranking.CurrentRankedScore)
                >= (isBlockReturn ? _options.BlockReturnMargin : _options.ConfirmedJumpMargin)
            && (!hasNext || (ranking.BestRankedScore - ranking.NextRankedScore) >= 0.06);

        if (strongSingleHitJump)
        {
            return CommitTransition(
                AlignmentAction.Jump,
                ranking.BestIndex,
                timestampSeconds,
                ranking.BestClampedScore,
                $"Pulo estrutural para o slide {ranking.BestIndex}",
                ranking.ClampedScores);
        }

        if (qualifiesForJumpConfirmation)
        {
            if (hasFreshWords)
            {
                // Enquanto se espera a confirmação, o canto pode já ter passado ao slide seguinte.
                bool confirms = _pendingJumpTarget >= 0
                    && (ranking.BestIndex == _pendingJumpTarget || ranking.BestIndex == _pendingJumpTarget + 1)
                    && timestampSeconds - _pendingJumpSeconds <= _options.PendingJumpSeconds;
                _pendingJumpHits = confirms ? _pendingJumpHits + 1 : 1;
                _pendingJumpTarget = ranking.BestIndex;
                _pendingJumpSeconds = timestampSeconds;
            }

            if (_pendingJumpHits >= 2)
            {
                return CommitTransition(
                    AlignmentAction.Jump,
                    ranking.BestIndex,
                    timestampSeconds,
                    ranking.BestClampedScore,
                    $"Pulo estrutural confirmado para o slide {ranking.BestIndex}",
                    ranking.ClampedScores);
            }

            return new AlignmentDecision(
                AlignmentAction.Hold,
                CurrentIndex,
                CurrentIndex,
                currentScore >= _options.MinConfidence ? currentScore : ranking.BestClampedScore,
                $"Aguardando confirmação para pular ao slide {ranking.BestIndex + 1}",
                ranking.ClampedScores);
        }

        ExpirePendingJump(timestampSeconds);
        return new AlignmentDecision(
            AlignmentAction.Hold,
            CurrentIndex,
            CurrentIndex,
            ranking.BestClampedScore,
            "Diferença insuficiente para trocar de slide",
            ranking.ClampedScores);
    }

    private AlignmentDecision CommitTransition(
        AlignmentAction action,
        int targetIndex,
        double timestampSeconds,
        double confidence,
        string reason,
        IReadOnlyDictionary<int, double>? scores = null)
    {
        int previous = CurrentIndex;
        _recentlyLeftSlideIndex = previous;
        _recentlyLeftSeconds = timestampSeconds;
        _leftAtSeconds[previous] = timestampSeconds;
        CurrentIndex = targetIndex;
        _lastChangeSeconds = timestampSeconds;
        _lastChangeWasManual = false;
        _window.Clear();
        _heldWords = 0;
        ClearPendingJump();

        return new AlignmentDecision(
            action,
            previous,
            CurrentIndex,
            confidence,
            reason,
            scores);
    }

    private bool IsRecentlySung(int index, double timestampSeconds) =>
        _options.EnableAnticipation
        && index < CurrentIndex
        && CurrentIndex - index <= _options.BlockReturnMaxSlides
        && _leftAtSeconds.TryGetValue(index, out double leftAt)
        && timestampSeconds - leftAt <= _options.BlockReturnMaxSeconds;

    // Um trecho mal ouvido não desmente o indício anterior; só o tempo o invalida.
    private void ExpirePendingJump(double timestampSeconds)
    {
        if (timestampSeconds - _pendingJumpSeconds > _options.PendingJumpSeconds)
        {
            ClearPendingJump();
        }
    }

    private void ClearPendingJump()
    {
        _pendingJumpTarget = -1;
        _pendingJumpHits = 0;
    }

    private bool IsLaggingEchoOfPreviousSlide(string[] incomingTokens)
    {
        if (_recentlyLeftSlideIndex < 0 || _recentlyLeftSlideIndex >= _song.Items.Count)
        {
            return false;
        }

        string sample = string.Join(' ', incomingTokens);
        string prevText = SungText(_song.Items[_recentlyLeftSlideIndex]);
        string currText = SungText(_song.Items[CurrentIndex]);

        if (string.IsNullOrWhiteSpace(prevText))
        {
            return false;
        }

        double prevScore = TextNormalizer.PartialSimilarity(sample, prevText);
        if (prevScore < 0.72)
        {
            return false;
        }

        double currScore = string.IsNullOrWhiteSpace(currText)
            ? 0.0
            : TextNormalizer.PartialSimilarity(sample, currText);

        return currScore < 0.55;
    }

    private int ComputeWindowOverlap(string[] incomingTokens)
    {
        if (_window.Count == 0 || incomingTokens.Length == 0)
        {
            return 0;
        }

        string[] existing = [.. _window];
        int maxOverlap = Math.Min(existing.Length, incomingTokens.Length);

        // 1. Sobreposição exata (caminho rápido)
        for (int k = maxOverlap; k >= 1; k--)
        {
            bool match = true;
            for (int i = 0; i < k; i++)
            {
                if (!string.Equals(existing[existing.Length - k + i], incomingTokens[i], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return k;
            }
        }

        // 2. Sobreposição tolerante a 1 variação ortográfica/STT em blocos sobrepostos (>= 2 tokens)
        for (int k = maxOverlap; k >= 2; k--)
        {
            int fuzzyUsed = 0;
            bool match = true;
            for (int i = 0; i < k; i++)
            {
                string a = existing[existing.Length - k + i];
                string b = incomingTokens[i];
                if (string.Equals(a, b, StringComparison.Ordinal))
                {
                    continue;
                }

                if (fuzzyUsed == 0 && TextNormalizer.TokenFuzzySimilarity(a, b) >= 0.78)
                {
                    fuzzyUsed++;
                    continue;
                }

                match = false;
                break;
            }

            if (match)
            {
                return k;
            }
        }

        return 0;
    }

    public double EvaluateIncomingChunkBestScore(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0.0;
        }

        double best = 0.0;
        foreach (Slide slide in _song.Items)
        {
            if (string.IsNullOrWhiteSpace(SungText(slide)))
            {
                continue;
            }

            double score = TextNormalizer.PartialSimilarity(text, SungText(slide));
            if (score > best)
            {
                best = score;
            }
        }

        return best;
    }

    private double EvaluateCurrentSlideRawScore(string[] windowWords)
    {
        string currText = SungText(_song.Items[CurrentIndex]);
        if (string.IsNullOrWhiteSpace(currText) || windowWords.Length == 0)
        {
            return 0.0;
        }

        int len = Math.Min(_options.LongRecentWords, windowWords.Length);
        string sample = string.Join(' ', windowWords[^len..]);
        return TextNormalizer.PartialSimilarity(sample, currText);
    }

    /// <summary>
    /// Antecipação controlada na penúltima cláusula do slide (as 3 palavras imediatamente anteriores
    /// à palavra final do slide) para compensar a latência do Whisper (~0,85s) sem trocar no meio do slide.
    /// Exige slide com &gt;= 7 palavras, trecho único dentro do slide (nunca repetido em linhas anteriores),
    /// ao menos 2 palavras de conteúdo (ou 3 tokens exatos) e evidência fresca no chunk atual.
    /// </summary>
    private double ComputePenultimateAnticipationScore(string[] windowWords, string[] freshTokens)
    {
        if (!_slideTokens.TryGetValue(CurrentIndex, out string[]? currentTokens)
            || currentTokens.Length < 7
            || windowWords.Length < 3
            || freshTokens.Length == 0)
        {
            return 0.0;
        }

        const int spanLen = 3;
        int spanStart = currentTokens.Length - 1 - spanLen; // 3 tokens imediatamente antes da última palavra
        if (spanStart <= 0)
        {
            return 0.0;
        }

        ReadOnlySpan<string> penultimateSpan = currentTokens.AsSpan(spanStart, spanLen);

        // Nunca antecipa se essas mesmas 3 palavras já apareceram em uma linha anterior do mesmo slide
        if (SpanAppearsBefore(currentTokens, penultimateSpan, spanStart))
        {
            return 0.0;
        }

        if (!FreshTokensTouchSpan(freshTokens, penultimateSpan))
        {
            return 0.0;
        }

        // Exige que o final da janela falada corresponda à penúltima cláusula (tolerando 1 token extra de transição)
        double best = 0.0;
        int minWin = 3;
        int maxWin = Math.Min(windowWords.Length, spanLen + 1);
        for (int wLen = minWin; wLen <= maxWin; wLen++)
        {
            ReadOnlySpan<string> spoken = windowWords.AsSpan(windowWords.Length - wLen, wLen);
            (double sumSim, int matchedCount, int contentMatched) = AlignTokensOrdered(spoken, penultimateSpan);
            int spanContent = 0;
            for (int i = 0; i < penultimateSpan.Length; i++)
            {
                if (penultimateSpan[i].Length >= 4)
                {
                    spanContent++;
                }
            }

            int requiredContent = Math.Min(2, Math.Max(1, spanContent));
            if (matchedCount < spanLen || contentMatched < requiredContent)
            {
                continue;
            }

            double score = sumSim / spanLen;
            if (wLen > spanLen)
            {
                score = Math.Max(0.0, score - 0.03);
            }

            if (score > best)
            {
                best = score;
            }
        }

        return best;
    }

    private static bool SpanAppearsBefore(string[] tokens, ReadOnlySpan<string> span, int exclusiveEndIndex)
    {
        int len = span.Length;
        int maxStart = exclusiveEndIndex - len;
        for (int start = 0; start <= maxStart; start++)
        {
            bool match = true;
            for (int i = 0; i < len; i++)
            {
                if (!string.Equals(tokens[start + i], span[i], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }

    private double ComputeTailMatchScore(string[] windowWords, string[] freshTokens, bool requireUniqueInSlide)
    {
        if (!_slideTokens.TryGetValue(CurrentIndex, out string[]? currentTokens)
            || currentTokens.Length == 0
            || windowWords.Length < 2
            || freshTokens.Length == 0)
        {
            return 0.0;
        }

        int tailLen = Math.Min(_options.TailWords, Math.Min(currentTokens.Length, windowWords.Length));

        // Se a cauda curta (ex.: 3 palavras) se repete em outra linha anterior do MESMO slide,
        // expande a cauda exigida para distinguir o fim real do slide do fim de uma linha intermediária.
        if (requireUniqueInSlide && currentTokens.Length > tailLen)
        {
            int maxUniqueTail = Math.Min(6, currentTokens.Length);
            while (tailLen < maxUniqueTail && TailAppearsEarlierInSlide(currentTokens, tailLen))
            {
                tailLen++;
            }

            if (TailAppearsEarlierInSlide(currentTokens, tailLen))
            {
                // Slide composto por linhas idênticas repetidas: só avança pela cauda após acumular quase todo o slide
                // (caso contrário, aguarda o início do próximo slide).
                if (windowWords.Length < currentTokens.Length - 1)
                {
                    return 0.0;
                }
            }
        }

        if (windowWords.Length < tailLen)
        {
            return 0.0;
        }

        string slideTail = string.Join(' ', currentTokens[^tailLen..]);
        string spokenTail = string.Join(' ', windowWords[^tailLen..]);
        return TextNormalizer.SimilarityRatio(spokenTail, slideTail);
    }

    /// <summary>
    /// Avalia conclusão do fim do slide atual tolerando 1 palavra trocada, ausente ou inserida pelo STT
    /// (ex.: "abrimos o salão" ou "abrimos coração" para "abrimos o coração"), preservando contexto,
    /// ordem das palavras e unicidade da cauda dentro do próprio slide.
    /// </summary>
    private double ComputeFuzzyEndingMatchScore(string[] windowWords, string[] freshTokens, bool requireUniqueInSlide)
    {
        if (!_slideTokens.TryGetValue(CurrentIndex, out string[]? currentTokens)
            || currentTokens.Length < 4
            || windowWords.Length < 3
            || freshTokens.Length == 0)
        {
            return 0.0;
        }

        int endSpan = Math.Min(5, currentTokens.Length);
        if (requireUniqueInSlide && currentTokens.Length > endSpan)
        {
            int maxSpan = Math.Min(6, currentTokens.Length);
            while (endSpan < maxSpan && TailAppearsEarlierInSlide(currentTokens, endSpan))
            {
                endSpan++;
            }

            if (TailAppearsEarlierInSlide(currentTokens, endSpan))
            {
                return 0.0;
            }
        }

        // Também impede avanço se a cauda curta (3 tokens) se repete antes no slide e a janela atual
        // não cobre o trecho diferenciador de `endSpan`.
        if (requireUniqueInSlide && currentTokens.Length > 3 && TailAppearsEarlierInSlide(currentTokens, 3))
        {
            int uniqueLen = 4;
            while (uniqueLen < Math.Min(6, currentTokens.Length) && TailAppearsEarlierInSlide(currentTokens, uniqueLen))
            {
                uniqueLen++;
            }

            if (TailAppearsEarlierInSlide(currentTokens, uniqueLen))
            {
                return 0.0;
            }

            endSpan = Math.Max(endSpan, uniqueLen);
        }

        ReadOnlySpan<string> targetTail = currentTokens.AsSpan(currentTokens.Length - endSpan, endSpan);
        double bestScore = 0.0;

        int minWin = Math.Max(3, endSpan - 1);
        int maxWin = Math.Min(windowWords.Length, endSpan + 1);
        for (int wLen = minWin; wLen <= maxWin; wLen++)
        {
            ReadOnlySpan<string> spoken = windowWords.AsSpan(windowWords.Length - wLen, wLen);

            // Exige que o fim do slide foi realmente alcançado:
            // (a) última palavra do slide bateu na cauda falada (>= 0.75), OU
            // (b) penúltima palavra do slide bateu (>= 0.80) seguida por ao menos 1 token falado
            //     (caso específico em que justamente a última palavra foi confundida pelo STT).
            string lastTarget = targetTail[^1];
            string prevTarget = targetTail[^2];
            bool reachedFinalToken = TextNormalizer.TokenFuzzySimilarity(spoken[^1], lastTarget) >= 0.75
                || (spoken.Length >= 2 && TextNormalizer.TokenFuzzySimilarity(spoken[^2], lastTarget) >= 0.80);

            bool substitutedFinalToken = !reachedFinalToken
                && spoken.Length >= 2
                && TextNormalizer.TokenFuzzySimilarity(spoken[^2], prevTarget) >= 0.80
                && !string.Equals(spoken[^1], prevTarget, StringComparison.Ordinal);

            if (!reachedFinalToken && !substitutedFinalToken)
            {
                continue;
            }

            // Alinhamento ordenado de tokens sobre o trecho final
            (double sumSim, int matchedCount, int contentMatched) = AlignTokensOrdered(spoken, targetTail);
            int minRequiredMatches = Math.Max(3, endSpan - 1);
            if (matchedCount < minRequiredMatches || contentMatched < 2)
            {
                continue;
            }

            // Garante que o chunk recém-chegado (`freshTokens`) contribui para o trecho final
            if (!FreshTokensTouchSpan(freshTokens, targetTail))
            {
                continue;
            }

            // Em caso de substituição na última palavra, exige contexto anterior mais forte no próprio slide
            double score = sumSim / endSpan;
            if (wLen > endSpan)
            {
                score = Math.Max(0.0, score - 0.03);
            }

            if (substitutedFinalToken && matchedCount < endSpan - 1)
            {
                continue;
            }

            if (score > bestScore)
            {
                bestScore = score;
            }
        }

        return bestScore;
    }

    /// <summary>
    /// Detecta o início do próximo slide (`CurrentIndex + 1`) nos últimos 3-5 tokens da janela,
    /// mesmo quando ainda existem palavras do slide anterior em `_window` ou houve 1 palavra confundida.
    /// Exige ao menos 3 tokens alinhados (com &gt;= 2 palavras de conteúdo) e margem clara sobre o slide atual.
    /// </summary>
    private double ComputeNextSlideOpeningScore(string[] windowWords, string[] freshTokens, out double currentSlideConflict)
    {
        currentSlideConflict = 0.0;
        int nextIdx = CurrentIndex + 1;
        if (nextIdx >= _song.Items.Count
            || !_slideTokens.TryGetValue(nextIdx, out string[]? nextTokens)
            || nextTokens.Length < 3)
        {
            return 0.0;
        }

        int openLen = Math.Min(5, nextTokens.Length);
        ReadOnlySpan<string> nextOpening = nextTokens.AsSpan(0, openLen);

        if (!FreshTokensTouchSpan(freshTokens, nextOpening))
        {
            return 0.0;
        }

        string currentText = SungText(_song.Items[CurrentIndex]);
        double bestOpening = 0.0;
        double bestConflict = 1.0;

        int minTail = 3;
        int maxTail = Math.Min(Math.Min(5, nextTokens.Length + 1), windowWords.Length);
        for (int len = minTail; len <= maxTail; len++)
        {
            ReadOnlySpan<string> spoken = windowWords.AsSpan(windowWords.Length - len, len);
            int targetPrefixLen = Math.Min(nextTokens.Length, Math.Max(len, 3));
            ReadOnlySpan<string> targetPrefix = nextTokens.AsSpan(0, targetPrefixLen);

            (double sumSim, int matchedCount, int contentMatched) = AlignTokensOrdered(spoken, targetPrefix);
            if (matchedCount < 3 || contentMatched < 2)
            {
                continue;
            }

            double openingScore = sumSim / Math.Max(len, Math.Min(targetPrefixLen, len));
            if (openingScore < _options.NextOpeningAdvanceConfidence)
            {
                continue;
            }

            string spokenStr = string.Join(' ', spoken.ToArray());
            double conflict = string.IsNullOrWhiteSpace(currentText)
                ? 0.0
                : TextNormalizer.PartialSimilarity(spokenStr, currentText);

            if (openingScore > bestOpening)
            {
                bestOpening = openingScore;
                bestConflict = conflict;
            }
        }

        currentSlideConflict = bestOpening > 0.0 ? bestConflict : 0.0;
        return bestOpening;
    }

    private double MatchesNextSlideFirstWords(string[] windowWords, string[] freshTokens)
    {
        string[] next = _slideTokens[CurrentIndex + 1];
        if (next.Length < 2 || windowWords.Length < 2 || next[0].Length + next[1].Length < 7)
        {
            return 0.0;
        }

        ReadOnlySpan<string> opening = next.AsSpan(0, 2);
        if (!FreshTokensTouchSpan(freshTokens, opening))
        {
            return 0.0;
        }

        // Aceita uma ou duas palavras cantadas depois das duas primeiras.
        for (int start = windowWords.Length - 2; start >= Math.Max(0, windowWords.Length - 4); start--)
        {
            double first = TextNormalizer.TokenFuzzySimilarity(windowWords[start], opening[0]);
            double second = TextNormalizer.TokenFuzzySimilarity(windowWords[start + 1], opening[1]);
            if (Math.Min(first, second) < 0.85)
            {
                continue;
            }

            string heard = $"{windowWords[start]} {windowWords[start + 1]}";
            if (TextNormalizer.PartialSimilarity(heard, SungText(_song.Items[CurrentIndex])) < 0.70
                && SimilarityToRecentlyLeftSlide([windowWords[start], windowWords[start + 1]]) < 0.70)
            {
                return (first + second) / 2;
            }
        }

        return 0.0;
    }

    /// <summary>
    /// Procura, no fim do que foi ouvido, as duas primeiras palavras de um slide recém-cantado. Só vale quando
    /// elas não aparecem em nenhum outro slide de letra diferente. Se a letra repete o slide mais adiante (refrão
    /// escrito várias vezes), o canto segue para a cópia da frente, e não para trás.
    /// </summary>
    private bool TryMatchRecentlySungOpening(
        string[] windowWords,
        string[] freshTokens,
        double timestampSeconds,
        out int target,
        out double score)
    {
        target = -1;
        score = 0.0;
        if (windowWords.Length < 2)
        {
            return false;
        }

        for (int index = CurrentIndex - 1; index >= 0; index--)
        {
            string[] tokens = _slideTokens[index];
            if (index == _recentlyLeftSlideIndex
                || !IsRecentlySung(index, timestampSeconds)
                || tokens.Length < 2
                || tokens[0].Length < 4
                || tokens[1].Length < 4
                || !FreshTokensTouchSpan(freshTokens, tokens.AsSpan(0, 2)))
            {
                continue;
            }

            for (int start = windowWords.Length - 2; start >= Math.Max(0, windowWords.Length - 4); start--)
            {
                double first = TextNormalizer.TokenFuzzySimilarity(windowWords[start], tokens[0]);
                double second = TextNormalizer.TokenFuzzySimilarity(windowWords[start + 1], tokens[1]);
                if (Math.Min(first, second) < 0.85 || !IsExclusiveOpening(index))
                {
                    continue;
                }

                target = index;
                score = (first + second) / 2;
                return true;
            }
        }

        return false;
    }

    private bool IsExclusiveOpening(int index)
    {
        string opening = $"{_slideTokens[index][0]} {_slideTokens[index][1]}";
        string text = string.Join(' ', _slideTokens[index]);
        return _song.Items.All(other =>
            other.Index == index
            || (other.Index < CurrentIndex
                && other.Index != _recentlyLeftSlideIndex
                && string.Join(' ', _slideTokens[other.Index]) == text)
            || TextNormalizer.PartialSimilarity(opening, SungText(other)) < 0.78);
    }

    private void BuildUniqueOpeningIndex()
    {
        _uniqueOpenings.Clear();
        Dictionary<int, (string[] Tokens, string Text, string[]? Short3Tokens, string[]? Short2Tokens)> candidates = [];

        foreach (Slide slide in _song.Items)
        {
            if (!_slideTokens.TryGetValue(slide.Index, out string[]? tokens) || tokens.Length < 6)
            {
                continue;
            }

            int openLen = 4;
            int content = CountContentWords(tokens.AsSpan(0, openLen));
            if (content < 2 && tokens.Length >= 7)
            {
                openLen = 5;
                content = CountContentWords(tokens.AsSpan(0, openLen));
            }

            if (content < 2)
            {
                continue;
            }

            string[] openTokens = tokens[..openLen];
            string openText = string.Join(' ', openTokens);

            // Evita indexar slides cuja própria cauda repete o início (eco de fim pareceria recomeço)
            int tailLen = Math.Min(openLen, tokens.Length - openLen);
            string ownTail = string.Join(' ', tokens[^tailLen..]);
            if (TextNormalizer.PartialSimilarity(openText, ownTail) >= 0.70)
            {
                continue;
            }

            // Pré-computa também o prefixo ultra-rápido de 3 palavras quando há >= 2 palavras de conteúdo e >= 12 caracteres
            string[]? short3 = null;
            if (CountContentWords(tokens.AsSpan(0, 3)) >= 2)
            {
                string short3Text = string.Join(' ', tokens[..3]);
                if (short3Text.Length >= 12 && TextNormalizer.PartialSimilarity(short3Text, ownTail) < 0.65)
                {
                    short3 = tokens[..3];
                }
            }

            // Pré-computa prefixo expresso de 2 palavras fortes de conteúdo (ex.: "toda honra", "mesmo quando")
            // para retorno instantâneo em alvos estruturais (Refrão/Ponte/Início/Final) ou com peso aprendido.
            string[]? short2 = null;
            if (tokens[0].Length >= 4
                && tokens[1].Length >= 4
                && !GenericTwoWordStopwords.Contains(tokens[0])
                && !GenericTwoWordStopwords.Contains(tokens[1]))
            {
                string short2Text = $"{tokens[0]} {tokens[1]}";
                if (short2Text.Length >= 9 && TextNormalizer.PartialSimilarity(short2Text, ownTail) < 0.60)
                {
                    short2 = tokens[..2];
                }
            }

            candidates[slide.Index] = (openTokens, openText, short3, short2);
        }

        foreach ((int idx, (string[] openTokens, string openText, string[]? short3, string[]? short2)) in candidates)
        {
            bool isUnique = true;
            bool isShort3Unique = short3 is not null;
            bool isShort2Unique = short2 is not null;
            string? short3Text = short3 is not null ? string.Join(' ', short3) : null;
            string? short2Text = short2 is not null ? $"{short2[0]} {short2[1]}" : null;

            foreach (Slide other in _song.Items)
            {
                if (other.Index == idx || !_slideTokens.TryGetValue(other.Index, out string[]? otherTokens) || otherTokens.Length < 3)
                {
                    continue;
                }

                int otherOpenLen = Math.Min(Math.Max(openTokens.Length, 4), otherTokens.Length);
                string otherOpenText = string.Join(' ', otherTokens[..otherOpenLen]);
                if (TextNormalizer.PartialSimilarity(openText, otherOpenText) >= 0.78)
                {
                    isUnique = false;
                }

                if (isShort3Unique && short3Text is not null)
                {
                    string otherShortText = string.Join(' ', otherTokens[..Math.Min(4, otherTokens.Length)]);
                    if (TextNormalizer.PartialSimilarity(short3Text, otherShortText) >= 0.75)
                    {
                        isShort3Unique = false;
                    }
                }

                if (isShort2Unique && short2Text is not null)
                {
                    // Exige unicidade estrita contra TODO o texto dos demais slides (exceto duplicata idêntica de refrão)
                    bool isIdenticalSlide = string.Equals(
                        TextNormalizer.Normalize(SungText(_song.Items[idx])),
                        TextNormalizer.Normalize(SungText(other)),
                        StringComparison.Ordinal);
                    if (!isIdenticalSlide && TextNormalizer.PartialSimilarity(short2Text, SungText(other)) >= 0.78)
                    {
                        isShort2Unique = false;
                    }
                }
            }

            _uniqueOpenings.Add(new SlideOpeningIndexEntry(
                idx,
                openTokens,
                openText,
                IsUniqueOpening: isUnique,
                Short3OpeningTokens: isShort3Unique ? short3 : null,
                Short2OpeningTokens: isShort2Unique ? short2 : null));
        }
    }

    private bool TryMatchBackwardUniqueOpening(
        string[] windowWords,
        string[] freshTokens,
        double timestampSeconds,
        out int bestTargetIndex,
        out double bestScore)
    {
        bestTargetIndex = -1;
        bestScore = 0.0;

        if (CurrentIndex <= 0 || _uniqueOpenings.Count == 0)
        {
            return false;
        }

        string currentText = SungText(_song.Items[CurrentIndex]);
        string? nextText = CurrentIndex + 1 < _song.Items.Count ? SungText(_song.Items[CurrentIndex + 1]) : null;
        string? recentTailText = null;
        if (_recentlyLeftSlideIndex >= 0
            && _recentlyLeftSlideIndex < _song.Items.Count
            && _slideTokens.TryGetValue(_recentlyLeftSlideIndex, out string[]? recentTokens)
            && recentTokens.Length >= 3)
        {
            int tailLen = Math.Min(5, recentTokens.Length);
            recentTailText = string.Join(' ', recentTokens[^tailLen..]);
        }

        foreach (SlideOpeningIndexEntry entry in _uniqueOpenings)
        {
            // Via expressa restrita estritamente a retorno para slides anteriores (preserva guarda de pulo distante à frente)
            if (entry.SlideIndex >= CurrentIndex)
            {
                continue;
            }

            // Para refrões repetidos (`!entry.IsUniqueOpening`), só permite retorno rápido em 1 chunk quando
            // a antecipação está ativa E não é o slide que acabou de ser deixado dentro da guarda de recuo.
            if (!entry.IsUniqueOpening)
            {
                if (!_options.EnableAnticipation)
                {
                    continue;
                }

                bool isImmediateRecentBackward = entry.SlideIndex == _recentlyLeftSlideIndex
                    && _recentlyLeftSeconds > -1e8
                    && (timestampSeconds - _recentlyLeftSeconds) < _options.RecentBackwardGuardSeconds;
                if (isImmediateRecentBackward)
                {
                    continue;
                }
            }

            // Avalia abertura padrão (4-5 palavras) e, quando antecipação está ativa, abertura curta única de 3 palavras fortes
            if (TryEvaluateOpeningSpan(
                    entry.OpeningTokens,
                    minConfidence: _options.BackwardOpeningJumpConfidence,
                    minMargin: 0.20,
                    windowWords,
                    freshTokens,
                    currentText,
                    nextText,
                    recentTailText,
                    out double fullOpenScore))
            {
                // Em empate (ex.: refrão repetido em múltiplos índices anteriores), escolhe o índice anterior MAIS PRÓXIMO (`entry.SlideIndex > bestTargetIndex`)
                bool better = fullOpenScore > bestScore + 0.02
                    || (Math.Abs(fullOpenScore - bestScore) <= 0.02 && (bestTargetIndex < 0 || entry.SlideIndex > bestTargetIndex));
                if (better)
                {
                    bestScore = fullOpenScore;
                    bestTargetIndex = entry.SlideIndex;
                }

                continue;
            }

            if (_options.EnableAnticipation
                && entry.Short3OpeningTokens is { } short3Span
                && TryEvaluateOpeningSpan(
                    short3Span,
                    minConfidence: 0.90,
                    minMargin: 0.25,
                    windowWords,
                    freshTokens,
                    currentText,
                    nextText,
                    recentTailText,
                    out double short3Score))
            {
                bool better = short3Score > bestScore + 0.02
                    || (Math.Abs(short3Score - bestScore) <= 0.02 && (bestTargetIndex < 0 || entry.SlideIndex > bestTargetIndex));
                if (better)
                {
                    bestScore = short3Score;
                    bestTargetIndex = entry.SlideIndex;
                }

                continue;
            }

            // Via expressa de 2 palavras fortes únicas (economiza 1 ciclo completo do Whisper ~0,85s):
            // liberada apenas para destinos prováveis de retorno (prior estrutural: Refrão/Ponte, Início da música,
            // repetição do final, OU transição já aprendida pela igreja no SQLite) e fora da guarda anti-eco imediato.
            bool isImmediateRecentBackwardFor2 = entry.SlideIndex == _recentlyLeftSlideIndex
                && _recentlyLeftSeconds > -1e8
                && (timestampSeconds - _recentlyLeftSeconds) < _options.RecentBackwardGuardSeconds;
            bool isStructuralReturnTarget = entry.SlideIndex == _titleSlideIndex + 1
                || _song.Items[entry.SlideIndex].IsChorusLike
                || (CurrentIndex == _song.Items.Count - 1 && entry.SlideIndex >= CurrentIndex - 2);
            double learnedBonus = GetLearnedTransitionBonus(CurrentIndex, entry.SlideIndex);

            if (_options.EnableAnticipation
                && !isImmediateRecentBackwardFor2
                && (isStructuralReturnTarget || learnedBonus > 0.0)
                && entry.Short2OpeningTokens is { } short2Span
                && TryEvaluateTwoWordOpeningSpan(
                    short2Span,
                    windowWords,
                    freshTokens,
                    currentText,
                    nextText,
                    recentTailText,
                    out double short2Score))
            {
                bool better = short2Score > bestScore + 0.02
                    || (Math.Abs(short2Score - bestScore) <= 0.02 && (bestTargetIndex < 0 || entry.SlideIndex > bestTargetIndex));
                if (better)
                {
                    bestScore = short2Score;
                    bestTargetIndex = entry.SlideIndex;
                }
            }
        }

        return bestTargetIndex >= 0;
    }

    private static bool TryEvaluateOpeningSpan(
        ReadOnlySpan<string> openSpan,
        double minConfidence,
        double minMargin,
        string[] windowWords,
        string[] freshTokens,
        string currentText,
        string? nextText,
        string? recentTailText,
        out double matchedScore)
    {
        matchedScore = 0.0;
        if (windowWords.Length < openSpan.Length || !FreshTokensTouchSpan(freshTokens, openSpan))
        {
            return false;
        }

        int scanStart = Math.Max(0, windowWords.Length - Math.Max(openSpan.Length + 5, 9));
        int maxSpan = Math.Min(openSpan.Length + 1, windowWords.Length - scanStart);
        int minRequiredMatches = openSpan.Length <= 3 ? 3 : Math.Max(3, openSpan.Length - 1);

        for (int wLen = openSpan.Length; wLen <= maxSpan; wLen++)
        {
            for (int start = scanStart; start <= windowWords.Length - wLen; start++)
            {
                ReadOnlySpan<string> spoken = windowWords.AsSpan(start, wLen);
                (double sumSim, int matchedCount, int contentMatched) = AlignTokensOrdered(spoken, openSpan);
                if (matchedCount < minRequiredMatches || contentMatched < 2)
                {
                    continue;
                }

                double score = sumSim / openSpan.Length;
                if (wLen > openSpan.Length)
                {
                    score = Math.Max(0.0, score - 0.03);
                }

                if (score < minConfidence)
                {
                    continue;
                }

                string spokenStr = string.Join(' ', spoken.ToArray());
                double currentConflict = string.IsNullOrWhiteSpace(currentText)
                    ? 0.0
                    : TextNormalizer.PartialSimilarity(spokenStr, currentText);
                double nextConflict = string.IsNullOrWhiteSpace(nextText)
                    ? 0.0
                    : TextNormalizer.PartialSimilarity(spokenStr, nextText);
                if ((score - Math.Max(currentConflict, nextConflict)) < minMargin)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(recentTailText)
                    && TextNormalizer.PartialSimilarity(spokenStr, recentTailText) >= 0.55)
                {
                    continue;
                }

                if (score > matchedScore)
                {
                    matchedScore = score;
                }
            }
        }

        return matchedScore >= minConfidence;
    }

    private static int CountContentWords(ReadOnlySpan<string> tokens)
    {
        int count = 0;
        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Length >= 4)
            {
                count++;
            }
        }

        return count;
    }

    private static bool TryEvaluateTwoWordOpeningSpan(
        ReadOnlySpan<string> openSpan,
        string[] windowWords,
        string[] freshTokens,
        string currentText,
        string? nextText,
        string? recentTailText,
        out double matchedScore)
    {
        matchedScore = 0.0;
        if (openSpan.Length != 2 || windowWords.Length < 2 || !FreshTokensTouchSpan(freshTokens, openSpan))
        {
            return false;
        }

        // Examina apenas as últimas 5 palavras cantadas para detectar imediatamente o início do retorno
        int scanStart = Math.Max(0, windowWords.Length - 5);
        for (int i = scanStart; i < windowWords.Length - 1; i++)
        {
            double sim0 = TextNormalizer.TokenFuzzySimilarity(windowWords[i], openSpan[0]);
            if (sim0 < 0.90)
            {
                continue;
            }

            double sim1 = TextNormalizer.TokenFuzzySimilarity(windowWords[i + 1], openSpan[1]);
            if (sim1 < 0.90)
            {
                continue;
            }

            double score = (sim0 + sim1) * 0.5;
            if (score < 0.93)
            {
                continue;
            }

            string spokenStr = $"{windowWords[i]} {windowWords[i + 1]}";
            double currentConflict = string.IsNullOrWhiteSpace(currentText)
                ? 0.0
                : TextNormalizer.PartialSimilarity(spokenStr, currentText);
            double nextConflict = string.IsNullOrWhiteSpace(nextText)
                ? 0.0
                : TextNormalizer.PartialSimilarity(spokenStr, nextText);
            if ((score - Math.Max(currentConflict, nextConflict)) < 0.30)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(recentTailText)
                && TextNormalizer.PartialSimilarity(spokenStr, recentTailText) >= 0.55)
            {
                continue;
            }

            if (score > matchedScore)
            {
                matchedScore = score;
            }
        }

        return matchedScore >= 0.93;
    }

    private sealed record SlideOpeningIndexEntry(
        int SlideIndex,
        string[] OpeningTokens,
        string OpeningText,
        bool IsUniqueOpening,
        string[]? Short3OpeningTokens,
        string[]? Short2OpeningTokens);

    private static bool FreshTokensTouchSpan(string[] freshTokens, ReadOnlySpan<string> targetSpan)
    {
        foreach (string fresh in freshTokens)
        {
            if (fresh.Length < 4)
            {
                continue;
            }

            for (int j = 0; j < targetSpan.Length; j++)
            {
                if (TextNormalizer.TokenFuzzySimilarity(fresh, targetSpan[j]) >= 0.75)
                {
                    return true;
                }
            }
        }

        // Fallback se o chunk novo só trouxe palavras curtas (ex.: "ate o fim"): aceita match exato no fim
        foreach (string fresh in freshTokens)
        {
            for (int j = 0; j < targetSpan.Length; j++)
            {
                if (string.Equals(fresh, targetSpan[j], StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static (double SumSimilarity, int MatchedCount, int ContentMatched) AlignTokensOrdered(
        ReadOnlySpan<string> queryTokens,
        ReadOnlySpan<string> targetTokens)
    {
        int n = queryTokens.Length;
        int m = targetTokens.Length;
        if (n == 0 || m == 0)
        {
            return (0.0, 0, 0);
        }

        int stride = m + 1;
        Span<double> prevScore = stride <= 65 ? stackalloc double[stride] : new double[stride];
        Span<double> currScore = stride <= 65 ? stackalloc double[stride] : new double[stride];
        Span<int> prevCount = stride <= 65 ? stackalloc int[stride] : new int[stride];
        Span<int> currCount = stride <= 65 ? stackalloc int[stride] : new int[stride];
        Span<int> prevContent = stride <= 65 ? stackalloc int[stride] : new int[stride];
        Span<int> currContent = stride <= 65 ? stackalloc int[stride] : new int[stride];

        prevScore.Clear();
        prevCount.Clear();
        prevContent.Clear();

        for (int i = 1; i <= n; i++)
        {
            currScore[0] = 0.0;
            currCount[0] = 0;
            currContent[0] = 0;

            for (int j = 1; j <= m; j++)
            {
                double bestScore = prevScore[j];
                int bestCount = prevCount[j];
                int bestContent = prevContent[j];

                if (currScore[j - 1] > bestScore)
                {
                    bestScore = currScore[j - 1];
                    bestCount = currCount[j - 1];
                    bestContent = currContent[j - 1];
                }

                double sim = TextNormalizer.TokenFuzzySimilarity(queryTokens[i - 1], targetTokens[j - 1]);
                if (sim >= 0.75)
                {
                    double diag = prevScore[j - 1] + sim;
                    if (diag > bestScore)
                    {
                        bestScore = diag;
                        bestCount = prevCount[j - 1] + 1;
                        bestContent = prevContent[j - 1]
                            + (Math.Max(queryTokens[i - 1].Length, targetTokens[j - 1].Length) >= 4 ? 1 : 0);
                    }
                }

                currScore[j] = bestScore;
                currCount[j] = bestCount;
                currContent[j] = bestContent;
            }

            currScore.CopyTo(prevScore);
            currCount.CopyTo(prevCount);
            currContent.CopyTo(prevContent);
        }

        return (prevScore[m], prevCount[m], prevContent[m]);
    }

    private static bool TailAppearsEarlierInSlide(string[] slideTokens, int tailLen)
    {
        if (tailLen <= 0 || slideTokens.Length <= tailLen)
        {
            return false;
        }

        string tail = string.Join(' ', slideTokens[^tailLen..]);
        int lastValidStart = slideTokens.Length - tailLen - 1;
        for (int start = 0; start <= lastValidStart; start++)
        {
            string earlier = string.Join(' ', slideTokens[start..(start + tailLen)]);
            if (TextNormalizer.SimilarityRatio(earlier, tail) >= 0.88)
            {
                return true;
            }
        }

        return false;
    }

    private sealed record SlideRanking(
        int BestIndex,
        double BestClampedScore,
        double BestRawScore,
        double BestLongRawScore,
        int LongWindowWordCount,
        double BestRankedScore,
        double CurrentRankedScore,
        double NextRankedScore,
        Dictionary<int, double> ClampedScores,
        Dictionary<int, double> RawScores,
        Dictionary<int, double> LongRawScores);

    private SlideRanking ScoreSlides(string[] windowWords, bool ignorePositionalBias = false)
    {
        int longLen = Math.Min(_options.LongRecentWords, windowWords.Length);
        string longText = string.Join(' ', windowWords[^longLen..]);

        string? shortText = null;
        if (windowWords.Length >= 3)
        {
            int shortLen = Math.Min(_options.ShortRecentWords, windowWords.Length);
            if (shortLen < longLen)
            {
                shortText = string.Join(' ', windowWords[^shortLen..]);
            }
        }

        Dictionary<int, double> clampedScores = new(_song.Items.Count);
        Dictionary<int, double> rawScores = new(_song.Items.Count);
        Dictionary<int, double> longRawScores = new(_song.Items.Count);
        Dictionary<int, double> rankedScores = new(_song.Items.Count);

        int bestIdx = CurrentIndex;
        double bestRanked = -1.0;

        foreach (Slide slide in _song.Items)
        {
            if (string.IsNullOrWhiteSpace(SungText(slide)))
            {
                rawScores[slide.Index] = 0.0;
                longRawScores[slide.Index] = 0.0;
                clampedScores[slide.Index] = 0.0;
                rankedScores[slide.Index] = 0.0;
                continue;
            }

            double longScore = TextNormalizer.PartialSimilarity(longText, SungText(slide));
            double baseScore = longScore;
            if (shortText is not null)
            {
                double shortScore = TextNormalizer.PartialSimilarity(shortText, SungText(slide));
                // Leve desconto de 0.03 na cauda curta para evitar falsos positivos em 3-4 palavras genéricas
                baseScore = Math.Max(baseScore, shortScore - 0.03);
            }

            double bias = ignorePositionalBias
                ? 0.0
                : (slide.Index == CurrentIndex
                    ? _options.CurrentSlideBias
                    : slide.Index == CurrentIndex + 1
                        ? _options.NextSlideBias
                        : slide.IsChorusLike
                            ? _options.SectionJumpBias
                            : 0.0)
                  + GetLearnedTransitionBonus(CurrentIndex, slide.Index);

            double ranked = baseScore + bias;
            longRawScores[slide.Index] = Math.Round(longScore, 4);
            rawScores[slide.Index] = Math.Round(baseScore, 4);
            rankedScores[slide.Index] = ranked;
            clampedScores[slide.Index] = Math.Round(Math.Clamp(ranked, 0.0, 1.0), 4);

            if (bestRanked < 0.0 || IsBetterCandidate(slide.Index, ranked, bestIdx, bestRanked))
            {
                bestIdx = slide.Index;
                bestRanked = ranked;
            }
        }

        double currentRanked = rankedScores.GetValueOrDefault(CurrentIndex, 0.0);
        double nextRanked = CurrentIndex + 1 < _song.Items.Count
            ? rankedScores.GetValueOrDefault(CurrentIndex + 1, 0.0)
            : 0.0;

        return new SlideRanking(
            bestIdx,
            clampedScores[bestIdx],
            rawScores[bestIdx],
            longRawScores[bestIdx],
            longLen,
            bestRanked,
            currentRanked,
            nextRanked,
            clampedScores,
            rawScores,
            longRawScores);
    }

    private bool IsBetterCandidate(int candidateIdx, double candidateRanked, int bestIdx, double bestRanked)
    {
        const double TieTolerance = 0.015;
        if (candidateRanked > bestRanked + TieTolerance)
        {
            return true;
        }

        if (bestRanked > candidateRanked + TieTolerance)
        {
            return false;
        }

        // Em empate técnico (ex.: refrões repetidos idênticos nos slides 4, 8 e 13):
        // prioridade: CurrentIndex -> CurrentIndex + 1 -> slide mais próximo à frente -> mais próximo atrás.
        return CandidatePriority(candidateIdx) < CandidatePriority(bestIdx);
    }

    private int CandidatePriority(int index)
    {
        if (index == CurrentIndex)
        {
            return 0;
        }

        if (index == CurrentIndex + 1)
        {
            return 1;
        }

        // Em empate entre slides repetidos (ex.: refrões idênticos), prioriza o mais próximo
        // (ex.: repetir refrão atual em CurrentIndex-1 em vez de pular um verso inteiro);
        // em distâncias iguais, prioriza o sentido para frente.
        int distance = Math.Abs(index - CurrentIndex);
        return 2 + (distance * 2) + (index < CurrentIndex ? 1 : 0);
    }
}
