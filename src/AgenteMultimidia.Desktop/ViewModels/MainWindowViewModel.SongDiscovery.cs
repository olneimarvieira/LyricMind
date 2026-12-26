using System.Collections.ObjectModel;
using AgenteMultimidia.Core.Audit;
using AgenteMultimidia.Core.Discovery;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Core.Orchestration;
using AgenteMultimidia.Infrastructure.Projection;
using AgenteMultimidia.Infrastructure.Stt;

namespace AgenteMultimidia.Desktop.ViewModels;

/// <summary>
/// Busca automática no Holyrics da música que está sendo cantada, quando ela não é a que está carregada.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private const double SongDiscoveryRetryAfterErrorSeconds = 15.0;
    private const string DiscoveryListeningStatus = "ouvindo para identificar a música...";

    private readonly SongDiscoveryService _songDiscovery;
    private bool _autoSongSearch = true;
    private bool _isSongDiscoveryRunning;
    private bool _isSongDiscoveryAllowedInSession;
    private string? _shadowOnlySongId;
    private string _songDiscoveryStatus = string.Empty;

    public bool AutoSongSearch
    {
        get => _autoSongSearch;
        set
        {
            if (SetField(ref _autoSongSearch, value))
            {
                _songDiscovery.ClearEvidence();
                ClearSongSuggestions();
                SetDiscoveryStatus(IsMicActive && CanDiscoverSong ? DiscoveryListeningStatus : string.Empty);
            }
        }
    }

    /// <summary>Resultado da busca pelo áudio, separado do status da pesquisa manual.</summary>
    public string SongDiscoveryStatus
    {
        get => _songDiscoveryStatus;
        private set
        {
            if (SetField(ref _songDiscoveryStatus, value))
            {
                RaisePropertyChanged(nameof(HasSongDiscoveryStatus));
            }
        }
    }

    public bool HasSongDiscoveryStatus => _songDiscoveryStatus.Length > 0;
    public ObservableCollection<HolyricsSongSummary> SongSuggestions { get; } = [];
    public bool HasSongSuggestions => SongSuggestions.Count > 0;

    /// <summary>
    /// A música carregada foi achada pelo áudio em SHADOW e nunca foi aberta no Holyrics, que pode estar exibindo outra.
    /// </summary>
    private bool IsShadowOnlySongLoaded =>
        _shadowOnlySongId is { } id && string.Equals(_runner.Tracker?.Song.Id, id, StringComparison.Ordinal);

    private Song? LoadedSong => HasLoadedSong ? _runner.Tracker?.Song : null;

    private bool CanDiscoverSong =>
        AutoSongSearch
        && _isSongDiscoveryAllowedInSession
        && !IsPaused
        && _holyrics.IsConfigured
        && _modeRouter.CurrentPhase == ServicePhase.Worship
        // Áudio de teste nunca abre música na projeção real.
        && (ShadowMode || !IsRealServiceActive);

    private void ObserveForSongDiscovery(NativeWhisperEvent ev, ServiceModeRouteResult route, string correlationId)
    {
        if (!CanDiscoverSong || route.ModeChanged || route.BibleResult is not null || _audioCts is not { } session)
        {
            _songDiscovery.ClearEvidence();
            if (!CanDiscoverSong)
            {
                SetDiscoveryStatus(DescribeDiscoveryBlock());
            }

            return;
        }

        if (_isSongDiscoveryRunning)
        {
            return;
        }

        if (_songDiscovery.Observe(ev.FullText, ev.Text, ev.TimestampSeconds) is { } evidence)
        {
            SetDiscoveryStatus($"pesquisando “{evidence}”...");
            _ = DiscoverSongAsync(evidence, ev.TimestampSeconds, correlationId, session);
        }
    }

    private string DescribeDiscoveryBlock() =>
        !AutoSongSearch || _modeRouter.CurrentPhase != ServicePhase.Worship ? string.Empty
        : IsPaused ? "parada porque a automação está pausada."
        : !_holyrics.IsConfigured ? "parada: conecte o Holyrics em Setup."
        : "indisponível neste áudio de teste.";

    /// <summary>
    /// Roda em paralelo à transcrição: a espera pela rede não atrasa a troca de slides.
    /// </summary>
    private async Task DiscoverSongAsync(string evidence, double timestampSeconds, string correlationId, CancellationTokenSource session)
    {
        _isSongDiscoveryRunning = true;
        Song? loadedBefore = LoadedSong;
        bool shadowBefore = ShadowMode;
        long epoch = _modeRouter.CaptureRemoteSyncEpoch();
        CancellationToken ct = session.Token;
        try
        {
            SongDiscoveryResult result = await Task.Run(() => _songDiscovery.IdentifyAsync(evidence, loadedBefore, ct), ct);

            // O operador ou o Holyrics podem ter mudado algo durante a busca: a ação mais recente prevalece.
            bool discarded = !ReferenceEquals(_audioCts, session)
                || !CanDiscoverSong
                || shadowBefore != ShadowMode
                || epoch != _modeRouter.CaptureRemoteSyncEpoch()
                || !ReferenceEquals(loadedBefore, LoadedSong);
            _ = _auditRecorder.RecordSongSearchAsync(correlationId, evidence, result, discarded, timestampSeconds, shadowBefore);
            if (discarded)
            {
                if (ReferenceEquals(_audioCts, session))
                {
                    SetDiscoveryStatus(CanDiscoverSong ? DiscoveryListeningStatus : DescribeDiscoveryBlock());
                }

                return;
            }

            if (result is { Status: AgenteMultimidia.Core.Discovery.SongDiscoveryStatus.Found, Match: { } match })
            {
                await OpenDiscoveredSongAsync(match, timestampSeconds, correlationId, loadedBefore);
            }
            else if (result is { Status: AgenteMultimidia.Core.Discovery.SongDiscoveryStatus.Ambiguous, Alternatives: { } alternatives })
            {
                SuggestDiscoveredSongs(alternatives);
            }
            else if (result.Status == AgenteMultimidia.Core.Discovery.SongDiscoveryStatus.AlreadyLoaded)
            {
                ClearSongSuggestions();
                SetDiscoveryStatus("o canto combina com a música carregada.");
            }
            else if (result is { Status: AgenteMultimidia.Core.Discovery.SongDiscoveryStatus.NeedsConfirmation, Match: { } probable })
            {
                SetDiscoveryStatus($"parece “{probable.Song.Title}” ({probable.Score * 100:0}%) — aguardando outro trecho para confirmar.");
            }
            else
            {
                SetDiscoveryStatus($"não encontrada em “{evidence}” — {result.Reason}. Continuo ouvindo.");
            }
        }
        catch (OperationCanceledException)
        {
            // Sessão de áudio encerrada.
        }
        catch (HttpRequestException ex)
        {
            string safe = SanitizeForUi(ex.Message);
            _songDiscovery.PostponeAttempts(SongDiscoveryRetryAfterErrorSeconds);
            DecisionReason = $"Falha na busca automática de músicas: {safe}";
            SetDiscoveryStatus($"falhou: {safe}");
            _ = _auditRecorder.RecordFailureAsync(
                correlationId,
                AuditEventKind.SlideTransition,
                AuditEventOrigin.Automatic,
                _modeRouter.CurrentPhase.ToString(),
                ShadowMode,
                "SongAutoSearch",
                safe,
                timestampSeconds);
        }
        catch (Exception ex)
        {
            _songDiscovery.PostponeAttempts(SongDiscoveryRetryAfterErrorSeconds);
            ReportUnexpectedError(ex, AuditEventOrigin.Automatic, timestampSeconds);
        }
        finally
        {
            _isSongDiscoveryRunning = false;
        }
    }

    private async Task OpenDiscoveredSongAsync(MatchCandidate match, double timestampSeconds, string correlationId, Song? loadedBefore)
    {
        Song song = match.Song;
        int slide = match.MatchedSlideIndex;
        bool shadow = ShadowMode;
        if (!shadow)
        {
            // Primeiro o Holyrics: se ele recusar, a música atual continua carregada e alinhada com o telão.
            await _runner.ReopenSongAsync(song.Id, slide > 0 ? slide : null);
            _modeRouter.MarkSongOpenedLive(song.Id);
            if (!ReferenceEquals(loadedBefore, LoadedSong))
            {
                return;
            }
        }

        // O cache de sincronização é mantido de propósito: assim o polling não recarrega a música antiga por cima desta.
        LoadHolyricsSongLocally(new HolyricsSongSummary(song.Id, song.Title, song.Artist), song, slide);
        _runner.IsOfflineTestSession = IsRealServiceActive;
        _shadowOnlySongId = shadow ? song.Id : null;

        string note = shadow
            ? $"[SHADOW] Música identificada pelo áudio: {song.Title} (slide {slide + 1}). Nada foi enviado ao Holyrics."
            : $"Música identificada pelo áudio e aberta no Holyrics: {song.Title} (slide {slide + 1}).";
        DecisionLabel = "MÚSICA";
        ConfidencePercent = Math.Round(match.Score * 100, 0);
        DecisionReason = note;
        SetDiscoveryStatus(shadow
            ? $"identificada: {song.Title} (SHADOW: não foi aberta no Holyrics)."
            : $"identificada e aberta no Holyrics: {song.Title}.");
        _ = _auditRecorder.RecordWorshipDecisionAsync(
            correlationId,
            new AlignmentDecision(AlignmentAction.Jump, slide, slide, match.Score, note),
            song.Title,
            timestampSeconds,
            shadow,
            AuditEventOrigin.Automatic,
            reopenedInHolyrics: !shadow,
            reopenSimulatedInShadow: shadow,
            note: note);
    }

    private void SuggestDiscoveredSongs(IReadOnlyList<MatchCandidate> alternatives)
    {
        SongSuggestions.Clear();
        foreach (MatchCandidate candidate in alternatives)
        {
            SongSuggestions.Add(new HolyricsSongSummary(candidate.Song.Id, candidate.Song.Title, candidate.Song.Artist));
        }

        RaisePropertyChanged(nameof(HasSongSuggestions));
        SetDiscoveryStatus("o trecho combina com mais de uma música — clique na correta.");
    }

    private void ClearSongSuggestions()
    {
        SongSuggestions.Clear();
        RaisePropertyChanged(nameof(HasSongSuggestions));
    }

    /// <summary>A música carregada mudou: o que foi ouvido antes não pode identificar a próxima.</summary>
    private void ResetDiscoveryForNewSong()
    {
        _songDiscovery.NotifySongChanged();
        ClearSongSuggestions();
        SetDiscoveryStatus(IsMicActive && CanDiscoverSong ? DiscoveryListeningStatus : string.Empty);
    }

    private void SetDiscoveryStatus(string message) =>
        SongDiscoveryStatus = message.Length == 0 ? string.Empty : $"Busca pelo áudio: {message}";

    /// <summary>
    /// Antes de entrar AO VIVO, troca a música achada só em SHADOW pela que o Holyrics realmente exibe. Sem isso, os
    /// comandos de slide iriam para outra música. Se ela ainda estiver sendo cantada, a busca automática a abre de verdade.
    /// </summary>
    private async Task DiscardShadowOnlySongAsync()
    {
        if (!IsShadowOnlySongLoaded)
        {
            return;
        }

        ClearLoadedSong();
        _runner.UnloadSong();
        _shadowOnlySongId = null;
        _songDiscovery.ClearEvidence();
        await SyncFromHolyricsAsync(showFeedback: false);
    }
}
