using System.Globalization;
using AgenteMultimidia.Core.Audit;
using AgenteMultimidia.Core.Bible;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Core.Orchestration;
using Avalonia.Threading;

namespace AgenteMultimidia.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int MaxBibleLogEntries = 100;
    private const int MaxUsedBibleVerses = 50;

    private void AppendBibleLog(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        BibleLog.Insert(0, message);
        while (BibleLog.Count > MaxBibleLogEntries)
        {
            BibleLog.RemoveAt(BibleLog.Count - 1);
        }
    }

    private void AddUsedBibleVerse(BibleReference reference, string statusBadge, string badgeColor)
    {
        string display = $"{reference.Formatted} · {reference.Version}";
        if (UsedBibleVerses.Count > 0
            && string.Equals(UsedBibleVerses[0].DisplayTitle, display, StringComparison.Ordinal)
            && string.Equals(UsedBibleVerses[0].StatusBadge, statusBadge, StringComparison.Ordinal))
        {
            return;
        }

        UsedBibleVerses.Insert(0, new UsedBibleVerseItem(
            reference,
            display,
            DateTimeOffset.Now.ToString("HH:mm"),
            statusBadge,
            badgeColor));

        while (UsedBibleVerses.Count > MaxUsedBibleVerses)
        {
            UsedBibleVerses.RemoveAt(UsedBibleVerses.Count - 1);
        }

        RaisePropertyChanged(nameof(HasUsedBibleVerses));
    }

    private Task ParseBibleInputAsync()
    {
        if (string.IsNullOrWhiteSpace(BibleInput))
        {
            return Task.CompletedTask;
        }

        _bibleClock += 10.0;
        return ProcessBibleTextAsync(BibleInput, _bibleClock, autoProject: false, fromTestLab: false);
    }

    private Task TestBibleInputAsync()
    {
        if (string.IsNullOrWhiteSpace(TestBibleInput))
        {
            return Task.CompletedTask;
        }

        _bibleClock += 10.0;
        return ProcessBibleTextAsync(TestBibleInput, _bibleClock, autoProject: false, fromTestLab: true);
    }

    private void SelectUsedVerse(UsedBibleVerseItem item)
    {
        BibleReference target = item.Reference with { Version = SelectedBibleVersion };
        _lastReference = target;
        _runner.RecordManualBibleProjection(target);
        UpdateBibleReferenceHeaders(target);
        _ = RefreshBiblePreviewAsync(target);
        BibleStatusMessage = $"Selecionado no preview: {target.Formatted} · {target.Version}. Clique em Projetar para enviar.";
    }

    private async Task ProcessBibleTextAsync(string text, double timestampSeconds, bool autoProject, bool fromTestLab = false)
    {
        try
        {
            BibleProjectionResult result = await _runner.OnBibleTranscriptAsync(
                text,
                timestampSeconds,
                SelectedBibleVersion,
                autoProject);

            ApplyBibleResultToUi(result, text, fromTestLab);
        }
        catch (HttpRequestException ex)
        {
            string msg = $"Erro Holyrics (Palavra): {SanitizeForUi(ex.Message)}";
            AppendBibleLog(msg);
            BibleStatusMessage = msg;
            if (fromTestLab)
            {
                TestLabStatusMessage = msg;
            }
        }
    }

    private void ApplyBibleResultToUi(BibleProjectionResult result, string rawText, bool fromTestLab = false)
    {
        BibleContextText = result.ContextBook is not null
            ? (result.ContextChapter is int ch
                ? $"Memória ativa: {result.ContextBook} {ch}"
                : $"Memória ativa: {result.ContextBook} (aguardando capítulo)")
            : "Memória: vazia";

        if (result.Status is BibleProjectionStatus.BoundaryReached or BibleProjectionStatus.ChapterLimitUnknown)
        {
            if (!string.IsNullOrWhiteSpace(result.Note))
            {
                AppendBibleLog(result.Note);
                BibleStatusMessage = result.Note;
                if (fromTestLab)
                {
                    TestLabStatusMessage = result.Note;
                }
            }

            return;
        }

        if (result.Reference is null)
        {
            if (result.ContextBook is not null && result.ContextChapter is null)
            {
                string msg = $"Livro em memória: {result.ContextBook} — aguardando capítulo/versículo.";
                AppendBibleLog(msg);
                BibleStatusMessage = msg;
                if (fromTestLab)
                {
                    TestLabStatusMessage = msg;
                }
            }
            else
            {
                string msg = $"Nenhuma referência bíblica reconhecida em “{rawText}”.";
                AppendBibleLog(msg);
                if (fromTestLab)
                {
                    TestLabStatusMessage = msg;
                }
            }

            return;
        }

        _lastReference = result.Reference;
        if (!string.IsNullOrWhiteSpace(result.Reference.Version)
            && !string.Equals(result.Reference.Version, SelectedBibleVersion, StringComparison.OrdinalIgnoreCase)
            && BibleVersions.Contains(result.Reference.Version))
        {
            SelectedBibleVersion = result.Reference.Version;
        }

        DismissVersionSuggestion();
        ManualBibleBook = _lastReference.Book;
        ManualBibleChapter = _lastReference.Chapter.ToString(CultureInfo.InvariantCulture);
        ManualBibleVerse = _lastReference.VerseStart.ToString(CultureInfo.InvariantCulture);
        UpdateBibleReferenceHeaders(_lastReference);
        _ = RefreshBiblePreviewAsync(_lastReference);
        IsTextHidden = _runner.IsTextHidden;
        RaiseBibleStagedPropertiesChanged();

        string implicitSuffix = _lastReference.IsImplicitVerseOne ? " (capítulo → v.1)" : string.Empty;
        string navPrefix = result.NavigationCommand is not null ? $"[{result.NavigationCommand.MatchedPhrase}] " : string.Empty;

        switch (result.Status)
        {
            case BibleProjectionStatus.ProjectedLive:
                AddUsedBibleVerse(_lastReference, "NO AR", "#10B981");
                BibleStatusMessage = result.ReadingAction is BibleReadingAction.AdvanceVisible or BibleReadingAction.AdvanceGraceVisible
                    ? (result.Note ?? $"Avançado automaticamente na leitura: {DetectedReferenceText}")
                    : $"{navPrefix}Projetado no Holyrics: {DetectedReferenceText}{implicitSuffix}";
                AppendBibleLog(BibleStatusMessage);
                break;
            case BibleProjectionStatus.SimulatedShadow:
                AddUsedBibleVerse(_lastReference, "SHADOW", "#D97706");
                BibleStatusMessage = result.ReadingAction is BibleReadingAction.AdvanceVisible or BibleReadingAction.AdvanceGraceVisible
                    ? $"[SHADOW] {result.Note ?? $"Avançaria para {DetectedReferenceText}"}"
                    : $"{navPrefix}[SHADOW] Projetaria: {DetectedReferenceText}{implicitSuffix}";
                AppendBibleLog(BibleStatusMessage);
                break;
            case BibleProjectionStatus.StagedHiddenNext:
                AddUsedBibleVerse(_lastReference, "F9 BACKSTAGE", "#F59E0B");
                BibleStatusMessage = ShadowMode
                    ? $"[SHADOW · F9 OCULTO] {_lastReference.Formatted} preparado no backstage — aguardando leitura."
                    : (result.Note ?? $"[F9 OCULTO] {_lastReference.Formatted} preparado no backstage — aguardando leitura.");
                AppendBibleLog(BibleStatusMessage);
                break;
            case BibleProjectionStatus.RevealedStaged:
                AddUsedBibleVerse(_lastReference, ShadowMode ? "SHADOW" : "NO AR", ShadowMode ? "#D97706" : "#10B981");
                BibleStatusMessage = ShadowMode
                    ? $"[SHADOW · F9 VISÍVEL] Leitura confirmada: {_lastReference.Formatted} revelado."
                    : (result.Note ?? $"[F9 VISÍVEL] Leitura confirmada: {_lastReference.Formatted} revelado na projeção.");
                AppendBibleLog(BibleStatusMessage);
                break;
            case BibleProjectionStatus.HiddenEndOfChapter:
                BibleStatusMessage = ShadowMode
                    ? $"[SHADOW · F9 OCULTO] Fim do capítulo ({_lastReference.Formatted}) — texto ocultado."
                    : (result.Note ?? $"[F9 OCULTO] Fim do capítulo ({_lastReference.Formatted}) — texto ocultado.");
                AppendBibleLog(BibleStatusMessage);
                break;
            case BibleProjectionStatus.DetectedPaused:
                AddUsedBibleVerse(_lastReference, "PAUSADO", "#EF4444");
                BibleStatusMessage = $"{navPrefix}Detectado (IA pausada): {DetectedReferenceText}";
                AppendBibleLog(BibleStatusMessage);
                break;
            case BibleProjectionStatus.DuplicateSuppressed:
                break;
            default:
                AddUsedBibleVerse(_lastReference, "Preview", "#64748B");
                BibleStatusMessage = $"{navPrefix}Detectado: {DetectedReferenceText}{implicitSuffix}";
                AppendBibleLog(BibleStatusMessage);
                break;
        }

        if (fromTestLab)
        {
            TestLabStatusMessage = BibleStatusMessage;
        }
    }

    private void UpdateBibleReferenceHeaders(BibleReference reference)
    {
        string tag = reference.ResolvedFromContext ? " (via memória)" : string.Empty;
        DetectedReferenceText = $"{reference.Formatted} · {reference.Version}{tag}";
        NextBibleHint = $"Próximo versículo ({reference.Book} {reference.Chapter} · {reference.Version})";
    }

    private async Task RefreshBiblePreviewAsync(BibleReference reference)
    {
        CurrentVersePreviewText = $"Verificando preview fiel ({reference.Formatted} · {reference.Version})...";
        NextVersePreviewText = "Verificando próximo versículo...";
        HasConsultationPreview = false;

        BiblePreviewSnapshot snapshot = await _biblePreviewService.LoadPreviewAsync(
            reference,
            includeConsultationText: UseConsultationBibleText);
        if (snapshot.IsStale)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            CurrentVersePreviewText = snapshot.Current.BodyText;
            NextBibleHint = snapshot.Next.Header;
            NextVersePreviewText = snapshot.Next.BodyText;
            BiblePreviewSourceText = snapshot.Current.Status == BiblePreviewSlotStatus.Available
                ? $"Preview fiel verificado ({reference.Version}): {snapshot.Current.SourceName}"
                : $"Preview fiel da projeção ({reference.Version}): indisponível";

            if (snapshot.Consultation is BibleConsultationSnapshot consult)
            {
                HasConsultationPreview = true;
                ConsultationDisclaimerText = consult.Disclaimer;
                ConsultationCurrentText = consult.CurrentText ?? string.Empty;
                ConsultationNextHeader = consult.NextHeader ?? string.Empty;
                ConsultationNextText = consult.NextText ?? string.Empty;
                ConsultationAttributionText = consult.Attribution;
            }
            else
            {
                HasConsultationPreview = false;
                ConsultationDisclaimerText = string.Empty;
                ConsultationCurrentText = string.Empty;
                ConsultationNextHeader = string.Empty;
                ConsultationNextText = string.Empty;
                ConsultationAttributionText = string.Empty;
            }

            RaiseTestMonitorPropertiesChanged();
        });
    }

    private async Task StepBibleVerseAsync(int delta)
    {
        if (_lastReference is null)
        {
            return;
        }

        try
        {
            // Garante sincronia caso a referência tenha sido analisada antes de projetar
            if (_runner.CurrentBibleReference is null)
            {
                _runner.RecordManualBibleProjection(_lastReference with { Version = SelectedBibleVersion });
            }

            BibleProjectionResult res = await _runner.StepBibleVerseAsync(delta, SelectedBibleVersion);
            _ = _auditRecorder.RecordBibleResultAsync(null, res, null, ShadowMode, AuditEventOrigin.Manual);

            if (res.Status is BibleProjectionStatus.BoundaryReached or BibleProjectionStatus.ChapterLimitUnknown)
            {
                if (!string.IsNullOrWhiteSpace(res.Note))
                {
                    AppendBibleLog(res.Note);
                    BibleStatusMessage = res.Note;
                }

                return;
            }

            if (res.Reference is not null)
            {
                _lastReference = res.Reference;
                IsTextHidden = _runner.IsTextHidden;
                RaiseBibleStagedPropertiesChanged();
                UpdateBibleReferenceHeaders(res.Reference);
                _ = RefreshBiblePreviewAsync(res.Reference);
                if (!ShadowMode && res.Status == BibleProjectionStatus.ProjectedLive)
                {
                    _modeRouter.MarkManualBibleProjectedLive(res.Reference);
                }

                AddUsedBibleVerse(res.Reference, ShadowMode ? "SHADOW" : "NO AR", ShadowMode ? "#D97706" : "#10B981");
                BibleStatusMessage = ShadowMode
                    ? $"[SHADOW] Projetaria {res.Reference.Formatted} · {res.Reference.Version}"
                    : $"Projetado no Holyrics: {res.Reference.Formatted} · {res.Reference.Version}";
                AppendBibleLog(BibleStatusMessage);
            }
        }
        catch (HttpRequestException ex)
        {
            string safe = SanitizeForUi(ex.Message);
            BibleStatusMessage = $"Erro Holyrics: {safe}";
            AppendBibleLog(BibleStatusMessage);
            _ = _auditRecorder.RecordFailureAsync(
                null,
                AuditEventKind.BibleReference,
                AuditEventOrigin.Manual,
                "Sermon",
                ShadowMode,
                delta > 0 ? "ManualNextVerse" : "ManualPrevVerse",
                safe,
                bibleRef: _lastReference?.Formatted,
                bibleVersion: SelectedBibleVersion);
        }
    }

    private async Task ProjectLastBibleAsync()
    {
        if (_lastReference is null)
        {
            return;
        }

        BibleReference target = _lastReference with { Version = SelectedBibleVersion };
        _lastReference = target;
        UpdateBibleReferenceHeaders(target);
        _ = RefreshBiblePreviewAsync(target);

        try
        {
            await _holyrics.ShowVerseAsync(target);
            if (_runner.IsBibleStagedHidden)
            {
                await _runner.SetTextHiddenAsync(false);
            }

            _runner.RecordManualBibleProjection(target);
            IsTextHidden = _runner.IsTextHidden;
            RaiseBibleStagedPropertiesChanged();
            if (!ShadowMode)
            {
                _modeRouter.MarkManualBibleProjectedLive(target);
            }

            AddUsedBibleVerse(target, ShadowMode ? "SHADOW" : "NO AR", ShadowMode ? "#D97706" : "#10B981");
            BibleStatusMessage = ShadowMode
                ? $"[SHADOW] Projetaria {target.Formatted} · {target.Version}"
                : $"Projetado no Holyrics: {target.Formatted} · {target.Version}";
            AppendBibleLog(BibleStatusMessage);

            _ = _auditRecorder.RecordBibleResultAsync(
                null,
                new BibleProjectionResult(
                    ShadowMode ? BibleProjectionStatus.SimulatedShadow : BibleProjectionStatus.ProjectedLive,
                    target,
                    target.Book,
                    target.Chapter,
                    Note: "Projeção manual do versículo"),
                null,
                ShadowMode,
                AuditEventOrigin.Manual);
        }
        catch (HttpRequestException ex)
        {
            string safe = SanitizeForUi(ex.Message);
            AppendBibleLog($"Erro Holyrics: {safe}");
            _ = _auditRecorder.RecordFailureAsync(
                null,
                AuditEventKind.BibleReference,
                AuditEventOrigin.Manual,
                "Sermon",
                ShadowMode,
                "ManualProjectVerse",
                safe,
                bibleRef: target.Formatted,
                bibleVersion: target.Version);
        }
    }

    private async Task JumpManualBibleAsync()
    {
        if (string.IsNullOrWhiteSpace(ManualBibleBook)
            || !int.TryParse(ManualBibleChapter.Trim(), out int chapter)
            || !BibleCanon.IsValidChapter(ManualBibleBook, chapter))
        {
            BibleStatusMessage = $"Capítulo inválido para {ManualBibleBook}.";
            return;
        }

        int verse = 1;
        if (!string.IsNullOrWhiteSpace(ManualBibleVerse))
        {
            if (!int.TryParse(ManualBibleVerse.Trim(), out verse) || verse < 1 || verse > BibleCanon.MaxVerseInBible)
            {
                BibleStatusMessage = "Versículo inválido.";
                return;
            }
        }

        BibleReference target = new(ManualBibleBook, chapter, verse, null, SelectedBibleVersion);
        _lastReference = target;
        DismissVersionSuggestion();
        UpdateBibleReferenceHeaders(target);
        _ = RefreshBiblePreviewAsync(target);

        try
        {
            await _holyrics.ShowVerseAsync(target);
            if (_runner.IsBibleStagedHidden)
            {
                await _runner.SetTextHiddenAsync(false);
            }

            _runner.RecordManualBibleProjection(target);
            IsTextHidden = _runner.IsTextHidden;
            RaiseBibleStagedPropertiesChanged();
            if (!ShadowMode)
            {
                _modeRouter.MarkManualBibleProjectedLive(target);
            }

            AddUsedBibleVerse(target, ShadowMode ? "SHADOW" : "NO AR", ShadowMode ? "#D97706" : "#10B981");
            BibleStatusMessage = ShadowMode
                ? $"[SHADOW] Selecionado manualmente: {target.Formatted} · {target.Version}"
                : $"Projetado manualmente no Holyrics: {target.Formatted} · {target.Version}";
            AppendBibleLog(BibleStatusMessage);

            _ = _auditRecorder.RecordBibleResultAsync(
                null,
                new BibleProjectionResult(
                    ShadowMode ? BibleProjectionStatus.SimulatedShadow : BibleProjectionStatus.ProjectedLive,
                    target,
                    target.Book,
                    target.Chapter,
                    Note: "Busca manual estruturada (Livro/Cap/Vers)"),
                null,
                ShadowMode,
                AuditEventOrigin.Manual);
        }
        catch (HttpRequestException ex)
        {
            string safe = SanitizeForUi(ex.Message);
            BibleStatusMessage = $"Erro Holyrics: {safe}";
            AppendBibleLog(BibleStatusMessage);
        }
    }

    private async Task CheckReadingBibleVersionAsync(BibleReference activeRef, string spokenText)
    {
        try
        {
            BibleVersionSuggestion? suggestion = await BibleVersionDetector.DetectBetterVersionAsync(
                activeRef,
                spokenText,
                SelectedBibleVersion,
                BibleVersions,
                _bibleTextProvider);

            if (suggestion is not null)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    SuggestedBibleVersion = suggestion.SuggestedVersion;
                    VersionSuggestionText = suggestion.Summary;
                    RaisePropertyChanged(nameof(HasVersionSuggestion));
                    RaisePropertyChanged(nameof(AcceptVersionButtonLabel));
                });
            }
        }
        catch
        {
            // Detecção auxiliar nunca interrompe a operação.
        }
    }

    private void AcceptVersionSuggestion()
    {
        if (string.IsNullOrWhiteSpace(_suggestedBibleVersion))
        {
            return;
        }

        string next = _suggestedBibleVersion;
        DismissVersionSuggestion();
        if (BibleVersions.Contains(next))
        {
            SelectedBibleVersion = next;
            BibleStatusMessage = $"Versão alterada para {next}.";
        }
    }

    private void DismissVersionSuggestion()
    {
        SuggestedBibleVersion = null;
        VersionSuggestionText = string.Empty;
        RaisePropertyChanged(nameof(HasVersionSuggestion));
        RaisePropertyChanged(nameof(AcceptVersionButtonLabel));
    }
}
