namespace AgenteMultimidia.Core.Audit;

public enum AuditEventKind
{
    TranscriptChunk,
    SlideTransition,
    BibleReference,
    TextVisibility,
    ModeSwitch,
    ControlState,

    /// <summary>Tempos de uma janela de áudio; fica no arquivo, fora da linha do tempo e das métricas do relatório.</summary>
    WindowTrace,

    /// <summary>Uma tentativa da busca automática de músicas, com ou sem resultado.</summary>
    SongSearch
}

public enum AuditEventOrigin
{
    Automatic,
    Manual,
    RemoteSync,
    System
}

public enum AuditExecutionMode
{
    Shadow,
    Live
}

/// <summary>
/// Distingue explicitamente observação passiva, simulação SHADOW, envio HTTP sem retorno
/// (como ShowVerse/ActionNext/ShowLyrics/SetF9 no Holyrics), confirmação retornada,
/// bloqueios por guarda/pausa e falhas.
/// </summary>
public enum AuditActionOutcome
{
    Observed,
    SimulatedShadow,
    SentUnconfirmed,
    Confirmed,
    BlockedPaused,
    BlockedGuard,
    Failed
}

public enum AuditVerdict
{
    Unreviewed,
    Correct,
    Incorrect,
    Missed
}

public sealed record AuditLogEntry(
    string EntryId,
    DateTimeOffset TimestampUtc,
    double? SessionSeconds,
    string EventId,
    string EventName,
    string SessionId,
    string? CorrelationId,
    AuditEventKind Kind,
    AuditEventOrigin Origin,
    AuditExecutionMode ExecutionMode,
    AuditActionOutcome Outcome,
    string Phase,
    string? TranscriptDelta = null,
    string? TranscriptFull = null,
    string? SongTitle = null,
    int? FromSlideIndex = null,
    int? ToSlideIndex = null,
    string? ActionLabel = null,
    string? BibleReference = null,
    string? BibleVersion = null,
    string? VoiceCommand = null,
    double? SimilarityScore = null,
    string? Detail = null,
    WindowTiming? Timing = null);

/// <summary>
/// Tempos em milissegundos contados a partir do fim da janela de áudio (<see cref="AuditLogEntry.SessionSeconds"/>).
/// </summary>
/// <param name="Input">"texto", "repetido" (sem palavras novas), "sem_texto" ou "silencio" (nem chegou ao reconhecimento).</param>
public sealed record WindowTiming(
    string Input,
    double WindowSeconds,
    double? InferenceMs,
    double? AsrReturnedMs,
    double? DecidedMs,
    double? SendStartedMs,
    double? SendFinishedMs,
    bool BlockedByCooldown,
    bool SendFailed);

public sealed record AuditEntryEvaluation(
    string EntryId,
    AuditVerdict Verdict,
    DateTimeOffset EvaluatedAtUtc,
    string? Note = null);

public sealed record EventLogSummary(
    string EventId,
    string EventName,
    DateTimeOffset FirstEntryUtc,
    DateTimeOffset LastEntryUtc,
    int EntryCount,
    int SessionCount)
{
    public string DisplayLabel =>
        $"{EventName} · {LastEntryUtc.ToLocalTime():dd/MM HH:mm} · {EntryCount} reg. · {SessionCount} sess.";

    public override string ToString() => DisplayLabel;
}

public sealed record EventAuditMetrics(
    int TotalEntries,
    int TranscriptChunks,
    int EvaluableActions,
    int AutomaticActions,
    int ManualActions,
    int ShadowActions,
    int LiveSentUnconfirmed,
    int ConfirmedActions,
    int BlockedActions,
    int FailedActions,
    int EvaluatedCount,
    int UnreviewedActionCount,
    int CorrectCount,
    int IncorrectCount,
    int MissedCount,
    double? AssertivenessRate,
    double? AverageAlgorithmSimilarity,
    int SkippedCorruptedLines);

public sealed record EventAuditReport(
    string EventId,
    string EventName,
    IReadOnlyList<AuditLogEntry> Entries,
    IReadOnlyDictionary<string, AuditEntryEvaluation> Evaluations,
    EventAuditMetrics Metrics);

/// <summary>
/// Calcula métricas honestas de relatório por evento, mantendo separação estrita entre
/// similaridade/confiança do algoritmo e assertividade avaliada por julgamento humano.
/// </summary>
public static class AuditReportCalculator
{
    public static bool IsEvaluableAction(AuditLogEntry entry) =>
        entry.Kind is AuditEventKind.SlideTransition
            or AuditEventKind.BibleReference
            or AuditEventKind.TextVisibility
            or AuditEventKind.ModeSwitch;

    public static EventAuditReport BuildReport(
        string eventId,
        string eventName,
        IReadOnlyList<AuditLogEntry> entries,
        IReadOnlyDictionary<string, AuditEntryEvaluation> evaluations,
        int skippedCorruptedLines = 0)
    {
        entries = [.. entries.Where(e => e.Kind != AuditEventKind.WindowTrace)];
        int transcriptChunks = 0;
        int evaluableActions = 0;
        int autoActions = 0;
        int manualActions = 0;
        int shadowActions = 0;
        int liveSentUnconfirmed = 0;
        int confirmedActions = 0;
        int blockedActions = 0;
        int failedActions = 0;

        int evaluatedCount = 0;
        int unreviewedActions = 0;
        int correctCount = 0;
        int incorrectCount = 0;
        int missedCount = 0;

        double similaritySum = 0.0;
        int similarityCount = 0;

        foreach (AuditLogEntry entry in entries)
        {
            if (entry.Kind == AuditEventKind.TranscriptChunk)
            {
                transcriptChunks++;
            }

            if (entry.SimilarityScore is double sim && sim > 0.0)
            {
                similaritySum += sim;
                similarityCount++;
            }

            bool isAction = IsEvaluableAction(entry);
            if (isAction)
            {
                evaluableActions++;
                if (entry.Origin == AuditEventOrigin.Automatic)
                {
                    autoActions++;
                }
                else if (entry.Origin == AuditEventOrigin.Manual)
                {
                    manualActions++;
                }

                switch (entry.Outcome)
                {
                    case AuditActionOutcome.SimulatedShadow:
                        shadowActions++;
                        break;
                    case AuditActionOutcome.SentUnconfirmed:
                        liveSentUnconfirmed++;
                        break;
                    case AuditActionOutcome.Confirmed:
                        confirmedActions++;
                        break;
                    case AuditActionOutcome.BlockedPaused:
                    case AuditActionOutcome.BlockedGuard:
                        blockedActions++;
                        break;
                    case AuditActionOutcome.Failed:
                        failedActions++;
                        break;
                }
            }

            if (evaluations.TryGetValue(entry.EntryId, out AuditEntryEvaluation? eval)
                && eval.Verdict != AuditVerdict.Unreviewed)
            {
                evaluatedCount++;
                switch (eval.Verdict)
                {
                    case AuditVerdict.Correct:
                        correctCount++;
                        break;
                    case AuditVerdict.Incorrect:
                        incorrectCount++;
                        break;
                    case AuditVerdict.Missed:
                        missedCount++;
                        break;
                }
            }
            else if (isAction)
            {
                unreviewedActions++;
            }
        }

        double? assertiveness = evaluatedCount > 0
            ? Math.Round(correctCount / (double)evaluatedCount, 4)
            : null;
        double? avgSim = similarityCount > 0
            ? Math.Round(similaritySum / similarityCount, 4)
            : null;

        EventAuditMetrics metrics = new(
            TotalEntries: entries.Count,
            TranscriptChunks: transcriptChunks,
            EvaluableActions: evaluableActions,
            AutomaticActions: autoActions,
            ManualActions: manualActions,
            ShadowActions: shadowActions,
            LiveSentUnconfirmed: liveSentUnconfirmed,
            ConfirmedActions: confirmedActions,
            BlockedActions: blockedActions,
            FailedActions: failedActions,
            EvaluatedCount: evaluatedCount,
            UnreviewedActionCount: unreviewedActions,
            CorrectCount: correctCount,
            IncorrectCount: incorrectCount,
            MissedCount: missedCount,
            AssertivenessRate: assertiveness,
            AverageAlgorithmSimilarity: avgSim,
            SkippedCorruptedLines: skippedCorruptedLines);

        return new EventAuditReport(eventId, eventName, entries, evaluations, metrics);
    }

    public static string FormatAssertivenessSummary(EventAuditMetrics m)
    {
        if (m.EvaluatedCount == 0)
        {
            return m.EvaluableActions == 0
                ? "Sem ações registradas neste evento."
                : $"Assertividade ainda não avaliada (0/{m.EvaluableActions} ações julgadas). Marque acertos/erros/omissões na linha do tempo.";
        }

        double pct = (m.AssertivenessRate ?? 0.0) * 100.0;
        return $"{pct:0.0}% ({m.CorrectCount}/{m.EvaluatedCount} avaliados · {m.IncorrectCount} erros · {m.MissedCount} omissões · {m.UnreviewedActionCount} ações não avaliadas)";
    }
}
