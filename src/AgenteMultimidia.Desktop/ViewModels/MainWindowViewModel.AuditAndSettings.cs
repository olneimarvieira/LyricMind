using AgenteMultimidia.Core.Audit;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Infrastructure.Persistence;
using AgenteMultimidia.Infrastructure.Projection;

namespace AgenteMultimidia.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private async Task LoadSettingsAsync()
    {
        _isLoadingSettings = true;
        try
        {
            AppSettings settings = await _settingsStore.LoadAsync();
            HolyricsUrl = settings.HolyricsBaseUrl;
            HolyricsToken = settings.HolyricsToken;
            SelectedBibleVersion = settings.DefaultBibleVersion;
            if (!string.IsNullOrWhiteSpace(settings.AudioDeviceName) && AudioSources.Contains(settings.AudioDeviceName))
            {
                SelectedAudioSource = settings.AudioDeviceName;
            }

            // Regra absoluta de segurança de cabine: o LyricMind SEMPRE abre em SHADOW MODE.
            ShadowMode = true;
            _themeController.LoadFromSettings(settings.Theme, DetectSystemIsDark());
            ApplyTheme(_themeController.SelectedTheme);
            RaiseThemePropertiesChanged();

            AuditLogRetentionDays = settings.AuditLogRetentionDays;
            AuditLogDirectory = settings.AuditLogDirectory ?? string.Empty;
            _auditStore.SetStorageDirectory(AuditLogDirectory);
            RaisePropertyChanged(nameof(AuditStoragePath));
            if (!string.IsNullOrWhiteSpace(settings.ActiveEventId) || !string.IsNullOrWhiteSpace(settings.ActiveEventName))
            {
                _auditRecorder.ConfigureEvent(settings.ActiveEventId, settings.ActiveEventName);
            }

            ActiveEventName = _auditRecorder.ActiveEventName;
            RaisePropertyChanged(nameof(ActiveEventIdBadge));
            EnableAuditLogging = settings.EnableAuditLogging;

            _holyrics.Configure(HolyricsUrl, HolyricsToken);
            if (_settingsStore.LastWarning is { } warning)
            {
                ShowStatusEverywhere(warning);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStatusEverywhere($"Não foi possível ler as configurações salvas: {SanitizeForUi(ex.Message)}");
        }
        finally
        {
            _isLoadingSettings = false;
        }

        try
        {
            await _auditStore.MigrateLegacyLogsAsync();
            int pruned = await _auditStore.PruneExpiredEventsAsync(AuditLogRetentionDays);
            if (pruned > 0)
            {
                AuditReportStatusMessage = $"{pruned} evento(s) expirado(s) removido(s) pela retenção ({AuditLogRetentionDays} dias).";
            }

            await RefreshAuditEventsAsync();
            await RefreshTransitionMemoryStatsAsync();
        }
        catch (Exception ex)
        {
            AuditReportStatusMessage = $"Aviso ao carregar logs locais: {SanitizeForUi(ex.Message)}";
        }

        // Se já houver URL e token salvos, ativa sincronização automática somente leitura do Holyrics
        if (!string.IsNullOrWhiteSpace(HolyricsUrl) && !string.IsNullOrWhiteSpace(HolyricsToken))
        {
            StartHolyricsPolling();
            _ = SyncFromHolyricsAsync(showFeedback: false);
        }
    }

    private async Task SaveSettingsAsync()
    {
        string normalizedUrl = HolyricsClient.NormalizeBaseUrl(HolyricsUrl);
        string cleanToken = (HolyricsToken ?? string.Empty).Trim();
        _auditRecorder.ConfigureEvent(_auditRecorder.ActiveEventId, ActiveEventName);
        AppSettings settings = await _settingsStore.UpdateAsync(current =>
        {
            current.HolyricsBaseUrl = string.IsNullOrWhiteSpace(normalizedUrl) ? (HolyricsUrl ?? string.Empty).Trim() : normalizedUrl;
            current.HolyricsToken = cleanToken;
            current.DefaultBibleVersion = SelectedBibleVersion;
            current.AudioDeviceName = SelectedAudioSource;
            current.StartInShadowMode = true;
            current.Theme = SelectedTheme;
            ApplyAuditSettings(current);
        });
        _auditStore.SetStorageDirectory(settings.AuditLogDirectory);
        await _auditStore.MigrateLegacyLogsAsync();
        RaisePropertyChanged(nameof(AuditStoragePath));
        HolyricsUrl = settings.HolyricsBaseUrl;
        HolyricsToken = settings.HolyricsToken;
        _holyrics.Configure(settings.HolyricsBaseUrl, settings.HolyricsToken);
        SetupMessage = _settingsStore.LastWarning is { } warning
            ? $"Configurações salvas. {warning}"
            : "Configurações salvas localmente ✓";
        if (!string.IsNullOrWhiteSpace(settings.HolyricsBaseUrl) && !string.IsNullOrWhiteSpace(settings.HolyricsToken))
        {
            StartHolyricsPolling();
            _ = SyncFromHolyricsAsync(showFeedback: false);
        }
    }

    private void ApplyAuditSettings(AppSettings settings)
    {
        settings.EnableAuditLogging = EnableAuditLogging;
        settings.AuditLogRetentionDays = AuditLogRetentionDays;
        settings.AuditLogDirectory = AuditLogDirectory.Trim();
        settings.ActiveEventId = _auditRecorder.ActiveEventId;
        settings.ActiveEventName = _auditRecorder.ActiveEventName;
    }

    private async Task PersistAuditSettingsOnlyAsync()
    {
        try
        {
            await _settingsStore.UpdateAsync(ApplyAuditSettings);
        }
        catch
        {
            // Não interrompe a operação caso settings.json esteja indisponível.
        }
    }

    private async Task StartNewEventAsync()
    {
        (string eventId, string eventName) = _auditRecorder.StartNewEvent(ActiveEventName);
        _isLoadingSettings = true;
        try
        {
            ActiveEventName = eventName;
        }
        finally
        {
            _isLoadingSettings = false;
        }

        RaisePropertyChanged(nameof(ActiveEventIdBadge));
        await PersistAuditSettingsOnlyAsync();
        AuditReportStatusMessage = EnableAuditLogging
            ? $"Novo evento iniciado: “{eventName}” ({eventId})."
            : $"Evento preparado: “{eventName}” ({eventId}). Ative o registro local para gravar.";
        await RefreshAuditEventsAsync();
    }

    private async Task RefreshAuditEventsAsync()
    {
        try
        {
            string? previousId = _selectedReportEvent?.EventId;
            IReadOnlyList<EventLogSummary> events = await _auditStore.ListEventsAsync();

            SavedEvents.Clear();
            foreach (EventLogSummary ev in events)
            {
                SavedEvents.Add(ev);
            }

            if (SavedEvents.Count == 0)
            {
                _selectedReportEvent = null;
                RaisePropertyChanged(nameof(SelectedReportEvent));
                AuditTimeline.Clear();
                AuditReportHeadline = "Nenhum evento gravado localmente";
                AuditAssertivenessSummary = "Sem registros locais para avaliar.";
                AuditSimilaritySummary = "Similaridade média do algoritmo (não é taxa de acerto): —";
                AuditOutcomesSummary = "SHADOW: 0 · Enviado s/ retorno: 0 · Confirmado: 0 · Bloqueado: 0 · Falha: 0";
                if (_auditRecorder.WriteFailureCount > 0)
                {
                    AuditReportStatusMessage = $"Falhas ao gravar log: {_auditRecorder.WriteFailureCount} ({_auditRecorder.LastWriteError}).";
                }
                else
                {
                    AuditReportStatusMessage = EnableAuditLogging
                        ? $"Registro ativo para “{ActiveEventName}”. Os eventos aparecerão aqui após o primeiro trecho/ação."
                        : "Nenhum evento gravado ainda. Ative o registro local acima para gravar eventos deste culto.";
                }

                return;
            }

            EventLogSummary target = SavedEvents.FirstOrDefault(e => e.EventId == previousId)
                ?? SavedEvents.FirstOrDefault(e => e.EventId == _auditRecorder.ActiveEventId)
                ?? SavedEvents[0];

            _selectedReportEvent = target;
            RaisePropertyChanged(nameof(SelectedReportEvent));
            await LoadSelectedAuditReportAsync();
        }
        catch (Exception ex)
        {
            AuditReportStatusMessage = $"Erro ao listar eventos locais: {SanitizeForUi(ex.Message)}";
        }
    }

    private async Task LoadSelectedAuditReportAsync()
    {
        if (_selectedReportEvent is null)
        {
            return;
        }

        try
        {
            EventAuditReport report = await _auditStore.LoadReportAsync(_selectedReportEvent.EventId);
            ApplyAuditReportToUi(report);
        }
        catch (Exception ex)
        {
            AuditReportStatusMessage = $"Erro ao carregar relatório: {SanitizeForUi(ex.Message)}";
        }
    }

    private void ApplyAuditReportToUi(EventAuditReport report)
    {
        AuditTimeline.Clear();
        for (int i = report.Entries.Count - 1; i >= 0; i--)
        {
            AuditLogEntry entry = report.Entries[i];
            AuditVerdict verdict = report.Evaluations.TryGetValue(entry.EntryId, out AuditEntryEvaluation? eval)
                ? eval.Verdict
                : AuditVerdict.Unreviewed;

            AuditTimeline.Add(new AuditTimelineItemViewModel(
                entry,
                verdict,
                (item, newVerdict) => EvaluateAuditEntryAsync(report.EventId, item, newVerdict)));
        }

        EventAuditMetrics m = report.Metrics;
        AuditReportHeadline = $"{report.EventName} · {m.TotalEntries} registros ({m.TranscriptChunks} Whisper · {m.EvaluableActions} ações: {m.AutomaticActions} auto / {m.ManualActions} manual)";
        AuditAssertivenessSummary = AuditReportCalculator.FormatAssertivenessSummary(m);
        AuditSimilaritySummary = m.AverageAlgorithmSimilarity is double avg
            ? $"Similaridade média do algoritmo (não é taxa de acerto): {avg * 100:0.0}%"
            : "Similaridade média do algoritmo (não é taxa de acerto): —";
        AuditOutcomesSummary = $"SHADOW: {m.ShadowActions} · Enviado s/ retorno: {m.LiveSentUnconfirmed} · Confirmado: {m.ConfirmedActions} · Bloqueado: {m.BlockedActions} · Falha: {m.FailedActions}";

        List<string> notes = [];
        if (m.SkippedCorruptedLines > 0)
        {
            notes.Add($"{m.SkippedCorruptedLines} linha(s) corrompida(s) ignorada(s)");
        }

        if (_auditRecorder.WriteFailureCount > 0)
        {
            notes.Add($"{_auditRecorder.WriteFailureCount} falha(s) de escrita ({_auditRecorder.LastWriteError})");
        }

        AuditReportStatusMessage = notes.Count > 0
            ? string.Join(" · ", notes)
            : "Linha do tempo somente leitura (mais recente no topo) cruzando Whisper, slides e versículos.";
    }

    private async Task EvaluateAuditEntryAsync(string eventId, AuditTimelineItemViewModel item, AuditVerdict verdict)
    {
        try
        {
            AuditEntryEvaluation eval = new(item.EntryId, verdict, DateTimeOffset.UtcNow);
            await _auditStore.SaveEvaluationAsync(eventId, eval);
            item.Verdict = verdict;

            EventAuditReport updated = await _auditStore.LoadReportAsync(eventId);
            EventAuditMetrics m = updated.Metrics;
            AuditAssertivenessSummary = AuditReportCalculator.FormatAssertivenessSummary(m);
            AuditReportStatusMessage = $"Avaliação salva localmente ({item.VerdictLabel}).";
        }
        catch (Exception ex)
        {
            AuditReportStatusMessage = $"Erro ao salvar avaliação: {SanitizeForUi(ex.Message)}";
        }
    }

    private async Task DeleteSelectedEventAsync()
    {
        if (_selectedReportEvent is null)
        {
            return;
        }

        try
        {
            EventLogSummary target = _selectedReportEvent;
            string name = target.EventName;
            if (!await ConfirmDestructiveAsync(
                "Apagar evento",
                $"Apagar o log e as avaliações de “{name}”? Não é possível desfazer.",
                "Apagar"))
            {
                return;
            }

            await _auditStore.DeleteEventAsync(target.EventId);
            AuditReportStatusMessage = $"Evento “{name}” removido do disco local.";
            await RefreshAuditEventsAsync();
            await RefreshTransitionMemoryStatsAsync();
        }
        catch (Exception ex)
        {
            AuditReportStatusMessage = $"Erro ao apagar evento: {SanitizeForUi(ex.Message)}";
        }
    }

    private async Task DeleteAllEventsAsync()
    {
        try
        {
            if (!await ConfirmDestructiveAsync(
                "Limpar todos os logs",
                $"Apagar todos os logs de eventos do LyricMind em {AuditStoragePath}? Não é possível desfazer.",
                "Apagar todos"))
            {
                return;
            }

            int removed = await _auditStore.DeleteAllEventsAsync();
            await RefreshAuditEventsAsync();
            AuditReportStatusMessage = removed > 0
                ? $"{removed} arquivo(s) de log removido(s) da pasta local."
                : "Nenhum arquivo de log encontrado para remover.";
        }
        catch (Exception ex)
        {
            AuditReportStatusMessage = $"Erro ao limpar logs: {SanitizeForUi(ex.Message)}";
        }
    }

    private async Task ApplyAuditLogDirectoryAsync()
    {
        try
        {
            string trimmed = AuditLogDirectory.Trim();
            _auditStore.SetStorageDirectory(trimmed);
            await _auditStore.MigrateLegacyLogsAsync();
            AuditLogDirectory = trimmed;
            RaisePropertyChanged(nameof(AuditStoragePath));
            await PersistAuditSettingsOnlyAsync();
            AuditReportStatusMessage = string.IsNullOrWhiteSpace(trimmed)
                ? $"Pasta de logs restaurada para o padrão: {AuditStoragePath}"
                : $"Pasta de logs atualizada para: {AuditStoragePath}";
            await RefreshAuditEventsAsync();
        }
        catch (Exception ex)
        {
            AuditReportStatusMessage = $"Pasta de logs inválida: {SanitizeForUi(ex.Message)}";
        }
    }

    private async Task RefreshTransitionMemoryStatsAsync()
    {
        try
        {
            Core.Abstractions.SongTransitionMemoryStats stats = await _transitionStore.GetStatsAsync();
            TransitionMemorySummary = stats.TransitionCount > 0
                ? $"SQLite local (lyricmind.db): {stats.SongCount} música(s) · {stats.TransitionCount} rota(s) · {stats.TotalObservations} transição(ões) registrada(s)."
                : "SQLite local (lyricmind.db): pronto — nenhuma transição aprendida ainda (aprende apenas em operação ao vivo).";
        }
        catch (Exception ex)
        {
            TransitionMemorySummary = $"Aviso SQLite local: {SanitizeForUi(ex.Message)}";
        }
    }

    private async Task ClearCurrentSongLearningAsync()
    {
        if (string.IsNullOrWhiteSpace(_runner.CurrentSongSignature))
        {
            SetupMessage = "Nenhuma música carregada no momento para limpar aprendizado.";
            return;
        }

        try
        {
            await _transitionStore.ClearSongAsync(_runner.CurrentSongSignature);
            _runner.Tracker?.SetTransitionPriors(null);
            await RefreshTransitionMemoryStatsAsync();
            SetupMessage = $"Aprendizado limpo para “{SongTitle}”.";
        }
        catch (Exception ex)
        {
            SetupMessage = $"Erro ao limpar aprendizado da música: {SanitizeForUi(ex.Message)}";
        }
    }

    private async Task ClearAllLearningAsync()
    {
        try
        {
            if (!await ConfirmDestructiveAsync(
                "Limpar aprendizado",
                "Apagar as transições aprendidas de todas as músicas? Não é possível desfazer.",
                "Apagar tudo"))
            {
                return;
            }

            await _transitionStore.ClearAllAsync();
            _runner.Tracker?.SetTransitionPriors(null);
            await RefreshTransitionMemoryStatsAsync();
            SetupMessage = "Todo o histórico de pesos aprendidos no SQLite foi limpo ✓";
        }
        catch (Exception ex)
        {
            SetupMessage = $"Erro ao limpar banco de aprendizado: {SanitizeForUi(ex.Message)}";
        }
    }
}
