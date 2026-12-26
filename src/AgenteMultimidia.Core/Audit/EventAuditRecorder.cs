using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Discovery;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Core.Orchestration;

namespace AgenteMultimidia.Core.Audit;

/// <summary>
/// Coordena o registro local de eventos correlacionáveis por culto/evento e sessão,
/// isolando qualquer erro de disco para nunca interferir na captura de áudio ou projeção ao vivo.
/// </summary>
public sealed class EventAuditRecorder
{
    private readonly IEventAuditStore _store;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _gate = new();

    private bool _isEnabled;
    private string _eventId;
    private string _eventName;
    private string _sessionId;
    private int _writeFailureCount;
    private string? _lastWriteError;

    public EventAuditRecorder(
        IEventAuditStore store,
        Func<DateTimeOffset>? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        DateTimeOffset now = _clock().ToLocalTime();
        _eventName = $"Culto {now:yyyy-MM-dd}";
        _eventId = BuildSlugEventId(_eventName, now);
        _sessionId = Guid.NewGuid().ToString("N")[..10];
    }

    public IEventAuditStore Store => _store;

    public bool IsEnabled
    {
        get { lock (_gate) { return _isEnabled; } }
        set { lock (_gate) { _isEnabled = value; } }
    }

    public string ActiveEventId
    {
        get { lock (_gate) { return _eventId; } }
    }

    public string ActiveEventName
    {
        get { lock (_gate) { return _eventName; } }
    }

    public string SessionId
    {
        get { lock (_gate) { return _sessionId; } }
    }

    public int WriteFailureCount
    {
        get { lock (_gate) { return _writeFailureCount; } }
    }

    public string? LastWriteError
    {
        get { lock (_gate) { return _lastWriteError; } }
    }

    public void ConfigureEvent(string? eventId, string? eventName)
    {
        lock (_gate)
        {
            DateTimeOffset now = _clock().ToLocalTime();
            _eventName = string.IsNullOrWhiteSpace(eventName) ? $"Culto {now:yyyy-MM-dd}" : eventName.Trim();
            _eventId = string.IsNullOrWhiteSpace(eventId)
                ? BuildSlugEventId(_eventName, now)
                : eventId.Trim();
        }
    }

    public (string EventId, string EventName) StartNewEvent(string? customName = null)
    {
        lock (_gate)
        {
            DateTimeOffset now = _clock().ToLocalTime();
            _eventName = string.IsNullOrWhiteSpace(customName)
                ? $"Culto {now:yyyy-MM-dd HH:mm}"
                : customName.Trim();
            string baseId = BuildSlugEventId(_eventName, now);
            _eventId = $"{baseId}_{now:HHmmss}";
            _sessionId = Guid.NewGuid().ToString("N")[..10];
            return (_eventId, _eventName);
        }
    }

    public string StartNewSession()
    {
        lock (_gate)
        {
            _sessionId = Guid.NewGuid().ToString("N")[..10];
            return _sessionId;
        }
    }

    public static string NewCorrelationId() => Guid.NewGuid().ToString("N")[..12];

    public Task RecordTranscriptChunkAsync(
        string correlationId,
        string phase,
        string? deltaText,
        string? fullText,
        double sessionSeconds,
        double latencyMs,
        bool shadowMode,
        CancellationToken cancellationToken = default)
    {
        return RecordSafeAsync(
            CreateEntry(
                correlationId,
                AuditEventKind.TranscriptChunk,
                AuditEventOrigin.Automatic,
                shadowMode,
                AuditActionOutcome.Observed,
                phase,
                sessionSeconds: sessionSeconds,
                transcriptDelta: deltaText,
                transcriptFull: fullText,
                detail: latencyMs > 0 ? $"STT {latencyMs:0} ms" : null),
            cancellationToken);
    }

    /// <summary>Registra o que a busca automática ouviu, pesquisou, comparou e concluiu.</summary>
    public Task RecordSongSearchAsync(
        string? correlationId,
        string evidence,
        SongDiscoveryResult result,
        bool discarded,
        double sessionSeconds,
        bool shadowMode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        string queries = result.Queries.Count == 0 ? "nenhuma" : string.Join(" | ", result.Queries);
        string candidates = result.Candidates.Count == 0
            ? "nenhuma"
            : string.Join("; ", result.Candidates.Take(5).Select(c => $"{c.Song.Title} {c.Score * 100:0}%"));
        return RecordSafeAsync(
            CreateEntry(
                correlationId,
                AuditEventKind.SongSearch,
                AuditEventOrigin.Automatic,
                shadowMode,
                AuditActionOutcome.Observed,
                phase: "Worship",
                sessionSeconds: sessionSeconds,
                transcriptFull: evidence,
                songTitle: result.Match?.Song.Title,
                actionLabel: discarded ? $"{result.Status} (descartado)" : result.Status.ToString(),
                detail: $"{result.Reason}. Pesquisas: {queries}. Comparadas: {candidates}."
                    + (discarded ? " Descartado: a música, o modo ou a sessão mudou durante a busca." : string.Empty)),
            cancellationToken);
    }

    /// <summary>Registra os tempos de uma janela de áudio, inclusive das que não geraram texto novo ou troca.</summary>
    public Task RecordWindowTraceAsync(
        string? correlationId,
        WindowTrace trace,
        string input,
        string phase,
        double windowEndSeconds,
        double windowSeconds,
        double inferenceMs,
        string? fullText,
        string? songTitle,
        bool shadowMode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(trace);
        if (!IsEnabled)
        {
            return Task.CompletedTask;
        }

        AlignmentDecision? decision = trace.Decision;
        bool changed = decision is not null && decision.Action != AlignmentAction.Hold;
        AuditLogEntry entry = CreateEntry(
            correlationId,
            AuditEventKind.WindowTrace,
            AuditEventOrigin.Automatic,
            shadowMode,
            trace.SendFailed ? AuditActionOutcome.Failed
                : !changed ? AuditActionOutcome.Observed
                : shadowMode ? AuditActionOutcome.SimulatedShadow
                : AuditActionOutcome.SentUnconfirmed,
            phase,
            sessionSeconds: windowEndSeconds,
            transcriptFull: fullText,
            songTitle: songTitle,
            fromSlideIndex: decision?.CurrentIndex,
            toSlideIndex: decision?.TargetIndex,
            actionLabel: decision?.Action.ToString(),
            similarityScore: decision?.Confidence,
            detail: decision?.Reason);

        return RecordSafeAsync(
            entry with
            {
                Timing = new WindowTiming(
                    input,
                    Math.Round(windowSeconds, 2),
                    inferenceMs > 0 ? Math.Round(inferenceMs, 1) : null,
                    trace.MillisecondsSinceCapture(trace.AsrReturnedAt),
                    trace.MillisecondsSinceCapture(trace.DecidedAt),
                    trace.MillisecondsSinceCapture(trace.SendStartedAt),
                    trace.MillisecondsSinceCapture(trace.SendFinishedAt),
                    decision?.IsCooldownHold ?? false,
                    trace.SendFailed)
            },
            cancellationToken);
    }

    public Task RecordWorshipDecisionAsync(
        string? correlationId,
        AlignmentDecision decision,
        string? songTitle,
        double? sessionSeconds,
        bool shadowMode,
        AuditEventOrigin origin = AuditEventOrigin.Automatic,
        bool requiresManualSongOpen = false,
        bool reopenedInHolyrics = false,
        bool reopenSimulatedInShadow = false,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        AuditActionOutcome outcome;
        string actionLabel;

        if (reopenedInHolyrics)
        {
            outcome = AuditActionOutcome.SentUnconfirmed;
            actionLabel = "ReopenSong (ShowLyrics)";
        }
        else if (reopenSimulatedInShadow)
        {
            outcome = AuditActionOutcome.SimulatedShadow;
            actionLabel = "ReopenSong (SHADOW)";
        }
        else if (requiresManualSongOpen)
        {
            outcome = AuditActionOutcome.BlockedGuard;
            actionLabel = $"{decision.Action} (local — reabrir música no Holyrics)";
        }
        else if (decision.Action == AlignmentAction.Hold)
        {
            outcome = AuditActionOutcome.Observed;
            actionLabel = "Hold";
        }
        else
        {
            outcome = shadowMode ? AuditActionOutcome.SimulatedShadow : AuditActionOutcome.SentUnconfirmed;
            actionLabel = decision.Action.ToString();
        }

        return RecordSafeAsync(
            CreateEntry(
                correlationId,
                AuditEventKind.SlideTransition,
                origin,
                shadowMode,
                outcome,
                phase: "Worship",
                sessionSeconds: sessionSeconds,
                songTitle: songTitle,
                fromSlideIndex: decision.CurrentIndex,
                toSlideIndex: decision.TargetIndex,
                actionLabel: actionLabel,
                similarityScore: decision.Confidence > 0 ? decision.Confidence : null,
                detail: note ?? decision.Reason),
            cancellationToken);
    }

    public Task RecordManualSlideAsync(
        string? songTitle,
        int fromSlideIndex,
        int toSlideIndex,
        bool shadowMode,
        bool succeeded,
        string? detail = null,
        CancellationToken cancellationToken = default)
    {
        AuditActionOutcome outcome = !succeeded
            ? AuditActionOutcome.Failed
            : shadowMode
                ? AuditActionOutcome.SimulatedShadow
                : AuditActionOutcome.SentUnconfirmed;

        return RecordSafeAsync(
            CreateEntry(
                correlationId: null,
                AuditEventKind.SlideTransition,
                AuditEventOrigin.Manual,
                shadowMode,
                outcome,
                phase: "Worship",
                songTitle: songTitle,
                fromSlideIndex: fromSlideIndex,
                toSlideIndex: toSlideIndex,
                actionLabel: "ManualSlide",
                detail: detail),
            cancellationToken);
    }

    public Task RecordBibleResultAsync(
        string? correlationId,
        BibleProjectionResult result,
        double? sessionSeconds,
        bool shadowMode,
        AuditEventOrigin origin = AuditEventOrigin.Automatic,
        CancellationToken cancellationToken = default)
    {
        if (result.Status == BibleProjectionStatus.Ignored)
        {
            return Task.CompletedTask;
        }

        AuditActionOutcome outcome = result.Status switch
        {
            BibleProjectionStatus.ProjectedLive => AuditActionOutcome.SentUnconfirmed,
            BibleProjectionStatus.SimulatedShadow => AuditActionOutcome.SimulatedShadow,
            BibleProjectionStatus.StagedHiddenNext
                or BibleProjectionStatus.RevealedStaged
                or BibleProjectionStatus.HiddenEndOfChapter =>
                    shadowMode ? AuditActionOutcome.SimulatedShadow : AuditActionOutcome.SentUnconfirmed,
            BibleProjectionStatus.DetectedPaused => AuditActionOutcome.BlockedPaused,
            BibleProjectionStatus.DuplicateSuppressed
                or BibleProjectionStatus.BoundaryReached
                or BibleProjectionStatus.ChapterLimitUnknown => AuditActionOutcome.BlockedGuard,
            _ => AuditActionOutcome.Observed
        };

        string actionLabel = result.NavigationCommand is not null
            ? $"VoiceNav:{result.NavigationCommand.Direction}"
            : result.Status switch
            {
                BibleProjectionStatus.StagedHiddenNext => "AutoStageNext (F9 ON)",
                BibleProjectionStatus.RevealedStaged => "AutoReveal (F9 OFF)",
                BibleProjectionStatus.HiddenEndOfChapter => "AutoHideEndOfChapter (F9 ON)",
                _ => result.Status.ToString()
            };

        return RecordSafeAsync(
            CreateEntry(
                correlationId,
                AuditEventKind.BibleReference,
                origin,
                shadowMode,
                outcome,
                phase: "Sermon",
                sessionSeconds: sessionSeconds,
                actionLabel: actionLabel,
                bibleReference: result.Reference?.Formatted,
                bibleVersion: result.Reference?.Version,
                voiceCommand: result.NavigationCommand?.MatchedPhrase,
                detail: result.Note ?? (result.Reference?.IsImplicitVerseOne == true ? "Capítulo sem versículo → v.1" : null)),
            cancellationToken);
    }

    public Task RecordF9Async(
        bool hidden,
        bool shadowMode,
        AuditEventOrigin origin,
        bool succeeded,
        double? sessionSeconds = null,
        string? detail = null,
        string phase = "Worship",
        CancellationToken cancellationToken = default)
    {
        AuditActionOutcome outcome = !succeeded
            ? AuditActionOutcome.Failed
            : shadowMode
                ? AuditActionOutcome.SimulatedShadow
                : AuditActionOutcome.SentUnconfirmed;

        return RecordSafeAsync(
            CreateEntry(
                correlationId: null,
                AuditEventKind.TextVisibility,
                origin,
                shadowMode,
                outcome,
                phase: phase,
                sessionSeconds: sessionSeconds,
                actionLabel: hidden ? "F9:Hide" : "F9:Show",
                detail: detail),
            cancellationToken);
    }

    public Task RecordModeSwitchAsync(
        string? correlationId,
        string fromPhase,
        string toPhase,
        AuditEventOrigin origin,
        bool shadowMode,
        AuditActionOutcome outcome,
        double? sessionSeconds = null,
        string? detail = null,
        CancellationToken cancellationToken = default)
    {
        return RecordSafeAsync(
            CreateEntry(
                correlationId,
                AuditEventKind.ModeSwitch,
                origin,
                shadowMode,
                outcome,
                phase: toPhase,
                sessionSeconds: sessionSeconds,
                actionLabel: $"{fromPhase} -> {toPhase}",
                detail: detail),
            cancellationToken);
    }

    public Task RecordControlStateAsync(
        string actionLabel,
        bool shadowMode,
        string phase,
        string? detail = null,
        CancellationToken cancellationToken = default)
    {
        return RecordSafeAsync(
            CreateEntry(
                correlationId: null,
                AuditEventKind.ControlState,
                AuditEventOrigin.Manual,
                shadowMode,
                AuditActionOutcome.Observed,
                phase: phase,
                actionLabel: actionLabel,
                detail: detail),
            cancellationToken);
    }

    public Task RecordFailureAsync(
        string? correlationId,
        AuditEventKind kind,
        AuditEventOrigin origin,
        string phase,
        bool shadowMode,
        string actionLabel,
        string errorDetail,
        double? sessionSeconds = null,
        string? bibleRef = null,
        string? bibleVersion = null,
        CancellationToken cancellationToken = default)
    {
        return RecordSafeAsync(
            CreateEntry(
                correlationId,
                kind,
                origin,
                shadowMode,
                AuditActionOutcome.Failed,
                phase: phase,
                sessionSeconds: sessionSeconds,
                actionLabel: actionLabel,
                bibleReference: bibleRef,
                bibleVersion: bibleVersion,
                detail: errorDetail),
            cancellationToken);
    }

    public async Task RecordSafeAsync(AuditLogEntry entry, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            return;
        }

        try
        {
            await _store.AppendAsync(entry, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lock (_gate)
            {
                _writeFailureCount++;
                _lastWriteError = ex.Message;
            }
        }
    }

    private AuditLogEntry CreateEntry(
        string? correlationId,
        AuditEventKind kind,
        AuditEventOrigin origin,
        bool shadowMode,
        AuditActionOutcome outcome,
        string phase,
        double? sessionSeconds = null,
        string? transcriptDelta = null,
        string? transcriptFull = null,
        string? songTitle = null,
        int? fromSlideIndex = null,
        int? toSlideIndex = null,
        string? actionLabel = null,
        string? bibleReference = null,
        string? bibleVersion = null,
        string? voiceCommand = null,
        double? similarityScore = null,
        string? detail = null)
    {
        string eventId;
        string eventName;
        string sessionId;
        lock (_gate)
        {
            eventId = _eventId;
            eventName = _eventName;
            sessionId = _sessionId;
        }

        return new AuditLogEntry(
            EntryId: Guid.NewGuid().ToString("N")[..12],
            TimestampUtc: _clock(),
            SessionSeconds: sessionSeconds,
            EventId: eventId,
            EventName: eventName,
            SessionId: sessionId,
            CorrelationId: correlationId,
            Kind: kind,
            Origin: origin,
            ExecutionMode: shadowMode ? AuditExecutionMode.Shadow : AuditExecutionMode.Live,
            Outcome: outcome,
            Phase: phase,
            TranscriptDelta: transcriptDelta,
            TranscriptFull: transcriptFull,
            SongTitle: songTitle,
            FromSlideIndex: fromSlideIndex,
            ToSlideIndex: toSlideIndex,
            ActionLabel: actionLabel,
            BibleReference: bibleReference,
            BibleVersion: bibleVersion,
            VoiceCommand: voiceCommand,
            SimilarityScore: similarityScore,
            Detail: detail);
    }

    private static string BuildSlugEventId(string name, DateTimeOffset ts)
    {
        string norm = Alignment.TextNormalizer.Normalize(name);
        string slug = string.IsNullOrWhiteSpace(norm)
            ? "culto"
            : string.Join('-', norm.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (slug.Length > 36)
        {
            slug = slug[..36].TrimEnd('-');
        }

        return $"{ts:yyyy-MM-dd}_{slug}";
    }
}
