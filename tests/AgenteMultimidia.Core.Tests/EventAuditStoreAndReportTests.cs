using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Audit;
using AgenteMultimidia.Core.Bible;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Core.Orchestration;
using AgenteMultimidia.Infrastructure.Persistence;
using Xunit;

namespace AgenteMultimidia.Core.Tests;

public sealed class EventAuditStoreAndReportTests : IDisposable
{
    private readonly string _tempDir;

    public EventAuditStoreAndReportTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lyricmind-audit-tests-{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Limpeza best-effort de diretório temporário de teste.
        }
    }

    [Fact]
    public async Task Recorder_IsDisabledByDefault_AndWritesNothingUntilEnabled()
    {
        JsonlEventAuditStore store = new(_tempDir);
        EventAuditRecorder recorder = new(store);

        Assert.False(recorder.IsEnabled);

        await recorder.RecordTranscriptChunkAsync(
            EventAuditRecorder.NewCorrelationId(),
            "Worship",
            "toda honra e gratidao",
            "toda honra e gratidao",
            1.2,
            180,
            shadowMode: true);

        IReadOnlyList<EventLogSummary> events = await store.ListEventsAsync();
        Assert.Empty(events);
        Assert.False(Directory.Exists(_tempDir));
    }

    [Fact]
    public async Task MultipleSessionsAndRestarts_GroupUnderSameCultoEvent_WhileNewEventSeparates()
    {
        DateTimeOffset t0 = new(2026, 12, 20, 22, 0, 0, TimeSpan.Zero);
        DateTimeOffset now = t0;
        JsonlEventAuditStore store = new(_tempDir, () => now);

        // Sessão 1 (primeira execução do processo durante o Culto Domingo Noite)
        EventAuditRecorder run1 = new(store, () => now) { IsEnabled = true };
        run1.ConfigureEvent("2026-12-20_culto-domingo-noite", "Culto Domingo Noite");
        await run1.RecordTranscriptChunkAsync("corr-1", "Worship", "ao romper da nova aurora", "ao romper da nova aurora", 2.0, 210, shadowMode: true);

        // Simula reinício do app ou reabertura do microfone no mesmo culto
        now = t0.AddMinutes(12);
        EventAuditRecorder run2 = new(store, () => now) { IsEnabled = true };
        run2.ConfigureEvent("2026-12-20_culto-domingo-noite", "Culto Domingo Noite");
        await run2.RecordTranscriptChunkAsync("corr-2", "Sermon", "romanos oito vinte e oito", "romanos oito vinte e oito", 4.5, 195, shadowMode: false);

        // Novo culto distinto
        now = t0.AddDays(3);
        (string secondEventId, _) = run2.StartNewEvent("Culto Quarta Oração");
        await run2.RecordTranscriptChunkAsync("corr-3", "Worship", "toda honra e gratidao", "toda honra e gratidao", 1.0, 150, shadowMode: true);

        IReadOnlyList<EventLogSummary> summaries = await store.ListEventsAsync();
        Assert.Equal(2, summaries.Count);

        EventLogSummary domingo = Assert.Single(summaries, s => s.EventId == "2026-12-20_culto-domingo-noite");
        Assert.Equal("Culto Domingo Noite", domingo.EventName);
        Assert.Equal(2, domingo.EntryCount);
        Assert.Equal(2, domingo.SessionCount);

        EventLogSummary quarta = Assert.Single(summaries, s => s.EventId == secondEventId);
        Assert.Equal("Culto Quarta Oração", quarta.EventName);
        Assert.Equal(1, quarta.EntryCount);
        Assert.Equal(1, quarta.SessionCount);
    }

    [Fact]
    public async Task FullTimeline_CorrelatesWhisperAndActions_AndDistinguishesOutcomes()
    {
        DateTimeOffset now = new(2026, 12, 20, 23, 0, 0, TimeSpan.Zero);
        JsonlEventAuditStore store = new(_tempDir, () => now);
        EventAuditRecorder recorder = new(store, () => now) { IsEnabled = true };
        recorder.ConfigureEvent("2026-12-20_culto-teste", "Culto Teste");

        // 1. Louvor SHADOW correlacionado com Whisper
        string corr1 = "c001";
        await recorder.RecordTranscriptChunkAsync(corr1, "Worship", "toda honra e gratidao", "toda honra e gratidao", 10.0, 240, shadowMode: true);
        now = now.AddMilliseconds(20);
        await recorder.RecordWorshipDecisionAsync(
            corr1,
            new AlignmentDecision(AlignmentAction.Advance, 0, 1, 0.94, "Similaridade alta no próximo slide"),
            "Cântico de Demonstração",
            10.0,
            shadowMode: true);

        // 2. Palavra AO VIVO (envio sem retorno -> SentUnconfirmed) + troca automática de modo
        now = now.AddSeconds(30);
        string corr2 = "c002";
        await recorder.RecordTranscriptChunkAsync(corr2, "Worship", "abra em romanos 8 28", "abra em romanos 8 28", 40.0, 260, shadowMode: false);
        await recorder.RecordModeSwitchAsync(corr2, "Worship", "Sermon", AuditEventOrigin.Automatic, shadowMode: false, AuditActionOutcome.SentUnconfirmed, 40.0, "Versículo detectado");
        BibleReference rom828 = new("Romanos", 8, 28, null, "ARA");
        await recorder.RecordBibleResultAsync(
            corr2,
            new BibleProjectionResult(BibleProjectionStatus.ProjectedLive, rom828, "Romanos", 8),
            40.0,
            shadowMode: false);

        // 3. Comando de voz bloqueado por limite desconhecido do capítulo (BlockedGuard)
        now = now.AddSeconds(15);
        string corr3 = "c003";
        await recorder.RecordTranscriptChunkAsync(corr3, "Sermon", "próximo versículo", "próximo versículo", 55.0, 180, shadowMode: false);
        await recorder.RecordBibleResultAsync(
            corr3,
            new BibleProjectionResult(
                BibleProjectionStatus.ChapterLimitUnknown,
                null,
                "Romanos",
                8,
                NavigationCommand: new BibleVoiceCommand(BibleNavigationDirection.Next, 1, "próximo versículo"),
                Note: "Limite do capítulo desconhecido"),
            55.0,
            shadowMode: false);

        // 4. Sincronização remota confirmada pelo GetCurrentPresentation (Confirmed)
        now = now.AddSeconds(10);
        await recorder.RecordModeSwitchAsync(null, "Sermon", "Worship", AuditEventOrigin.RemoteSync, shadowMode: false, AuditActionOutcome.Confirmed, detail: "Holyrics abriu música");

        // 5. Falha manual de slide (Failed)
        now = now.AddSeconds(5);
        await recorder.RecordManualSlideAsync("Cântico de Demonstração", 1, 2, shadowMode: false, succeeded: false, detail: "HTTP 503");

        // 6. Pausa bloqueando versículo (BlockedPaused)
        now = now.AddSeconds(5);
        await recorder.RecordBibleResultAsync(
            "c004",
            new BibleProjectionResult(BibleProjectionStatus.DetectedPaused, rom828, "Romanos", 8),
            75.0,
            shadowMode: false);

        EventAuditReport report = await store.LoadReportAsync("2026-12-20_culto-teste");

        Assert.Equal(10, report.Entries.Count);
        Assert.Equal(3, report.Metrics.TranscriptChunks);
        Assert.Equal(7, report.Metrics.EvaluableActions);
        Assert.Equal(5, report.Metrics.AutomaticActions);
        Assert.Equal(1, report.Metrics.ManualActions);
        Assert.Equal(1, report.Metrics.ShadowActions);
        Assert.Equal(2, report.Metrics.LiveSentUnconfirmed);
        Assert.Equal(1, report.Metrics.ConfirmedActions);
        Assert.Equal(2, report.Metrics.BlockedActions);
        Assert.Equal(1, report.Metrics.FailedActions);

        // Correlação preservada entre Whisper e decisão de slide
        List<AuditLogEntry> corr1Entries = report.Entries.Where(e => e.CorrelationId == corr1).ToList();
        Assert.Equal(2, corr1Entries.Count);
        Assert.Contains(corr1Entries, e => e.Kind == AuditEventKind.TranscriptChunk);
        Assert.Contains(corr1Entries, e => e.Kind == AuditEventKind.SlideTransition && e.Outcome == AuditActionOutcome.SimulatedShadow);
    }

    [Fact]
    public async Task Assertiveness_IsNeverDerivedFromAlgorithmSimilarity_AndRequiresHumanVerdicts()
    {
        DateTimeOffset now = new(2026, 12, 20, 23, 30, 0, TimeSpan.Zero);
        JsonlEventAuditStore store = new(_tempDir, () => now);
        EventAuditRecorder recorder = new(store, () => now) { IsEnabled = true };
        recorder.ConfigureEvent("2026-12-20_assertividade", "Culto Assertividade");

        await recorder.RecordTranscriptChunkAsync("c1", "Worship", "linha que nao avancou", "linha que nao avancou", 1.0, 140, shadowMode: true);
        await recorder.RecordWorshipDecisionAsync("c2", new AlignmentDecision(AlignmentAction.Advance, 0, 1, 0.96, "Match 1"), "Canção A", 2.0, shadowMode: true);
        await recorder.RecordWorshipDecisionAsync("c3", new AlignmentDecision(AlignmentAction.Advance, 1, 2, 0.92, "Match 2"), "Canção A", 4.0, shadowMode: true);
        await recorder.RecordWorshipDecisionAsync("c4", new AlignmentDecision(AlignmentAction.Jump, 2, 5, 0.88, "Salto"), "Canção A", 6.0, shadowMode: true);
        await recorder.RecordWorshipDecisionAsync("c5", new AlignmentDecision(AlignmentAction.Advance, 5, 6, 0.90, "Match 4"), "Canção A", 8.0, shadowMode: true);

        // Antes de qualquer julgamento humano: similaridade média é alta, mas assertividade DEVE ser null!
        EventAuditReport before = await store.LoadReportAsync("2026-12-20_assertividade");
        Assert.NotNull(before.Metrics.AverageAlgorithmSimilarity);
        Assert.True(before.Metrics.AverageAlgorithmSimilarity > 0.90);
        Assert.Null(before.Metrics.AssertivenessRate);
        Assert.Equal(0, before.Metrics.EvaluatedCount);
        Assert.Equal(4, before.Metrics.UnreviewedActionCount);
        Assert.Contains("ainda não avaliada (0/4 ações julgadas)", AuditReportCalculator.FormatAssertivenessSummary(before.Metrics));

        // Operador avalia: 2 acertos, 1 erro (salto), 1 omissão (chunk que deveria ter avançado), 1 ação sem avaliação
        AuditLogEntry chunkEntry = before.Entries[0];
        AuditLogEntry act1 = before.Entries[1];
        AuditLogEntry act2 = before.Entries[2];
        AuditLogEntry act3 = before.Entries[3];

        await store.SaveEvaluationAsync("2026-12-20_assertividade", new AuditEntryEvaluation(act1.EntryId, AuditVerdict.Correct, now));
        await store.SaveEvaluationAsync("2026-12-20_assertividade", new AuditEntryEvaluation(act2.EntryId, AuditVerdict.Correct, now));
        await store.SaveEvaluationAsync("2026-12-20_assertividade", new AuditEntryEvaluation(act3.EntryId, AuditVerdict.Incorrect, now));
        await store.SaveEvaluationAsync("2026-12-20_assertividade", new AuditEntryEvaluation(chunkEntry.EntryId, AuditVerdict.Missed, now));

        EventAuditReport after = await store.LoadReportAsync("2026-12-20_assertividade");
        Assert.Equal(4, after.Metrics.EvaluatedCount);
        Assert.Equal(2, after.Metrics.CorrectCount);
        Assert.Equal(1, after.Metrics.IncorrectCount);
        Assert.Equal(1, after.Metrics.MissedCount);
        Assert.Equal(1, after.Metrics.UnreviewedActionCount);
        Assert.Equal(0.5, after.Metrics.AssertivenessRate);

        string summary = AuditReportCalculator.FormatAssertivenessSummary(after.Metrics);
        Assert.Contains("50", summary);
        Assert.Contains("2/4 avaliados", summary);
        Assert.Contains("1 erros", summary);
        Assert.Contains("1 omissões", summary);
        Assert.Contains("1 ações não avaliadas", summary);

        // Limpar um julgamento volta para não avaliado e recalcula denominador
        await store.SaveEvaluationAsync("2026-12-20_assertividade", new AuditEntryEvaluation(act3.EntryId, AuditVerdict.Unreviewed, now));
        EventAuditReport cleared = await store.LoadReportAsync("2026-12-20_assertividade");
        Assert.Equal(3, cleared.Metrics.EvaluatedCount);
        Assert.Equal(2, cleared.Metrics.UnreviewedActionCount);
    }

    [Fact]
    public async Task Store_SanitizesSecretsBeforePersisting_AndNeverStoresAudio()
    {
        JsonlEventAuditStore store = new(_tempDir);
        EventAuditRecorder recorder = new(store) { IsEnabled = true };
        recorder.ConfigureEvent("2026-12-20_seguranca", "Culto Segurança");

        await recorder.RecordFailureAsync(
            "c-sec",
            AuditEventKind.BibleReference,
            AuditEventOrigin.Automatic,
            "Sermon",
            shadowMode: false,
            "ShowVerse",
            "POST http://192.168.0.10:8091/api/ShowVerse?token=SEGREDO_REAL_999 falhou com Authorization: Bearer TOKEN_JWT_12345 e api_key=CHAVE_SECRETA");

        string logFile = Path.Combine(_tempDir, "2026-12-20_seguranca.jsonl");
        string rawContent = await File.ReadAllTextAsync(logFile);

        Assert.DoesNotContain("SEGREDO_REAL_999", rawContent);
        Assert.DoesNotContain("TOKEN_JWT_12345", rawContent);
        Assert.DoesNotContain("CHAVE_SECRETA", rawContent);
        Assert.Contains("token=***", rawContent);
        Assert.Contains("Bearer ***", rawContent);
        Assert.Contains("api_key=***", rawContent);
        Assert.DoesNotContain("audioBytes", rawContent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pcm", rawContent, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Store_HandlesMissingDirectory_EmptyEvent_AndCorruptedJsonlGracefully()
    {
        JsonlEventAuditStore store = new(_tempDir);

        // Ausência total de registros
        Assert.Empty(await store.ListEventsAsync());
        EventAuditReport missing = await store.LoadReportAsync("evento-inexistente");
        Assert.Empty(missing.Entries);
        Assert.Equal(0, missing.Metrics.TotalEntries);
        Assert.Null(missing.Metrics.AssertivenessRate);

        // Escreve 1 linha válida + 2 linhas corrompidas + eval.json corrompido
        EventAuditRecorder recorder = new(store) { IsEnabled = true };
        recorder.ConfigureEvent("2026-12-20_corrompido", "Culto Corrompido");
        await recorder.RecordTranscriptChunkAsync("c1", "Worship", "texto valido", "texto valido", 1.0, 120, shadowMode: true);

        string logFile = Path.Combine(_tempDir, "2026-12-20_corrompido.jsonl");
        await File.AppendAllTextAsync(logFile, "{linha truncada sem fechar\n{\"entryId\":\"\"}\n");
        string evalFile = Path.Combine(_tempDir, "2026-12-20_corrompido.eval.json");
        await File.WriteAllTextAsync(evalFile, "{json invalido");

        EventAuditReport report = await store.LoadReportAsync("2026-12-20_corrompido");
        Assert.Single(report.Entries);
        Assert.Equal(2, report.Metrics.SkippedCorruptedLines);
        Assert.Empty(report.Evaluations);
    }

    [Fact]
    public async Task Recorder_IsolatesStoreWriteFailures_WithoutThrowing()
    {
        FailingAuditStore failingStore = new();
        EventAuditRecorder recorder = new(failingStore) { IsEnabled = true };

        Exception? ex = await Record.ExceptionAsync(() =>
            recorder.RecordTranscriptChunkAsync("c1", "Worship", "teste", "teste", 1.0, 100, shadowMode: false));

        Assert.Null(ex);
        Assert.Equal(1, recorder.WriteFailureCount);
        Assert.Contains("Disco cheio", recorder.LastWriteError);
    }

    [Fact]
    public async Task Store_PrunesExpiredEventsDeterministically_AndDeletesSelectedEvent()
    {
        DateTimeOffset now = new(2026, 12, 20, 23, 0, 0, TimeSpan.Zero);
        DateTimeOffset writeClock = now.AddDays(-45);

        JsonlEventAuditStore store = new(_tempDir, () => now);
        EventAuditRecorder recorder = new(store, () => writeClock) { IsEnabled = true };

        // Evento antigo (45 dias atrás) com avaliação
        recorder.ConfigureEvent("2026-11-05_culto-antigo", "Culto Antigo");
        await recorder.RecordTranscriptChunkAsync("c-old", "Worship", "trecho antigo", "trecho antigo", 1.0, 100, shadowMode: true);
        EventAuditReport oldReport = await store.LoadReportAsync("2026-11-05_culto-antigo");
        await store.SaveEvaluationAsync("2026-11-05_culto-antigo", new AuditEntryEvaluation(oldReport.Entries[0].EntryId, AuditVerdict.Correct, writeClock));

        // Evento recente (5 dias atrás)
        writeClock = now.AddDays(-5);
        recorder.ConfigureEvent("2026-12-15_culto-recente", "Culto Recente");
        await recorder.RecordTranscriptChunkAsync("c-new", "Worship", "trecho recente", "trecho recente", 1.0, 100, shadowMode: true);

        int pruned = await store.PruneExpiredEventsAsync(retentionDays: 30);
        Assert.Equal(1, pruned);
        Assert.False(File.Exists(Path.Combine(_tempDir, "2026-11-05_culto-antigo.jsonl")));
        Assert.False(File.Exists(Path.Combine(_tempDir, "2026-11-05_culto-antigo.eval.json")));
        Assert.True(File.Exists(Path.Combine(_tempDir, "2026-12-15_culto-recente.jsonl")));

        // Exclusão manual do evento recente
        await store.DeleteEventAsync("2026-12-15_culto-recente");
        Assert.Empty(await store.ListEventsAsync());
    }

    [Fact]
    public async Task Store_NeverDeletesFilesFromOtherPrograms()
    {
        Directory.CreateDirectory(_tempDir);
        string foreign = Path.Combine(_tempDir, "dataset.jsonl");
        string foreignEval = Path.Combine(_tempDir, "outro.eval.json");
        await File.WriteAllTextAsync(foreign, "{\"entryId\":\"x\",\"valor\":1}\n");
        await File.WriteAllTextAsync(foreignEval, "{}");
        File.SetLastWriteTimeUtc(foreign, DateTime.UtcNow.AddYears(-1));

        JsonlEventAuditStore store = new(_tempDir);
        EventAuditRecorder recorder = new(store) { IsEnabled = true };
        recorder.ConfigureEvent("2026-12-20_culto", "Culto");
        await recorder.RecordTranscriptChunkAsync("c1", "Worship", "texto", "texto", 1.0, 100, shadowMode: true);

        Assert.Equal(0, await store.PruneExpiredEventsAsync(1));
        Assert.Equal(1, await store.DeleteAllEventsAsync());
        Assert.True(File.Exists(foreign));
        Assert.True(File.Exists(foreignEval));
        Assert.Empty(await store.ListEventsAsync());
    }

    [Fact]
    public async Task Store_MigratesOnlyOwnLogsToSubfolder_AndKeepsFolderPermissions()
    {
        Directory.CreateDirectory(_tempDir);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_tempDir, (UnixFileMode)0b111_101_101);
        }

        JsonlEventAuditStore legacy = new(_tempDir);
        EventAuditRecorder recorder = new(legacy) { IsEnabled = true };
        recorder.ConfigureEvent("2026-12-20_culto", "Culto");
        await recorder.RecordTranscriptChunkAsync("c1", "Worship", "texto", "texto", 1.0, 100, shadowMode: true);
        string entryId = (await legacy.LoadReportAsync("2026-12-20_culto")).Entries[0].EntryId;
        await legacy.SaveEvaluationAsync("2026-12-20_culto", new AuditEntryEvaluation(entryId, AuditVerdict.Correct, DateTimeOffset.UtcNow));
        string foreign = Path.Combine(_tempDir, "dataset.jsonl");
        await File.WriteAllTextAsync(foreign, "{\"valor\":1}\n");

        JsonlEventAuditStore store = new();
        store.SetStorageDirectory(_tempDir);
        Assert.Equal(1, await store.MigrateLegacyLogsAsync());
        Assert.Equal(0, await store.MigrateLegacyLogsAsync());

        EventAuditReport report = await store.LoadReportAsync("2026-12-20_culto");
        Assert.Single(report.Entries);
        Assert.Single(report.Evaluations);
        Assert.True(File.Exists(foreign));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal((UnixFileMode)0b111_101_101, File.GetUnixFileMode(_tempDir));
            Assert.Equal((UnixFileMode)0b111_000_000, File.GetUnixFileMode(store.StorageDirectory));
        }
    }

    [Fact]
    public async Task Store_PreservesCorruptedEvaluationsBeforeOverwriting()
    {
        JsonlEventAuditStore store = new(_tempDir);
        Directory.CreateDirectory(_tempDir);
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "ev.eval.json"), "{quebrado");

        await store.SaveEvaluationAsync("ev", new AuditEntryEvaluation("e1", AuditVerdict.Correct, DateTimeOffset.UtcNow));

        string backup = Assert.Single(Directory.GetFiles(_tempDir, "ev.eval.json.corrompido-*"));
        Assert.Equal("{quebrado", await File.ReadAllTextAsync(backup));
        Assert.Contains("e1", await File.ReadAllTextAsync(Path.Combine(_tempDir, "ev.eval.json")));
    }

    private sealed class FailingAuditStore : IEventAuditStore
    {
        public string StorageDirectory => "/dev/null";
        public Task AppendAsync(AuditLogEntry entry, CancellationToken cancellationToken = default) =>
            throw new IOException("Disco cheio simulado");
        public Task<IReadOnlyList<EventLogSummary>> ListEventsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EventLogSummary>>([]);
        public Task<EventAuditReport> LoadReportAsync(string eventId, CancellationToken cancellationToken = default) =>
            throw new IOException("Disco cheio simulado");
        public Task SaveEvaluationAsync(string eventId, AuditEntryEvaluation evaluation, CancellationToken cancellationToken = default) =>
            throw new IOException("Disco cheio simulado");
        public Task<int> PruneExpiredEventsAsync(int retentionDays, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
        public Task<int> DeleteAllEventsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
        public Task DeleteEventAsync(string eventId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
