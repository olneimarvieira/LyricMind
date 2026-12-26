using System.Globalization;
using AgenteMultimidia.Core.Audit;
using AgenteMultimidia.Core.Bible;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Core.Orchestration;
using AgenteMultimidia.Infrastructure.Audio;
using AgenteMultimidia.Infrastructure.Stt;
using Avalonia.Threading;

namespace AgenteMultimidia.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private void RefreshAudioDevices()
    {
        string previous = SelectedAudioSource;
        AudioSources.Clear();
        AudioSources.Add("Padrão do sistema");

        IReadOnlyList<AudioInputDeviceInfo> devices = SoundFlowAudioCapture.ListInputDevices();
        foreach (AudioInputDeviceInfo dev in devices)
        {
            AudioSources.Add(dev.DisplayName);
        }

        SelectedAudioSource = !string.IsNullOrWhiteSpace(previous) && AudioSources.Contains(previous)
            ? previous
            : AudioSources[0];
    }

    private void SetBridgeMode(string mode)
    {
        _activeBridgeMode = mode;
        RaisePropertyChanged(nameof(IsMicActive));
        RaisePropertyChanged(nameof(IsRealServiceActive));
        RaisePropertyChanged(nameof(MicButtonText));
        RaisePropertyChanged(nameof(MicButtonBg));
        RaisePropertyChanged(nameof(MicButtonBorder));
        RaisePropertyChanged(nameof(AudioLedColor));
        RaiseReplayStateChanged();
    }

    private void StopAudioSession()
    {
        try
        {
            _audioCts?.Cancel();
        }
        catch
        {
            // Encerramento seguro.
        }
        finally
        {
            _audioCts?.Dispose();
            _audioCts = null;
            VuPercent = 0;
            DetachReplay();
            SetBridgeMode(string.Empty);
            SetDiscoveryStatus(string.Empty);
        }
    }

    private async Task ToggleNativeSessionAsync(string mode)
    {
        bool wasSameMode = _activeBridgeMode == mode;
        StopAudioSession();
        _simCts?.Cancel();

        if (wasSameMode)
        {
            EngineStatus = "Whisper.net (C#) · parado";
            DecisionReason = "Captura encerrada.";
            _ = _auditRecorder.RecordControlStateAsync(
                $"SessionStop:{mode}",
                ShadowMode,
                _modeRouter.CurrentPhase.ToString(),
                "Captura encerrada pelo operador");
            return;
        }

        if (IsPaused)
        {
            TogglePause();
        }

        string? selectedWavPath = SelectedWavFile?.FullPath;
        _songDiscovery.Reset();
        _isSongDiscoveryAllowedInSession = true;
        ClearSongSuggestions();
        SetDiscoveryStatus(string.Empty);
        if (mode == "file")
        {
            // Testes offline no Laboratório sempre rodam em SHADOW MODE para nunca enviar slides
            // de teste ao Holyrics ao vivo nem sofrer rollback HTTP quando o Holyrics está desconectado.
            if (!ShadowMode)
            {
                ShadowMode = true;
            }

            string? resolvedWav = !string.IsNullOrWhiteSpace(selectedWavPath) && File.Exists(selectedWavPath)
                ? selectedWavPath
                : NativeWhisperSession.DiscoverLocalWavFiles().FirstOrDefault();

            bool isDemoWav = resolvedWav is not null
                && string.Equals(Path.GetFileName(resolvedWav), BundledSampleName, StringComparison.OrdinalIgnoreCase);

            // A música do áudio de demonstração não existe no Holyrics.
            _isSongDiscoveryAllowedInSession = !isDemoWav;

            if (isDemoWav || Slides.Count == 0)
            {
                LoadSelectedPreset();
            }
            else
            {
                _runner.Tracker?.SetCurrentIndex(0);
                _runner.Tracker?.ResetWindow();
                UpdateCurrentSlide(0);
            }

            _modeRouter.SetManualPhase(ServicePhase.Worship);
            DetectedReferenceText = "Aguardando trecho bíblico...";
            BibleContextText = "Memória: vazia";
            RaiseTestMonitorPropertiesChanged();
        }

        _runner.IsOfflineTestSession = mode == "file" || _isDemoSongLoaded;
        _runner.ResetSessionTiming();
        _modeRouter.ResetSessionTiming();
        _auditRecorder.StartNewSession();
        _ = _auditRecorder.RecordControlStateAsync(
            $"SessionStart:{mode}",
            ShadowMode,
            _modeRouter.CurrentPhase.ToString(),
            mode == "file" ? "Sessão de áudio de teste iniciada" : "Sessão Microfone iniciada");

        CancellationTokenSource cts = new();
        _audioCts = cts;
        CancellationToken ct = cts.Token;
        SetBridgeMode(mode);

        EngineStatus = "Iniciando Whisper.net nativo...";
        DecisionLabel = "WAIT";
        DecisionReason = "Preparando motor C# nativo (Metal/CPU)...";
        TranscriptLine = "“Preparando áudio...”";
        if (mode == "file")
        {
            TestLabStatusMessage = "Preparando o áudio de teste...";
        }

        string? preferredDevice = !string.IsNullOrWhiteSpace(MicDeviceFilter)
            ? MicDeviceFilter.Trim()
            : SelectedAudioSource;
        string? wavPrompt = BuildPrompt();

        await Task.Run(async () =>
        {
            try
            {
                if (mode == "file")
                {
                    string? wavPath = !string.IsNullOrWhiteSpace(selectedWavPath) && File.Exists(selectedWavPath)
                        ? selectedWavPath
                        : NativeWhisperSession.DiscoverLocalWavFiles().FirstOrDefault();

                    if (wavPath is null)
                    {
                        Dispatcher.UIThread.Post(() => HandleNativeEvent(
                            new NativeWhisperEvent("error", "Nenhum áudio de teste. Clique em “Adicionar áudio” para escolher um arquivo."),
                            cts));
                        return;
                    }

                    float[] samples = await AudioFileLibrary.LoadAsync(wavPath, ct).ConfigureAwait(false);
                    AudioReplay? replay = await Dispatcher.UIThread.InvokeAsync(() =>
                        ReferenceEquals(_audioCts, cts) ? AttachReplay(samples) : null, DispatcherPriority.Normal, ct);
                    if (replay is null)
                    {
                        return;
                    }

                    await _whisperSession.RunReplayAsync(
                        replay,
                        promptText: wavPrompt,
                        onEvent: ev => Dispatcher.UIThread.Post(() => _ = HandleNativeEventAsync(ev, cts)),
                        cancellationToken: ct).ConfigureAwait(false);
                }
                else
                {
                    await _whisperSession.RunMicrophoneAsync(
                        preferredDeviceName: preferredDevice,
                        promptProvider: BuildPrompt,
                        onEvent: ev => Dispatcher.UIThread.Post(() => _ = HandleNativeEventAsync(ev, cts)),
                        cancellationToken: ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Parado pelo usuário.
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() => HandleNativeEvent(
                    new NativeWhisperEvent("error", $"Falha no áudio/Whisper.net: {SanitizeForUi(ex.Message)}"),
                    cts));
            }
        }, CancellationToken.None).ConfigureAwait(false);

        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_audioCts, cts))
            {
                StopAudioSession();
                if (!EngineStatus.StartsWith("Erro", StringComparison.Ordinal))
                {
                    EngineStatus = "Whisper.net (C#) · pronto";
                }
            }
        });
    }

    private void HandleNativeEvent(NativeWhisperEvent ev, CancellationTokenSource sender) =>
        _ = HandleNativeEventAsync(ev, sender);

    private async Task HandleNativeEventAsync(NativeWhisperEvent ev, CancellationTokenSource sender)
    {
        if (!ReferenceEquals(_audioCts, sender))
        {
            return;
        }

        string correlationId = EventAuditRecorder.NewCorrelationId();
        try
        {
            await ProcessNativeEventAsync(ev, correlationId);
        }
        catch (OperationCanceledException)
        {
            // Sessão encerrada durante o processamento.
        }
        catch (Exception ex)
        {
            ReportUnexpectedError(ex, AuditEventOrigin.Automatic, ev.TimestampSeconds);
        }
        finally
        {
            RecordWindowTrace(ev, correlationId);
        }
    }

    private void RecordWindowTrace(NativeWhisperEvent ev, string correlationId)
    {
        if (ev.Trace is not { } trace)
        {
            return;
        }

        string input = ev.Type == "chunk" ? "texto"
            : trace.AsrReturnedAt is null ? "silencio"
            : string.IsNullOrWhiteSpace(ev.FullText) ? "sem_texto"
            : "repetido";
        _ = _auditRecorder.RecordWindowTraceAsync(
            correlationId,
            trace,
            input,
            _modeRouter.CurrentPhase.ToString(),
            ev.TimestampSeconds,
            ev.WindowSeconds,
            ev.LatencyMs,
            input == "repetido" ? ev.FullText : null,
            HasLoadedSong ? SongTitle : null,
            ShadowMode);
    }

    private async Task ProcessNativeEventAsync(NativeWhisperEvent ev, string correlationId)
    {
        switch (ev.Type)
        {
            case "vu":
                VuPercent = ev.VuPercent;
                break;
            case "status":
                EngineStatus = ev.Message ?? "Ativo";
                DecisionReason = ev.Message ?? DecisionReason;
                if (ev.Message is not null && ev.Message.StartsWith("Escutando", StringComparison.OrdinalIgnoreCase))
                {
                    DecisionLabel = "OUVINDO";
                    SetDiscoveryStatus(CanDiscoverSong ? DiscoveryListeningStatus : DescribeDiscoveryBlock());
                    TranscriptLine = IsSermonMode
                        ? "“Ouvindo — fale uma referência (ex.: Romanos 6:10)...”"
                        : "“Ouvindo — cante ou fale um trecho do louvor...”";
                }
                break;
            case "ready":
                EngineStatus = $"Whisper.net pronto ({ev.LatencyMs:0} ms)";
                DecisionLabel = "LIVE";
                if (TranscriptLine == "“Preparando áudio...”")
                {
                    TranscriptLine = "“Motor pronto — iniciando captura de áudio...”";
                }
                break;
            case "warning":
                DecisionLabel = "AVISO";
                DecisionReason = ev.Message ?? "Verifique o microfone.";
                TranscriptLine = $"“{ev.Message}”";
                break;
            case "error":
                EngineStatus = $"Erro: {ev.Message}";
                DecisionLabel = "ERROR";
                DecisionReason = ev.Message ?? "Erro no Whisper.net.";
                TestLabStatusMessage = DecisionReason;
                break;
            case "done":
                EngineStatus = "Reprodução concluída";
                DecisionLabel = "DONE";
                TestLabStatusMessage = "Áudio de teste concluído.";
                break;
            case "silence":
                if (_modeRouter.CurrentPhase == ServicePhase.Sermon && !IsPaused && _runner.AutoAdvanceBibleReading && _runner.CurrentBibleReference is not null)
                {
                    try
                    {
                        BibleProjectionResult silenceBibleRes = await _runner.OnBibleSilenceTickAsync(ev.TimestampSeconds, SelectedBibleVersion);
                        if (silenceBibleRes.Status != BibleProjectionStatus.Ignored)
                        {
                            ApplyBibleResultToUi(silenceBibleRes, string.Empty);
                            _ = _auditRecorder.RecordBibleResultAsync(
                                null,
                                silenceBibleRes,
                                ev.TimestampSeconds,
                                ShadowMode,
                                AuditEventOrigin.Automatic);
                        }
                    }
                    catch (HttpRequestException ex)
                    {
                        string safe = SanitizeForUi(ex.Message);
                        BibleStatusMessage = $"Erro HTTP Holyrics (Palavra/F9): {safe}";
                    }
                }
                else if ((IsWorshipTab || (IsSetupTab && IsSetupLabSection)) && !IsPaused)
                {
                    try
                    {
                        bool wasHidden = _runner.IsTextHidden;
                        AlignmentDecision? held = await _modeRouter.ProcessWorshipSilenceAsync(ev.TimestampSeconds, ev.Trace);
                        if (held is not null)
                        {
                            DecisionLabel = held.Action.ToString().ToUpperInvariant();
                            ConfidencePercent = Math.Round(held.Confidence * 100, 0);
                            DecisionReason = held.Reason;
                            UpdateCurrentSlide(held.TargetIndex);
                            _ = _auditRecorder.RecordWorshipDecisionAsync(
                                correlationId,
                                held,
                                SongTitle,
                                ev.TimestampSeconds,
                                ShadowMode);
                        }

                        if (_runner.IsTextHidden && !wasHidden)
                        {
                            IsTextHidden = true;
                            DecisionLabel = "F9 OCULTO";
                            ConfidencePercent = 0;
                            DecisionReason = "Momento instrumental detectado — texto ocultado (F9) mantendo o slide.";
                            _ = _auditRecorder.RecordF9Async(
                                hidden: true,
                                ShadowMode,
                                AuditEventOrigin.Automatic,
                                succeeded: true,
                                sessionSeconds: ev.TimestampSeconds,
                                detail: "Silêncio instrumental prolongado");
                        }
                    }
                    catch (HttpRequestException ex)
                    {
                        string safe = SanitizeForUi(ex.Message);
                        if (ev.Trace is { SendFailed: true })
                        {
                            DecisionLabel = "ERRO HTTP";
                            DecisionReason = $"Erro HTTP Holyrics: {safe}";
                            _ = _auditRecorder.RecordFailureAsync(
                                correlationId,
                                AuditEventKind.SlideTransition,
                                AuditEventOrigin.Automatic,
                                _modeRouter.CurrentPhase.ToString(),
                                ShadowMode,
                                "WorshipSend",
                                safe,
                                ev.TimestampSeconds);
                            break;
                        }

                        DecisionReason = $"Erro HTTP Holyrics (F9): {safe}";
                        _ = _auditRecorder.RecordF9Async(
                            hidden: true,
                            ShadowMode,
                            AuditEventOrigin.Automatic,
                            succeeded: false,
                            sessionSeconds: ev.TimestampSeconds,
                            detail: safe);
                    }
                }

                break;
            case "chunk":
                if (ev.LatencyMs > 0)
                {
                    LatencyText = $"{ev.LatencyMs:0} ms";
                }

                string display = !string.IsNullOrWhiteSpace(ev.FullText) ? ev.FullText : (ev.Text ?? string.Empty);
                TranscriptLine = $"“{display}”";

                if (string.IsNullOrWhiteSpace(ev.FullText) && string.IsNullOrWhiteSpace(ev.Text))
                {
                    break;
                }

                string phaseBefore = _modeRouter.CurrentPhase.ToString();
                _ = _auditRecorder.RecordTranscriptChunkAsync(
                    correlationId,
                    phaseBefore,
                    ev.Text,
                    ev.FullText,
                    ev.TimestampSeconds,
                    ev.LatencyMs,
                    ShadowMode);

                try
                {
                    ServiceModeRouteResult route = await _modeRouter.ProcessTranscriptAsync(
                        ev.FullText ?? string.Empty,
                        ev.Text ?? string.Empty,
                        ev.TimestampSeconds,
                        SelectedBibleVersion,
                        trace: ev.Trace);

                    if (route.ModeChanged)
                    {
                        AuditActionOutcome modeOutcome = route.ReopenedSongInHolyrics
                            || (route.TargetPhase == ServicePhase.Sermon && route.BibleResult?.Status == BibleProjectionStatus.ProjectedLive)
                            ? AuditActionOutcome.SentUnconfirmed
                            : ShadowMode
                                ? AuditActionOutcome.SimulatedShadow
                                : route.RequiresManualSongOpenInHolyrics
                                    ? AuditActionOutcome.BlockedGuard
                                    : AuditActionOutcome.Observed;

                        _ = _auditRecorder.RecordModeSwitchAsync(
                            correlationId,
                            phaseBefore,
                            route.TargetPhase.ToString(),
                            AuditEventOrigin.Automatic,
                            ShadowMode,
                            modeOutcome,
                            ev.TimestampSeconds,
                            route.Note);

                        int targetMode = route.TargetPhase == ServicePhase.Sermon ? 1 : 0;
                        if (_selectedCultoMode != targetMode)
                        {
                            ApplyCultoModeUiOnly(targetMode);
                        }
                    }

                    if (route.BibleResult is not null)
                    {
                        ApplyBibleResultToUi(route.BibleResult, ev.FullText ?? ev.Text ?? string.Empty);
                        _ = _auditRecorder.RecordBibleResultAsync(
                            correlationId,
                            route.BibleResult,
                            ev.TimestampSeconds,
                            ShadowMode,
                            AuditEventOrigin.Automatic);
                    }
                    else if (_modeRouter.CurrentPhase == ServicePhase.Sermon && _lastReference is BibleReference activeRef)
                    {
                        _ = CheckReadingBibleVersionAsync(activeRef, ev.FullText ?? ev.Text ?? string.Empty);
                    }

                    if (route.WorshipDecision is not null)
                    {
                        bool justEnteredLostSyncF9 = _runner.IsInLostSyncRecovery && !IsTextHidden;
                        DecisionLabel = _runner.IsInLostSyncRecovery
                            ? "F9 BUSCANDO"
                            : route.RequiresManualSongOpenInHolyrics
                                ? "LOUVOR (LOCAL)"
                                : route.WorshipDecision.Action.ToString().ToUpperInvariant();
                        ConfidencePercent = Math.Round(route.WorshipDecision.Confidence * 100, 0);
                        DecisionReason = _runner.IsInLostSyncRecovery
                            ? "Descompasso detectado — texto ocultado (F9) enquanto busca o slide correto."
                            : (route.Note ?? route.WorshipDecision.Reason);
                        IsTextHidden = _runner.IsTextHidden;
                        if (justEnteredLostSyncF9)
                        {
                            _ = _auditRecorder.RecordF9Async(
                                hidden: true,
                                ShadowMode,
                                AuditEventOrigin.Automatic,
                                succeeded: true,
                                sessionSeconds: ev.TimestampSeconds,
                                detail: "Descompasso nos slides — texto ocultado (F9) em modo de busca global");
                        }
                        if (route.WorshipDecision.Action != AlignmentAction.Hold
                            || route.ModeChanged
                            || route.WorshipDecision.TargetIndex != _currentSlideIndex)
                        {
                            UpdateCurrentSlide(route.WorshipDecision.TargetIndex);
                        }

                        if (route.WorshipDecision.Action != AlignmentAction.Hold
                            || route.ReopenedSongInHolyrics
                            || route.ReopenSimulatedInShadow
                            || route.RequiresManualSongOpenInHolyrics)
                        {
                            _ = _auditRecorder.RecordWorshipDecisionAsync(
                                correlationId,
                                route.WorshipDecision,
                                SongTitle,
                                ev.TimestampSeconds,
                                ShadowMode,
                                AuditEventOrigin.Automatic,
                                route.RequiresManualSongOpenInHolyrics,
                                route.ReopenedSongInHolyrics,
                                route.ReopenSimulatedInShadow,
                                route.Note);
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(route.Note))
                    {
                        DecisionReason = route.Note;
                        if (_modeRouter.CurrentPhase == ServicePhase.Sermon)
                        {
                            BibleStatusMessage = route.Note;
                        }
                    }

                    ObserveForSongDiscovery(ev, route, correlationId);
                }
                catch (HttpRequestException ex)
                {
                    string safe = SanitizeForUi(ex.Message);
                    IsTextHidden = _runner.IsTextHidden;
                    RaiseBibleStagedPropertiesChanged();
                    bool inSermon = _modeRouter.CurrentPhase == ServicePhase.Sermon;
                    _ = _auditRecorder.RecordFailureAsync(
                        correlationId,
                        inSermon ? AuditEventKind.BibleReference : AuditEventKind.SlideTransition,
                        AuditEventOrigin.Automatic,
                        _modeRouter.CurrentPhase.ToString(),
                        ShadowMode,
                        inSermon ? "BibleSend" : "WorshipSend",
                        safe,
                        ev.TimestampSeconds);

                    if (inSermon)
                    {
                        if (IsWorshipMode)
                        {
                            ApplyCultoModeUiOnly(1);
                        }

                        BibleStatusMessage = $"Erro Holyrics (Palavra): {safe}";
                        AppendBibleLog(BibleStatusMessage);
                    }
                    else
                    {
                        // A troca de slide pode ter sido confirmada mesmo que o F9 tenha falhado: mostra a posição real.
                        if (_runner.Tracker is { } tracker && Slides.Count > 0)
                        {
                            UpdateCurrentSlide(tracker.CurrentIndex);
                        }

                        DecisionLabel = "ERRO HTTP";
                        DecisionReason = $"Erro HTTP Holyrics: {safe}";
                    }
                }

                break;
        }
    }

    private async Task RunSimulationAsync()
    {
        StopAudioSession();
        if (IsPaused)
        {
            TogglePause();
        }

        if (!ShadowMode)
        {
            ShadowMode = true;
        }

        _simCts?.Cancel();
        _simCts?.Dispose();
        _simCts = new CancellationTokenSource();
        CancellationToken ct = _simCts.Token;

        LoadSelectedPreset();
        _runner.IsOfflineTestSession = true;
        DetectedReferenceText = "Aguardando trecho bíblico...";
        BibleContextText = "Memória: vazia";
        _isSimulationActive = true;
        TestLabStatusMessage = "Simulando Cântico de Demonstração (4 slides) + Palavra...";
        (double Ts, string Text)[] steps =
        [
            (0.0, "ao romper da nova aurora ergue se a nossa voz em paz"),
            (2.5, "cada passo em teu caminho forca e esperanca traz"),
            (5.0, "mesmo quando o vento sopra firme esta o nosso altar"),
            (7.5, "tua luz acende o dia e nos guia ao caminhar"),
            (10.0, "igreja levanta as maos vamos adorar agora"),
            (12.5, "toda honra e gratidao cantaremos sem cessar"),
            (15.0, "tua graca nos sustenta e renova o nosso lar"),
            (19.5, "vamos abrir em romanos capitulo oito versiculo vinte e oito")
        ];

        try
        {
            foreach ((double ts, string text) in steps)
            {
                ct.ThrowIfCancellationRequested();
                TranscriptLine = $"“{text}”";
                ServiceModeRouteResult route = await _modeRouter.ProcessTranscriptAsync(text, text, ts, SelectedBibleVersion, ct);
                if (route.BibleResult is not null)
                {
                    ApplyBibleResultToUi(route.BibleResult, text);
                    DecisionLabel = "PALAVRA";
                    DecisionReason = route.Note ?? $"Referência detectada: {route.BibleResult.Reference?.Formatted}";
                }
                else if (route.WorshipDecision is not null)
                {
                    DecisionLabel = route.WorshipDecision.Action.ToString().ToUpperInvariant();
                    ConfidencePercent = Math.Round(route.WorshipDecision.Confidence * 100, 0);
                    DecisionReason = route.WorshipDecision.Reason;
                    UpdateCurrentSlide(route.WorshipDecision.TargetIndex);
                }

                await Task.Delay(1400, ct);
            }

            TestLabStatusMessage = "Simulação concluída (Louvor + Palavra).";
        }
        catch (OperationCanceledException)
        {
            // Cancelado.
        }
        catch (HttpRequestException ex)
        {
            DecisionReason = $"Erro HTTP Holyrics: {SanitizeForUi(ex.Message)}";
        }
        finally
        {
            _isSimulationActive = false;
        }
    }

    // A letra nunca entra como dica: em trecho instrumental ou confuso, o Whisper a recita como se fosse cantada
    // (o que troca slides à toa e esconde a troca de música) e demora até três vezes mais.
    private string? BuildPrompt() => IsSermonMode ? BiblePrompt : null;
}
