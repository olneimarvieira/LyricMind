using AgenteMultimidia.Core.Alignment;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Bible;

public enum BibleReadingStage
{
    Idle,
    ReadingCurrent,
    /// <summary>
    /// Versículo seguinte (v+1) já avançou visível; aguarda janela curta (ex.: 2,5s) para confirmar
    /// leitura contínua (mantém visível sem piscar F9) ou ocultar com F9 caso o pastor pause/comente.
    /// </summary>
    GraceNextVisible,
    StagedHiddenNext
}

public enum BibleReadingAction
{
    None,
    /// <summary>
    /// Fim da leitura de v: avança visível para v+1 e abre janela de leitura contínua (sem piscar F9).
    /// </summary>
    AdvanceGraceVisible,
    /// <summary>
    /// Pastor confirmou leitura contínua de v+1 dentro da janela de tolerância: mantém visível sem usar F9.
    /// </summary>
    ConfirmContinuousReading,
    /// <summary>
    /// Pastor comentou outro assunto ou pausou além do delay após v+1 avançar: oculta com F9 (v+1 fica no backstage).
    /// </summary>
    HideGraceToBackstage,
    /// <summary>
    /// Leitura do versículo atual concluída: ocultar texto (F9 ON) e preparar o próximo versículo no backstage.
    /// </summary>
    StageNextHidden,
    /// <summary>
    /// Leitura concluiu o versículo atual e já emendou o início do próximo no mesmo trecho: avançar visível (F9 OFF).
    /// </summary>
    AdvanceVisible,
    /// <summary>
    /// Pastor iniciou a leitura do versículo preparado em backstage: revelar texto (F9 OFF).
    /// </summary>
    RevealStagedVerse,
    /// <summary>
    /// Versículo seguinte permanece preparado em backstage (F9 ON) enquanto o pastor comenta ou fala sobre outro assunto.
    /// </summary>
    KeepStagedHidden,
    /// <summary>
    /// Leitura concluída no último versículo do capítulo: ocultar texto (F9 ON) sem fabricar versículo inexistente.
    /// </summary>
    HideAtEndOfChapter
}

public sealed record BibleReadingContext(
    BibleReference CurrentReference,
    string CurrentVerseText,
    BibleReference? NextReference,
    string? NextVerseText,
    bool IsApproximateReference,
    string SourceLabel);

public sealed record BibleReadingDecision(
    BibleReadingAction Action,
    BibleReference? TargetReference,
    double Score,
    string Reason);

public sealed record BibleReadingOptions
{
    /// <summary>
    /// Tempo mínimo após a ativação de um versículo por voz antes de aceitar conclusão de leitura
    /// (evita ocultar no mesmo instante do anúncio da referência sem perder versículos curtos).
    /// </summary>
    public double MinSecondsBeforeEndDetection { get; init; } = 0.5;

    /// <summary>
    /// Limiar de similaridade ponderada na cláusula final do versículo (fonte verificada exata).
    /// </summary>
    public double ExactEndTailThreshold { get; init; } = 0.60;

    /// <summary>
    /// Limiar de similaridade ponderada na cláusula final usando texto aproximado de consulta (Bíblia Livre).
    /// </summary>
    public double ApproximateEndTailThreshold { get; init; } = 0.52;

    /// <summary>
    /// Limiar de similaridade para revelar (F9 OFF) um versículo preparado em backstage (fonte verificada exata).
    /// </summary>
    public double ExactRevealThreshold { get; init; } = 0.55;

    /// <summary>
    /// Limiar de similaridade para revelar (F9 OFF) usando texto aproximado de consulta (Bíblia Livre).
    /// </summary>
    public double ApproximateRevealThreshold { get; init; } = 0.48;

    /// <summary>
    /// Janela de tolerância (segundos) mantendo v+1 visível após o fim de v para permitir leitura contínua
    /// sem piscar F9 (cobre respiração natural + passo de 0,85s do Whisper). Se passar sem iniciar v+1, oculta com F9.
    /// </summary>
    public double ContinuousReadingGraceSeconds { get; init; } = 2.5;

    /// <summary>
    /// Tempo mínimo dentro da janela de leitura contínua para ocultar antecipadamente com F9
    /// caso o pastor já comece claramente a explicar/falar outro assunto (&gt;= 4 palavras fora do versículo).
    /// </summary>
    public double EarlyOffVerseHideSeconds { get; init; } = 1.2;

    /// <summary>
    /// Mínimo de palavras claramente fora de v+1 para ocultar antes do fim completo da janela de tolerância.
    /// </summary>
    public int EarlyOffVerseMinWords { get; init; } = 4;

    /// <summary>
    /// Margem mínima de vantagem do próximo versículo sobre o versículo anterior para evitar que explicações
    /// repetindo palavras do versículo anterior desocultem o próximo indevidamente.
    /// </summary>
    public double RevealMarginOverPrevious { get; init; } = 0.08;
}

public sealed record BibleReadingTrackerState(
    BibleReadingStage Stage,
    BibleReference? ActiveReference,
    BibleReference? StagedReference,
    string? PreviousVerseText,
    double VerseActivatedAtSeconds,
    string[] SpokenWindow);

/// <summary>
/// Acompanha a leitura falada de um versículo bíblico ativo e coordena a transição com palco/backstage via F9:
/// 1) Ao detectar conclusão da leitura do versículo atual: oculta o texto para a igreja (F9 ON) e prepara v+1 no Holyrics.
/// 2) Se o pastor comentar/explicar o versículo ou falar de outro assunto: mantém F9 oculto (igreja limpa, pastor vê v+1 no retorno).
/// 3) Se o pastor começar a ler v+1: revela imediatamente (F9 OFF) e passa a acompanhar v+1.
/// </summary>
public sealed class BibleReadingTracker
{
    private readonly BibleReadingOptions _options;
    private readonly List<string> _spokenWindow = [];

    private BibleReadingStage _stage = BibleReadingStage.Idle;
    private BibleReference? _activeReference;
    private BibleReference? _stagedReference;
    private string? _previousVerseText;
    private double _verseActivatedAtSeconds = -1e9;

    public BibleReadingTracker(BibleReadingOptions? options = null)
    {
        _options = options ?? new BibleReadingOptions();
    }

    public BibleReadingStage Stage => _stage;
    public BibleReference? ActiveReference => _activeReference;
    public BibleReference? StagedReference => _stagedReference;
    public bool IsStagedHidden => _stage == BibleReadingStage.StagedHiddenNext;

    public BibleReadingTrackerState CaptureState() =>
        new(
            _stage,
            _activeReference,
            _stagedReference,
            _previousVerseText,
            _verseActivatedAtSeconds,
            [.. _spokenWindow]);

    public void RestoreState(BibleReadingTrackerState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _stage = state.Stage;
        _activeReference = state.ActiveReference;
        _stagedReference = state.StagedReference;
        _previousVerseText = state.PreviousVerseText;
        _verseActivatedAtSeconds = state.VerseActivatedAtSeconds;
        _spokenWindow.Clear();
        _spokenWindow.AddRange(state.SpokenWindow);
    }

    public void Reset()
    {
        _stage = BibleReadingStage.Idle;
        _activeReference = null;
        _stagedReference = null;
        _previousVerseText = null;
        _verseActivatedAtSeconds = -1e9;
        _spokenWindow.Clear();
    }

    /// <summary>
    /// Inicia o acompanhamento da leitura de um versículo visível na tela (seleção por voz ou manual).
    /// </summary>
    public void StartReading(BibleReference reference, double timestampSeconds)
    {
        ArgumentNullException.ThrowIfNull(reference);
        _stage = BibleReadingStage.ReadingCurrent;
        _activeReference = reference;
        _stagedReference = null;
        _previousVerseText = null;
        _verseActivatedAtSeconds = timestampSeconds;
        _spokenWindow.Clear();
    }

    /// <summary>
    /// Promove um versículo preparado em backstage (F9 oculto) para leitura ativa visível
    /// (por exemplo, quando o operador clica manualmente em "F9 · Mostrar Texto").
    /// </summary>
    public void PromoteStagedToReading(double timestampSeconds)
    {
        if (_stage != BibleReadingStage.StagedHiddenNext || _stagedReference is null)
        {
            return;
        }

        _activeReference = _stagedReference;
        _stagedReference = null;
        _previousVerseText = null;
        _stage = BibleReadingStage.ReadingCurrent;
        _verseActivatedAtSeconds = timestampSeconds;
        _spokenWindow.Clear();
    }

    /// <summary>
    /// Avalia um novo trecho falado (delta + fullText opcional) frente ao contexto textual do versículo atual e do próximo.
    /// Atualiza o estado interno somente quando ocorre transição; o chamador pode reverter com
    /// <see cref="CaptureState"/>/<see cref="RestoreState"/> caso o envio HTTP falhe.
    /// </summary>
    public BibleReadingDecision Update(
        string spokenDelta,
        double timestampSeconds,
        BibleReadingContext context,
        string? fullWindowText = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (_stage == BibleReadingStage.Idle)
        {
            // Versículo já estava selecionado antes do áudio iniciar: entra em leitura sem atraso artificial.
            StartReading(context.CurrentReference, -1e9);
        }

        string[] deltaTokens = TextNormalizer.Tokenize(spokenDelta);
        string[] fullTokens = TextNormalizer.Tokenize(fullWindowText);
        if (deltaTokens.Length == 0 && fullTokens.Length == 0)
        {
            return EvaluateSilence(timestampSeconds, context);
        }

        if (_verseActivatedAtSeconds > -1e8 && timestampSeconds < _verseActivatedAtSeconds)
        {
            _verseActivatedAtSeconds = timestampSeconds;
            _spokenWindow.Clear();
        }

        if (deltaTokens.Length > 0)
        {
            AppendSpokenTokens(deltaTokens);
        }

        if (_stage == BibleReadingStage.StagedHiddenNext)
        {
            return EvaluateStagedReveal(timestampSeconds, context, fullTokens);
        }

        if (_stage == BibleReadingStage.GraceNextVisible)
        {
            return EvaluateGraceWindow(timestampSeconds, context, fullTokens, isSilenceTick: false);
        }

        return EvaluateCurrentReadingEnd(timestampSeconds, context, fullTokens);
    }

    /// <summary>
    /// Reavalia a janela já acumulada quando ocorre pausa/silêncio após o fim da leitura
    /// (ex.: se o último trecho chegou durante a janela mínima inicial ou se expirou o delay de leitura contínua).
    /// </summary>
    public BibleReadingDecision EvaluateSilence(double timestampSeconds, BibleReadingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (_stage == BibleReadingStage.GraceNextVisible)
        {
            return EvaluateGraceWindow(timestampSeconds, context, [], isSilenceTick: true);
        }

        if (_stage == BibleReadingStage.ReadingCurrent && _spokenWindow.Count >= 2)
        {
            return EvaluateCurrentReadingEnd(timestampSeconds, context, []);
        }

        return _stage == BibleReadingStage.StagedHiddenNext
            ? new BibleReadingDecision(BibleReadingAction.KeepStagedHidden, _stagedReference, 0.0, $"Mantendo {(_stagedReference ?? context.CurrentReference).Formatted} em backstage (F9 oculto).")
            : new BibleReadingDecision(BibleReadingAction.None, null, 0.0, "Sem novas palavras.");
    }

    private BibleReadingDecision EvaluateCurrentReadingEnd(
        double timestampSeconds,
        BibleReadingContext context,
        string[] fullTokens)
    {
        double elapsed = timestampSeconds - _verseActivatedAtSeconds;
        if (_verseActivatedAtSeconds > -1e8 && elapsed < _options.MinSecondsBeforeEndDetection)
        {
            return new BibleReadingDecision(
                BibleReadingAction.None,
                null,
                0.0,
                $"Aguardando leitura de {context.CurrentReference.Formatted} ({elapsed:0.0}s)...");
        }

        string[] verseTokens = TextNormalizer.Tokenize(context.CurrentVerseText);
        if (verseTokens.Length < 2)
        {
            return new BibleReadingDecision(BibleReadingAction.None, null, 0.0, "Texto do versículo insuficiente para rastreamento.");
        }

        string[] spokenArr = [.. _spokenWindow];
        TailMatchResult tailFromDelta = ComputeTailMatch(spokenArr, verseTokens);
        TailMatchResult tailFromFull = fullTokens.Length >= 2
            ? ComputeTailMatch(fullTokens, verseTokens)
            : new TailMatchResult(0.0, 0, false, -1);

        bool useFullForTail = tailFromFull.Score > tailFromDelta.Score
            || (Math.Abs(tailFromFull.Score - tailFromDelta.Score) < 0.02 && tailFromFull.FinalContentMatched && !tailFromDelta.FinalContentMatched);

        TailMatchResult tail = useFullForTail ? tailFromFull : tailFromDelta;
        string[] activeSpokenForAfterTail = useFullForTail ? fullTokens : spokenArr;

        double threshold = context.IsApproximateReference
            ? _options.ApproximateEndTailThreshold
            : _options.ExactEndTailThreshold;

        int verseContentCount = CountContentTokens(verseTokens);
        int minTailContent = verseTokens.Length <= 5
            ? Math.Max(1, Math.Min(2, verseContentCount))
            : Math.Min(2, Math.Max(1, verseContentCount));

        double coverageDelta = ComputeVerseCoverage(spokenArr, verseTokens);
        double coverageFull = fullTokens.Length >= 2 ? ComputeVerseCoverage(fullTokens, verseTokens) : 0.0;
        double coverage = Math.Max(coverageDelta, coverageFull);

        // Para versículos mais longos (>= 10 tokens), evita falso positivo quando o pastor apenas cita
        // 2 palavras do final sem ter lido o versículo: exige cobertura do corpo (>= 25%) OU >= 3 palavras
        // de conteúdo em ordem compacta na cláusula final.
        bool hasEnoughReadingEvidence = verseTokens.Length < 10
            || coverage >= 0.25
            || tail.ContentMatches >= 3;

        // Para texto aproximado de consulta (ex.: Bíblia Livre vs ARA/ACF com final diferente tipo "para sempre" vs "por longos dias"),
        // aceita também alta cobertura do versículo (>= 0.58) com pelo menos 2 palavras da cláusula final.
        bool reachedEnd = (tail.Score >= threshold
                && tail.ContentMatches >= minTailContent
                && tail.FinalContentMatched
                && hasEnoughReadingEvidence)
            || (context.IsApproximateReference
                && coverage >= 0.58
                && tail.Score >= 0.42
                && tail.ContentMatches >= 2);

        if (!reachedEnd)
        {
            return new BibleReadingDecision(
                BibleReadingAction.None,
                null,
                tail.Score,
                $"Acompanhando leitura de {context.CurrentReference.Formatted} (fim {tail.Score:P0} · cob. {coverage:P0}).");
        }

        // Fim do capítulo (sem próximo versículo conhecido): oculta com F9 sem fabricar v+1.
        if (context.NextReference is null || string.IsNullOrWhiteSpace(context.NextVerseText))
        {
            _stage = BibleReadingStage.Idle;
            _activeReference = context.CurrentReference;
            _stagedReference = null;
            _previousVerseText = context.CurrentVerseText;
            _spokenWindow.Clear();

            return new BibleReadingDecision(
                BibleReadingAction.HideAtEndOfChapter,
                context.CurrentReference,
                tail.Score,
                $"Leitura de {context.CurrentReference.Formatted} concluída (fim do capítulo) — ocultando texto (F9).");
        }

        // Verifica se o pastor já emendou a leitura de v+1 no mesmo chunk (após a cláusula final de v).
        if (tail.EndSpokenIndex >= 0 && tail.EndSpokenIndex + 1 < activeSpokenForAfterTail.Length)
        {
            string[] afterTail = activeSpokenForAfterTail[(tail.EndSpokenIndex + 1)..];
            if (afterTail.Length >= 3)
            {
                string[] nextTokens = TextNormalizer.Tokenize(context.NextVerseText);
                RevealMatchResult immediateReveal = ComputeRevealMatch(afterTail, nextTokens);
                double revealThreshold = context.IsApproximateReference
                    ? _options.ApproximateRevealThreshold
                    : _options.ExactRevealThreshold;
                int minRevealContent = Math.Min(2, Math.Max(1, CountContentTokens(nextTokens)));

                if (immediateReveal.Score >= revealThreshold && immediateReveal.ContentMatches >= minRevealContent)
                {
                    _stage = BibleReadingStage.ReadingCurrent;
                    _activeReference = context.NextReference;
                    _stagedReference = null;
                    _previousVerseText = context.CurrentVerseText;
                    _verseActivatedAtSeconds = timestampSeconds;
                    _spokenWindow.Clear();
                    _spokenWindow.AddRange(afterTail);

                    return new BibleReadingDecision(
                        BibleReadingAction.AdvanceVisible,
                        context.NextReference,
                        immediateReveal.Score,
                        $"Leitura continuou direto em {context.NextReference.Formatted} — avançando visível ({context.SourceLabel}).");
                }
            }
        }

        // Comportamento calibrado: avança visível para v+1 e abre janela de leitura contínua (padrão 2,5s).
        // Se o pastor continuar lendo v+1, mantém visível sem piscar F9; se comentar ou pausar, oculta com F9 (backstage).
        if (_options.ContinuousReadingGraceSeconds > 0.0)
        {
            _stage = BibleReadingStage.GraceNextVisible;
            _activeReference = context.NextReference;
            _stagedReference = context.NextReference;
            _previousVerseText = context.CurrentVerseText;
            _verseActivatedAtSeconds = timestampSeconds;
            _spokenWindow.Clear();

            return new BibleReadingDecision(
                BibleReadingAction.AdvanceGraceVisible,
                context.NextReference,
                tail.Score,
                $"Fim de {context.CurrentReference.Formatted} ({tail.Score:P0}) → {context.NextReference.Formatted} visível (aguardando {_options.ContinuousReadingGraceSeconds:0.0}s p/ leitura contínua ou F9).");
        }

        // Modo sem delay (ContinuousReadingGraceSeconds <= 0): oculta imediatamente com F9 e prepara v+1 no backstage.
        _stage = BibleReadingStage.StagedHiddenNext;
        _activeReference = context.CurrentReference;
        _stagedReference = context.NextReference;
        _previousVerseText = context.CurrentVerseText;
        _verseActivatedAtSeconds = timestampSeconds;
        _spokenWindow.Clear();

        return new BibleReadingDecision(
            BibleReadingAction.StageNextHidden,
            context.NextReference,
            tail.Score,
            $"Fim da leitura de {context.CurrentReference.Formatted} ({tail.Score:P0}) — F9 oculto e {context.NextReference.Formatted} preparado no backstage.");
    }

    private BibleReadingDecision EvaluateGraceWindow(
        double timestampSeconds,
        BibleReadingContext context,
        string[] fullTokens,
        bool isSilenceTick)
    {
        BibleReference graceRef = _stagedReference ?? context.CurrentReference;
        string[] nextTokens = TextNormalizer.Tokenize(context.CurrentVerseText);
        double elapsed = _verseActivatedAtSeconds > -1e8
            ? Math.Max(0.0, timestampSeconds - _verseActivatedAtSeconds)
            : _options.ContinuousReadingGraceSeconds;

        string[] spokenArr = [.. _spokenWindow];
        RevealMatchResult nextMatch = nextTokens.Length > 0 && spokenArr.Length >= 2
            ? ComputeRevealMatch(spokenArr, nextTokens)
            : new RevealMatchResult(0.0, 0, false);

        double prevScore = 0.0;
        if (!string.IsNullOrWhiteSpace(_previousVerseText) && spokenArr.Length >= 2)
        {
            string[] prevTokens = TextNormalizer.Tokenize(_previousVerseText);
            prevScore = ComputeRevealMatch(spokenArr, prevTokens).Score;
        }

        double threshold = context.IsApproximateReference
            ? _options.ApproximateRevealThreshold
            : _options.ExactRevealThreshold;

        int totalNextContent = CountContentTokens(nextTokens);
        int minContent = totalNextContent <= 2
            ? Math.Max(1, totalNextContent)
            : (nextMatch.OpeningMatched ? 2 : 3);

        bool beatsPrevious = nextMatch.Score >= prevScore + _options.RevealMarginOverPrevious
            || (nextMatch.ContentMatches >= 4 && nextMatch.Score >= prevScore);

        // 1) Pastor continuou lendo v+1 dentro do delay: confirma leitura contínua SEM piscar F9!
        if (nextTokens.Length > 0 && nextMatch.Score >= threshold && nextMatch.ContentMatches >= minContent && beatsPrevious)
        {
            _stage = BibleReadingStage.ReadingCurrent;
            _activeReference = graceRef;
            _stagedReference = null;
            _verseActivatedAtSeconds = timestampSeconds;

            return new BibleReadingDecision(
                BibleReadingAction.ConfirmContinuousReading,
                graceRef,
                nextMatch.Score,
                $"Leitura contínua confirmada em {graceRef.Formatted} ({nextMatch.Score:P0}) — mantido visível sem F9.");
        }

        // 2) Pastor começou claramente a explicar/falar outro assunto: oculta com F9 sem precisar esperar o delay inteiro.
        bool clearOffVerseSpeech = !isSilenceTick
            && spokenArr.Length >= _options.EarlyOffVerseMinWords
            && elapsed >= _options.EarlyOffVerseHideSeconds
            && (nextMatch.Score < 0.35 || prevScore >= nextMatch.Score + 0.08);

        if (clearOffVerseSpeech)
        {
            _stage = BibleReadingStage.StagedHiddenNext;
            _stagedReference = graceRef;
            _verseActivatedAtSeconds = timestampSeconds;
            _spokenWindow.Clear();

            return new BibleReadingDecision(
                BibleReadingAction.HideGraceToBackstage,
                graceRef,
                nextMatch.Score,
                $"Comentário/fala fora de {graceRef.Formatted} detectada — F9 oculto ({graceRef.Formatted} mantido no backstage).");
        }

        // 3) Silêncio ou fala indecisa excedeu a janela de tolerância (ex.: 2,5s): oculta com F9 mantendo v+1 no backstage.
        if (elapsed >= _options.ContinuousReadingGraceSeconds)
        {
            _stage = BibleReadingStage.StagedHiddenNext;
            _stagedReference = graceRef;
            _verseActivatedAtSeconds = timestampSeconds;
            _spokenWindow.Clear();

            return new BibleReadingDecision(
                BibleReadingAction.HideGraceToBackstage,
                graceRef,
                nextMatch.Score,
                $"Pausa após leitura ({elapsed:0.0}s) — F9 oculto ({graceRef.Formatted} pronto no backstage caso retome a leitura).");
        }

        double remaining = Math.Max(0.0, _options.ContinuousReadingGraceSeconds - elapsed);
        return new BibleReadingDecision(
            BibleReadingAction.None,
            graceRef,
            nextMatch.Score,
            $"Aguardando leitura contínua de {graceRef.Formatted} ({remaining:0.0}s antes de ocultar com F9)...");
    }

    private BibleReadingDecision EvaluateStagedReveal(
        double timestampSeconds,
        BibleReadingContext context,
        string[] fullTokens)
    {
        BibleReference stagedRef = _stagedReference ?? context.CurrentReference;
        string stagedText = context.CurrentVerseText;
        string[] nextTokens = TextNormalizer.Tokenize(stagedText);
        if (nextTokens.Length == 0)
        {
            return new BibleReadingDecision(
                BibleReadingAction.KeepStagedHidden,
                stagedRef,
                0.0,
                $"Mantendo {stagedRef.Formatted} oculto (F9) — sem texto de referência.");
        }

        string[] spokenArr = [.. _spokenWindow];
        RevealMatchResult nextMatch = ComputeRevealMatch(spokenArr, nextTokens);
        double prevScore = 0.0;
        if (!string.IsNullOrWhiteSpace(_previousVerseText))
        {
            string[] prevTokens = TextNormalizer.Tokenize(_previousVerseText);
            prevScore = ComputeRevealMatch(spokenArr, prevTokens).Score;
        }

        // Após 3,5 s em backstage a janela de 4 s do Whisper já saiu do versículo anterior;
        // usa também fullTokens como rede de segurança contra tremor de delta.
        double stagedElapsed = timestampSeconds - _verseActivatedAtSeconds;
        if (fullTokens.Length >= 3 && (_verseActivatedAtSeconds <= -1e8 || stagedElapsed >= 3.5))
        {
            RevealMatchResult fullNextMatch = ComputeRevealMatch(fullTokens, nextTokens);
            if (fullNextMatch.Score > nextMatch.Score)
            {
                nextMatch = fullNextMatch;
                if (!string.IsNullOrWhiteSpace(_previousVerseText))
                {
                    string[] prevTokens = TextNormalizer.Tokenize(_previousVerseText);
                    prevScore = ComputeRevealMatch(fullTokens, prevTokens).Score;
                }
            }
        }

        double threshold = context.IsApproximateReference
            ? _options.ApproximateRevealThreshold
            : _options.ExactRevealThreshold;

        int totalNextContent = CountContentTokens(nextTokens);
        int minContent = totalNextContent <= 2
            ? Math.Max(1, totalNextContent)
            : (nextMatch.OpeningMatched ? 2 : 3);

        bool beatsPrevious = nextMatch.Score >= prevScore + _options.RevealMarginOverPrevious
            || (nextMatch.ContentMatches >= 4 && nextMatch.Score >= prevScore);

        if (nextMatch.Score >= threshold && nextMatch.ContentMatches >= minContent && beatsPrevious)
        {
            _stage = BibleReadingStage.ReadingCurrent;
            _activeReference = stagedRef;
            _stagedReference = null;
            _verseActivatedAtSeconds = timestampSeconds;
            // Mantém as palavras já faladas de v+1 na janela para detectar o fim de v+1 sem perder o contexto.

            return new BibleReadingDecision(
                BibleReadingAction.RevealStagedVerse,
                stagedRef,
                nextMatch.Score,
                $"Leitura de {stagedRef.Formatted} detectada ({nextMatch.Score:P0}) — revelando texto (F9 OFF).");
        }

        return new BibleReadingDecision(
            BibleReadingAction.KeepStagedHidden,
            stagedRef,
            nextMatch.Score,
            $"Mantendo {stagedRef.Formatted} em backstage (F9 oculto · leitura {nextMatch.Score:P0}, ant. {prevScore:P0}).");
    }

    private void AppendSpokenTokens(string[] deltaTokens)
    {
        const int MaxWindowTokens = 44;
        foreach (string tok in deltaTokens)
        {
            _spokenWindow.Add(tok);
        }

        if (_spokenWindow.Count > MaxWindowTokens)
        {
            _spokenWindow.RemoveRange(0, _spokenWindow.Count - MaxWindowTokens);
        }
    }

    private static TailMatchResult ComputeTailMatch(string[] spokenTokens, string[] verseTokens)
    {
        if (spokenTokens.Length == 0 || verseTokens.Length == 0)
        {
            return new TailMatchResult(0.0, 0, false, -1);
        }

        int[] candidateLens = verseTokens.Length <= 5
            ? [verseTokens.Length]
            : verseTokens.Length <= 9
                ? [Math.Min(5, verseTokens.Length), Math.Min(6, verseTokens.Length)]
                : [5, 6];

        TailMatchResult best = new(0.0, 0, false, -1);

        foreach (int len in candidateLens.Distinct())
        {
            int tailStart = verseTokens.Length - len;
            ReadOnlySpan<string> tailTokens = verseTokens.AsSpan(tailStart, len);

            // Identifica o índice (dentro da cauda) das últimas 2 palavras de conteúdo (ou última palavra se muito curta)
            int lastContentIdx = -1;
            int prevContentIdx = -1;
            for (int i = tailTokens.Length - 1; i >= 0; i--)
            {
                if (tailTokens[i].Length >= 4)
                {
                    if (lastContentIdx < 0)
                    {
                        lastContentIdx = i;
                    }
                    else if (prevContentIdx < 0)
                    {
                        prevContentIdx = i;
                        break;
                    }
                }
            }

            if (lastContentIdx < 0)
            {
                lastContentIdx = tailTokens.Length - 1;
            }

            // Avalia sub-janelas compactas no final da fala recente (até 18 tokens atrás para cobrir emenda em v+1)
            int searchStart = Math.Max(0, spokenTokens.Length - Math.Max(len + 12, 18));
            int maxSpan = Math.Min(spokenTokens.Length - searchStart, len + 5);

            for (int winStart = searchStart; winStart < spokenTokens.Length; winStart++)
            {
                int winLen = Math.Min(maxSpan, spokenTokens.Length - winStart);
                if (winLen < Math.Min(2, len))
                {
                    continue;
                }

                ReadOnlySpan<string> spokenSlice = spokenTokens.AsSpan(winStart, winLen);
                AlignmentDetail detail = AlignPatternInSlice(tailTokens, spokenSlice);
                bool finalHit = detail.MatchedPatternIndices.Contains(lastContentIdx)
                    || (prevContentIdx >= 0 && detail.MatchedPatternIndices.Contains(prevContentIdx) && detail.ContentMatches >= 2);

                int absEndIdx = detail.LastMatchedSliceIndex >= 0 ? winStart + detail.LastMatchedSliceIndex : -1;

                if (detail.Score > best.Score
                    || (Math.Abs(detail.Score - best.Score) < 0.01 && finalHit && !best.FinalContentMatched))
                {
                    best = new TailMatchResult(detail.Score, detail.ContentMatches, finalHit, absEndIdx);
                }
            }
        }

        return best;
    }

    private static RevealMatchResult ComputeRevealMatch(string[] spokenTokens, string[] targetVerseTokens)
    {
        if (spokenTokens.Length < 2 || targetVerseTokens.Length == 0)
        {
            return new RevealMatchResult(0.0, 0, false);
        }

        // Janela recente da fala pós-ocultação (até 16 tokens)
        int spokenStart = Math.Max(0, spokenTokens.Length - 16);
        ReadOnlySpan<string> recentSpoken = spokenTokens.AsSpan(spokenStart);

        // 1) Abertura do versículo (primeiros 4..9 tokens) — caso mais comum e rápido
        int openingLen = Math.Min(targetVerseTokens.Length, Math.Clamp(recentSpoken.Length, 4, 9));
        ReadOnlySpan<string> openingTarget = targetVerseTokens.AsSpan(0, openingLen);
        AlignmentDetail openingDetail = AlignPatternInSlice(openingTarget, recentSpoken);
        RevealMatchResult best = new(openingDetail.Score, openingDetail.ContentMatches, OpeningMatched: true);

        // Também testa os primeiros 5 tokens quando a fala ainda está bem no início de v+1
        if (targetVerseTokens.Length >= 5 && recentSpoken.Length >= 3)
        {
            AlignmentDetail shortOpen = AlignPatternInSlice(targetVerseTokens.AsSpan(0, 5), recentSpoken);
            if (shortOpen.Score > best.Score)
            {
                best = new RevealMatchResult(shortOpen.Score, shortOpen.ContentMatches, OpeningMatched: true);
            }
        }

        // 2) Se Whisper perdeu as 1-3 primeiras palavras do versículo, procura janela compacta dentro do versículo
        if (targetVerseTokens.Length > 6 && recentSpoken.Length >= 4)
        {
            int winLen = Math.Min(targetVerseTokens.Length, Math.Clamp(recentSpoken.Length, 5, 8));
            int maxOffset = Math.Min(targetVerseTokens.Length - winLen, 6);
            for (int offset = 1; offset <= maxOffset; offset++)
            {
                AlignmentDetail mid = AlignPatternInSlice(targetVerseTokens.AsSpan(offset, winLen), recentSpoken);
                double penalized = Math.Max(0.0, mid.Score - 0.03);
                if (penalized > best.Score)
                {
                    best = new RevealMatchResult(penalized, mid.ContentMatches, OpeningMatched: offset <= 2);
                }
            }
        }

        return best;
    }

    private static double ComputeVerseCoverage(string[] spokenTokens, string[] verseTokens)
    {
        if (spokenTokens.Length == 0 || verseTokens.Length == 0)
        {
            return 0.0;
        }

        // Usa os últimos tokens da janela proporcionais ao tamanho do versículo
        int take = Math.Min(spokenTokens.Length, verseTokens.Length + 10);
        ReadOnlySpan<string> slice = spokenTokens.AsSpan(spokenTokens.Length - take, take);
        AlignmentDetail detail = AlignPatternInSlice(verseTokens, slice);
        return detail.Score;
    }

    /// <summary>
    /// Alinhamento monotônico ponderado de <paramref name="pattern"/> dentro de <paramref name="slice"/>.
    /// Palavras de conteúdo (&gt;= 4 caracteres) têm peso 1.5; conectivos curtos têm peso 0.6.
    /// Tolerância fonética/morfologia leve (&gt;= 0.70) para absorver diferenças entre traduções (ex.: ARA vs Bíblia Livre)
    /// e pequenas trocas do Whisper sem dar falsos positivos em sermão livre.
    /// </summary>
    private static AlignmentDetail AlignPatternInSlice(ReadOnlySpan<string> pattern, ReadOnlySpan<string> slice)
    {
        int n = pattern.Length;
        int m = slice.Length;
        if (n == 0 || m == 0)
        {
            return new AlignmentDetail(0.0, 0, -1, []);
        }

        double[,] dp = new double[n + 1, m + 1];
        double totalWeight = 0.0;
        for (int i = 0; i < n; i++)
        {
            totalWeight += pattern[i].Length >= 4 ? 1.5 : 0.6;
        }

        for (int i = 1; i <= n; i++)
        {
            double w = pattern[i - 1].Length >= 4 ? 1.5 : 0.6;
            for (int j = 1; j <= m; j++)
            {
                double best = Math.Max(dp[i - 1, j], dp[i, j - 1]);
                double sim = TokenSimilarity(pattern[i - 1], slice[j - 1]);
                if (sim > 0.0)
                {
                    double diag = dp[i - 1, j - 1] + (w * sim);
                    if (diag > best)
                    {
                        best = diag;
                    }
                }

                dp[i, j] = best;
            }
        }

        // Backtrack para coletar índices casados no pattern e último índice na fala
        HashSet<int> matchedPatternIndices = [];
        int contentMatches = 0;
        int lastSliceIndex = -1;
        int pi = n;
        int sj = m;
        while (pi > 0 && sj > 0)
        {
            double w = pattern[pi - 1].Length >= 4 ? 1.5 : 0.6;
            double sim = TokenSimilarity(pattern[pi - 1], slice[sj - 1]);
            if (sim > 0.0 && Math.Abs(dp[pi, sj] - (dp[pi - 1, sj - 1] + (w * sim))) < 1e-6)
            {
                matchedPatternIndices.Add(pi - 1);
                if (pattern[pi - 1].Length >= 4)
                {
                    contentMatches++;
                }

                if (lastSliceIndex < 0)
                {
                    lastSliceIndex = sj - 1;
                }

                pi--;
                sj--;
            }
            else if (dp[pi - 1, sj] >= dp[pi, sj - 1])
            {
                pi--;
            }
            else
            {
                sj--;
            }
        }

        double score = totalWeight > 0.0 ? Math.Clamp(dp[n, m] / totalWeight, 0.0, 1.0) : 0.0;
        return new AlignmentDetail(score, contentMatches, lastSliceIndex, matchedPatternIndices);
    }

    private static double TokenSimilarity(string a, string b)
    {
        double baseSim = TextNormalizer.TokenFuzzySimilarity(a, b);
        if (baseSim > 0.0)
        {
            return baseSim;
        }

        // Tolerância leve para flexões verbais/plurais em traduções distintas (ex.: "falta" vs "faltara", "pereca" vs "perecera")
        if (a.Length >= 5 && b.Length >= 5)
        {
            int minLen = Math.Min(a.Length, b.Length);
            int maxLen = Math.Max(a.Length, b.Length);
            if ((a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal))
                && (double)minLen / maxLen >= 0.70)
            {
                return (double)minLen / maxLen;
            }
        }

        return 0.0;
    }

    private static int CountContentTokens(ReadOnlySpan<string> tokens)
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

    private readonly record struct TailMatchResult(double Score, int ContentMatches, bool FinalContentMatched, int EndSpokenIndex);
    private readonly record struct RevealMatchResult(double Score, int ContentMatches, bool OpeningMatched);
    private readonly record struct AlignmentDetail(double Score, int ContentMatches, int LastMatchedSliceIndex, HashSet<int> MatchedPatternIndices);
}
