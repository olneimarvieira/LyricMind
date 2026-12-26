using AgenteMultimidia.Core.Audit;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Infrastructure.Projection;
using Avalonia.Threading;

namespace AgenteMultimidia.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly SemaphoreSlim _holyricsSyncGate = new(1, 1);
    private string? _lastSyncedHolyricsSongId;
    private string? _lastRemoteHeaderKey;
    private bool _lastSyncedHasNumberGaps;

    private void ResetHolyricsSyncCache()
    {
        _lastSyncedHolyricsSongId = null;
        _lastRemoteHeaderKey = null;
        _lastSyncedHasNumberGaps = false;
    }

    private void SetHolyricsConnectedState(bool connected, string statusLabel)
    {
        _isHolyricsConnected = connected;
        ConnectionStatus = statusLabel;
        RaisePropertyChanged(nameof(IsHolyricsConnected));
        RaisePropertyChanged(nameof(ShadowButtonToolTip));
        RaisePropertyChanged(nameof(EmptyWorshipStateText));
        RaisePropertyChanged(nameof(EmptySessionSongsText));
        if (!HasLoadedSong)
        {
            SongTitle = connected ? "Nenhuma música aberta no Holyrics" : "Holyrics não conectado";
        }
    }

    private async Task TestHolyricsAsync()
    {
        ConnectionStatus = "Testando...";
        SetupMessage = "Testando conexão com o Holyrics API Server...";
        try
        {
            HolyricsConnectionResult result = await _holyrics.TestAndConfigureAsync(HolyricsUrl, HolyricsToken);
            SetHolyricsConnectedState(
                result.Success,
                result.Success
                    ? "Conectado ✓"
                    : result.StatusCode is int code ? $"Falha (HTTP {code})" : "Não conectado");

            if (result.Success)
            {
                SetupMessage = $"{result.Summary} Sincronização automática ativada.";
                StartHolyricsPolling();
                await SyncFromHolyricsAsync(showFeedback: false);
            }
            else
            {
                SetupMessage = string.IsNullOrWhiteSpace(result.DiagnosticDetail)
                    ? result.Summary
                    : $"{result.Summary} {result.DiagnosticDetail}";
            }
        }
        catch (Exception ex)
        {
            SetHolyricsConnectedState(false, "Não conectado");
            SetupMessage = $"Erro inesperado ao testar conexão: {SanitizeForUi(ex.Message)}";
        }
    }

    private void StartHolyricsPolling()
    {
        StopHolyricsPolling();
        CancellationTokenSource cts = new();
        _holyricsPollCts = cts;
        _ = Task.Run(async () =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(2500), cts.Token).ConfigureAwait(false);
                    bool inOfflineLabTest = IsRealServiceActive || _isSimulationActive || (IsSetupTab && IsSetupLabSection && _isDemoSongLoaded);
                    if (!inOfflineLabTest && _holyrics.IsConfigured)
                    {
                        await SyncFromHolyricsAsync(showFeedback: false).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // Mantém o polling silencioso em caso de oscilação de rede.
                }
            }
        }, CancellationToken.None);
    }

    private void StopHolyricsPolling()
    {
        try
        {
            _holyricsPollCts?.Cancel();
        }
        catch
        {
            // Ignora.
        }
        finally
        {
            _holyricsPollCts?.Dispose();
            _holyricsPollCts = null;
        }
    }

    private async Task SyncFromHolyricsAsync(bool showFeedback)
    {
        if (showFeedback)
        {
            await _holyricsSyncGate.WaitAsync().ConfigureAwait(false);
        }
        else if (!_holyricsSyncGate.Wait(0))
        {
            // Evita empilhar chamadas de polling se a requisição anterior ainda estiver em andamento.
            return;
        }

        try
        {
            long pollEpoch = _modeRouter.CaptureRemoteSyncEpoch();

            // Polling em 2 níveis:
            // Quando uma música sem lacunas de numeração já está sincronizada, consulta apenas o cabeçalho leve
            // (`include_slides: false`). Só baixa/parseia `include_slides: true` quando a apresentação muda,
            // na primeira conexão, quando há lacunas em `slide_number` ou quando o operador clica manualmente em Atualizar.
            bool canUseLightweightHeaderCheck = !showFeedback
                && HasLoadedSong
                && !_isDemoSongLoaded
                && !_lastSyncedHasNumberGaps
                && !string.IsNullOrEmpty(_lastRemoteHeaderKey);

            HolyricsPresentationInfo? info = await _holyrics
                .GetCurrentPresentationAsync(includeSlides: !canUseLightweightHeaderCheck)
                .ConfigureAwait(false);

            if (info is null)
            {
                _lastRemoteHeaderKey = null;
                ForgetRemoteSongIfReplacedInShadow();
                Dispatcher.UIThread.Post(() =>
                {
                    SetHolyricsConnectedState(true, "Conectado ✓");
                    if (showFeedback)
                    {
                        DecisionReason = "Holyrics conectado, mas nenhuma apresentação está aberta no momento.";
                    }
                });

                return;
            }

            // Se o Holyrics estiver exibindo Bíblia, notifica o roteador com epoch (edge-triggered, não desfaz Louvor repetidamente)
            if (string.Equals(info.Type, "BIBLE", StringComparison.OrdinalIgnoreCase)
                || string.Equals(info.Type, "VERSE", StringComparison.OrdinalIgnoreCase))
            {
                _lastRemoteHeaderKey = null;
                ForgetRemoteSongIfReplacedInShadow();
                string bibleRemoteKey = $"{info.Id ?? string.Empty}|{info.Title ?? string.Empty}|{info.SlideIndex}";
                Dispatcher.UIThread.Post(() =>
                {
                    SetHolyricsConnectedState(true, "Conectado ✓");
                    bool switched = _modeRouter.NotifyRemotePresentation(info.Type, bibleRemoteKey, pollEpoch);
                    if (switched)
                    {
                        _ = _auditRecorder.RecordModeSwitchAsync(
                            null, "Worship", "Sermon", AuditEventOrigin.RemoteSync, ShadowMode, AuditActionOutcome.Confirmed,
                            detail: $"Holyrics exibindo Bíblia ({info.Title ?? info.Type})");
                        if (IsWorshipMode)
                        {
                            ApplyCultoModeUiOnly(1);
                        }
                    }
                    else if (showFeedback)
                    {
                        DecisionReason = $"Apresentação ativa no Holyrics é bíblica ({info.Title ?? info.Type}).";
                    }
                });
                return;
            }

            string remoteHeaderKey = $"{info.Type ?? "song"}|{info.Id ?? string.Empty}|{info.Title ?? string.Empty}";
            if (canUseLightweightHeaderCheck)
            {
                if (string.Equals(remoteHeaderKey, _lastRemoteHeaderKey, StringComparison.Ordinal))
                {
                    string? cachedFingerprint = _lastSyncedHolyricsSongId;
                    Dispatcher.UIThread.Post(() =>
                    {
                        SetHolyricsConnectedState(true, "Conectado ✓");
                        if (!string.IsNullOrEmpty(cachedFingerprint))
                        {
                            bool switched = _modeRouter.NotifyRemotePresentation(info.Type ?? "song", cachedFingerprint, pollEpoch);
                            if (switched)
                            {
                                _ = _auditRecorder.RecordModeSwitchAsync(
                                    null, "Sermon", "Worship", AuditEventOrigin.RemoteSync, ShadowMode, AuditActionOutcome.Confirmed,
                                    detail: $"Holyrics exibindo música ({info.Title ?? SongTitle})");
                                if (IsSermonMode)
                                {
                                    ApplyCultoModeUiOnly(0);
                                }
                            }
                        }

                        if (info.SlideIndex is int remoteIdx && !IsMicActive && !IsShadowOnlySongLoaded && Slides.Count > 0 && remoteIdx != _currentSlideIndex)
                        {
                            int clamped = Math.Clamp(remoteIdx, 0, Slides.Count - 1);
                            _runner.Tracker?.SetCurrentIndex(clamped);
                            _runner.Tracker?.ResetWindow();
                            UpdateCurrentSlide(clamped);
                        }
                    });
                    return;
                }

                // A apresentação mudou no Holyrics: promove imediatamente para a leitura completa com slides.
                pollEpoch = _modeRouter.CaptureRemoteSyncEpoch();
                info = await _holyrics.GetCurrentPresentationAsync(includeSlides: true).ConfigureAwait(false);
                if (info is null)
                {
                    _lastRemoteHeaderKey = null;
                    return;
                }

                remoteHeaderKey = $"{info.Type ?? "song"}|{info.Id ?? string.Empty}|{info.Title ?? string.Empty}";
            }

            Song? song = info.InlineSong;
            if (song is null && !string.IsNullOrWhiteSpace(info.Id))
            {
                try
                {
                    song = await _holyrics.GetSongAsync(info.Id).ConfigureAwait(false);
                }
                catch (HttpRequestException ex) when (showFeedback)
                {
                    string safe = SanitizeForUi(ex.Message);
                    Dispatcher.UIThread.Post(() =>
                        DecisionReason = $"Apresentação ativa detectada, mas o fallback GetSong falhou ({safe}). Confira a permissão GetSong no token.");
                    return;
                }
            }

            if (song is null || song.Items.Count == 0)
            {
                if (showFeedback)
                {
                    Dispatcher.UIThread.Post(() =>
                        DecisionReason = $"Apresentação ativa no Holyrics ({info.Title ?? info.Type ?? "sem letra"}) sem slides de texto disponíveis.");
                }

                return;
            }

            string slidesSignature = string.Join("\u001F", song.Items.Select(s => $"{s.Index}:{s.Section}:{s.Text}"));
            string songFingerprint = $"{song.Id}|{song.Title}|{song.Items.Count}|{slidesSignature}";
            bool isNewSong = !string.Equals(_lastSyncedHolyricsSongId, songFingerprint, StringComparison.Ordinal);
            _lastSyncedHolyricsSongId = songFingerprint;
            _lastRemoteHeaderKey = remoteHeaderKey;
            _lastSyncedHasNumberGaps = info.HasSlideNumberGaps;

            Dispatcher.UIThread.Post(() =>
            {
                SetHolyricsConnectedState(true, "Conectado ✓");
                bool switched = _modeRouter.NotifyRemotePresentation(info.Type ?? "song", songFingerprint, pollEpoch);
                if (switched)
                {
                    _ = _auditRecorder.RecordModeSwitchAsync(
                        null, "Sermon", "Worship", AuditEventOrigin.RemoteSync, ShadowMode, AuditActionOutcome.Confirmed,
                        detail: $"Holyrics exibindo música ({song.Title})");
                    if (IsSermonMode)
                    {
                        ApplyCultoModeUiOnly(0);
                    }
                }

                int idx = info.SlideIndex is int si ? Math.Clamp(si, 0, song.Items.Count - 1) : 0;

                if (isNewSong || showFeedback)
                {
                    _isDemoSongLoaded = false;
                    _runner.IsOfflineTestSession = false;
                    _activeRawLyrics = string.Join("\n\n", song.Items.Where(s => !string.IsNullOrWhiteSpace(s.Text)).Select(s => s.Text));
                    _runner.LoadSong(
                        song,
                        startIndex: idx,
                        remoteIndexesReliable: info.InlineSong is not null && !info.HasSlideNumberGaps);
                    _ = _runner.LoadLearnedTransitionPriorsAsync();
                    _modeRouter.RetainLoadedHolyricsSong(info.Id, song, info.HasSlideNumberGaps);
                    AddSessionSong(new HolyricsSongSummary(info.Id ?? song.Id, song.Title, song.Artist));
                    SongTitle = $"{song.Title} (Holyrics)";
                    Slides.Clear();
                    foreach (Slide s in song.Items)
                    {
                        Slides.Add(new SlideItemViewModel(s) { ShadowMode = ShadowMode });
                    }

                    UpdateCurrentSlide(idx);
                    if (isNewSong)
                    {
                        ResetDiscoveryForNewSong();
                    }

                    DecisionReason = $"Música sincronizada do Holyrics: {song.Title} ({song.Items.Count} slides · slide {idx + 1}).";
                }
                else if (info.SlideIndex is int remoteIdx && !IsMicActive && !IsShadowOnlySongLoaded && remoteIdx != _currentSlideIndex)
                {
                    int clamped = Math.Clamp(remoteIdx, 0, Slides.Count - 1);
                    _runner.Tracker?.SetCurrentIndex(clamped);
                    _runner.Tracker?.ResetWindow();
                    UpdateCurrentSlide(clamped);
                }
            });
        }
        catch (Exception ex)
        {
            string safe = SanitizeForUi(ex.Message);
            Dispatcher.UIThread.Post(() =>
            {
                SetHolyricsConnectedState(false, "Não conectado");
                if (showFeedback)
                {
                    DecisionReason = $"Não foi possível sincronizar do Holyrics: {safe}";
                }
            });
        }
        finally
        {
            _holyricsSyncGate.Release();
        }
    }

    /// <summary>
    /// Se a tela mostra uma música achada só em SHADOW, esquece a última sincronizada para que ela seja
    /// recarregada caso volte a ser aberta no Holyrics.
    /// </summary>
    private void ForgetRemoteSongIfReplacedInShadow()
    {
        if (IsShadowOnlySongLoaded)
        {
            _lastSyncedHolyricsSongId = null;
        }
    }

    private void LoadHolyricsSongLocally(HolyricsSongSummary summary, Song song, int startIndex)
    {
        _isDemoSongLoaded = false;
        _runner.IsOfflineTestSession = false;
        _activeRawLyrics = string.Join("\n\n", song.Items.Where(s => !string.IsNullOrWhiteSpace(s.Text)).Select(s => s.Text));
        _runner.LoadSong(song, startIndex, remoteIndexesReliable: false);
        _ = _runner.LoadLearnedTransitionPriorsAsync();
        _modeRouter.RetainLoadedHolyricsSong(summary.Id, song, false);
        SongTitle = $"{song.Title} (Holyrics)";
        Slides.Clear();
        foreach (Slide s in song.Items)
        {
            Slides.Add(new SlideItemViewModel(s) { ShadowMode = ShadowMode });
        }

        UpdateCurrentSlide(startIndex);
        AddSessionSong(summary);
        ResetDiscoveryForNewSong();
    }

    private void AddSessionSong(HolyricsSongSummary song)
    {
        if (string.IsNullOrWhiteSpace(song.Id) || string.IsNullOrWhiteSpace(song.Title))
        {
            return;
        }

        HolyricsSongSummary? existing = SessionSongs.FirstOrDefault(s => string.Equals(s.Id, song.Id, StringComparison.Ordinal));
        if (existing is not null)
        {
            SessionSongs.Remove(existing);
        }

        SessionSongs.Insert(0, song);
        while (SessionSongs.Count > 12)
        {
            SessionSongs.RemoveAt(SessionSongs.Count - 1);
        }

        RaisePropertyChanged(nameof(HasSessionSongs));
    }

    private async Task SearchHolyricsSongsAsync()
    {
        string query = WorshipSearchQuery.Trim();
        HolyricsSearchResults.Clear();
        RaisePropertyChanged(nameof(HasWorshipSearchResults));

        if (string.IsNullOrWhiteSpace(query))
        {
            WorshipSearchStatus = string.Empty;
            RaisePropertyChanged(nameof(HasWorshipSearchStatus));
            return;
        }

        if (!_holyrics.IsConfigured)
        {
            WorshipSearchStatus = "Conecte o Holyrics em Setup → Conexões & Áudio para pesquisar músicas.";
            RaisePropertyChanged(nameof(HasWorshipSearchStatus));
            return;
        }

        WorshipSearchStatus = $"Pesquisando “{query}” no Holyrics...";
        RaisePropertyChanged(nameof(HasWorshipSearchStatus));

        try
        {
            IReadOnlyList<HolyricsSongSummary> matches = await _holyrics.SearchSongsAsync(query, searchInLyrics: true);
            foreach (HolyricsSongSummary item in matches)
            {
                HolyricsSearchResults.Add(item);
            }

            RaisePropertyChanged(nameof(HasWorshipSearchResults));
            WorshipSearchStatus = matches.Count > 0
                ? $"{matches.Count} música(s) encontrada(s) — clique para abrir."
                : $"Nenhuma música encontrada para “{query}” no Holyrics.";
            RaisePropertyChanged(nameof(HasWorshipSearchStatus));
        }
        catch (Exception ex)
        {
            WorshipSearchStatus = $"Falha ao buscar no Holyrics: {SanitizeForUi(ex.Message)}";
            RaisePropertyChanged(nameof(HasWorshipSearchStatus));
        }
    }

    private async Task OpenHolyricsSongAsync(HolyricsSongSummary summary)
    {
        try
        {
            Song? song = await _holyrics.GetSongAsync(summary.Id);
            if (song is null || song.Items.Count == 0)
            {
                WorshipSearchStatus = $"Não foi possível carregar os slides de “{summary.Title}” (verifique permissão GetSong).";
                RaisePropertyChanged(nameof(HasWorshipSearchStatus));
                return;
            }

            ResetHolyricsSyncCache();
            LoadHolyricsSongLocally(summary, song, startIndex: 0);
            HolyricsSearchResults.Clear();
            RaisePropertyChanged(nameof(HasWorshipSearchResults));

            if (!ShadowMode)
            {
                await _runner.ReopenSongAsync(summary.Id);
                DecisionReason = $"Música aberta no Holyrics: {song.Title} ({song.Items.Count} slides).";
            }
            else
            {
                DecisionReason = $"[SHADOW] Música carregada localmente: {song.Title} ({song.Items.Count} slides).";
            }

            WorshipSearchStatus = string.Empty;
            RaisePropertyChanged(nameof(HasWorshipSearchStatus));
        }
        catch (Exception ex)
        {
            WorshipSearchStatus = $"Erro ao abrir “{summary.Title}”: {SanitizeForUi(ex.Message)}";
            RaisePropertyChanged(nameof(HasWorshipSearchStatus));
        }
    }
}
