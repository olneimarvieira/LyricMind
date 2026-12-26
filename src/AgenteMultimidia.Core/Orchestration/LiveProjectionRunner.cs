using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Alignment;
using AgenteMultimidia.Core.Bible;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Orchestration;

public enum BibleProjectionStatus
{
    Ignored,
    DetectedOnly,
    DetectedPaused,
    DuplicateSuppressed,
    BoundaryReached,
    ChapterLimitUnknown,
    SimulatedShadow,
    ProjectedLive,
    StagedHiddenNext,
    RevealedStaged,
    HiddenEndOfChapter
}

public sealed record BibleProjectionResult(
    BibleProjectionStatus Status,
    BibleReference? Reference,
    string? ContextBook,
    int? ContextChapter,
    BibleVoiceCommand? NavigationCommand = null,
    string? Note = null,
    BibleReadingAction? ReadingAction = null);

public sealed class LiveProjectionRunner
{
    private readonly IProjectionController _controller;
    private readonly IBibleTextProvider? _bibleTextProvider;
    private readonly IBibleConsultationProvider? _bibleReadingFallbackProvider;
    private readonly ISongTransitionMemoryStore? _transitionMemoryStore;
    // Serializa todo comando enviado ao controlador (automático, manual e F9), para que um rollback
    // nunca desfaça uma ação mais recente do operador.
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private bool _needsRemoteResync;
    private bool _isTextHiddenUnknown;

    /// <summary>
    /// <c>false</c> quando o F9 real não pôde ser lido (ex.: token sem a permissão GetF9).
    /// </summary>
    public bool IsTextHiddenKnown => !_isTextHiddenUnknown;

    private bool _remoteIndexesReliable = true;
    private SlideTrackerOptions _options;
    private string? _lastAutoBibleKey;
    private double _lastAutoBibleProjectionSeconds = -1e9;
    private string? _lastManualBibleKey;
    private string? _lastAutoNavSignature;
    private double _lastAutoNavSeconds = -1e9;
    private (int FromIndex, int ToIndex, DateTimeOffset TimestampUtc)? _lastAutoTransition;
    private int _consecutiveOffSongChunks;
    private double _firstOffSongChunkSeconds = -1e9;
    private bool _inLostSyncRecovery;

    public LiveProjectionRunner(
        IProjectionController controller,
        SlideTrackerOptions? options = null,
        BibleReferenceParser? bibleParser = null,
        IBibleTextProvider? bibleTextProvider = null,
        IBibleConsultationProvider? bibleReadingFallbackProvider = null,
        BibleReadingOptions? bibleReadingOptions = null,
        ISongTransitionMemoryStore? transitionMemoryStore = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _options = options ?? new SlideTrackerOptions();
        BibleParser = bibleParser ?? new BibleReferenceParser();
        _bibleTextProvider = bibleTextProvider;
        _bibleReadingFallbackProvider = bibleReadingFallbackProvider;
        _transitionMemoryStore = transitionMemoryStore;
        ReadingTracker = new BibleReadingTracker(bibleReadingOptions);
    }

    public SlideTracker? Tracker { get; private set; }
    public string? CurrentSongSignature { get; private set; }
    public BibleReferenceParser BibleParser { get; }
    public BibleReadingTracker ReadingTracker { get; }
    public BibleReference? CurrentBibleReference { get; private set; }
    public bool IsPaused { get; private set; }
    public bool ShadowMode => _controller.ShadowMode;
    public bool IsOfflineTestSession { get; set; }
    public bool IsTextHidden { get; private set; }
    public bool IsInLostSyncRecovery => IsTextHidden && _inLostSyncRecovery;
    public bool IsBibleStagedHidden => ReadingTracker.IsStagedHidden && IsTextHidden;
    public bool AutoHideInstrumental { get; set; } = true;
    public bool AutoAdvanceBibleReading { get; set; } = true;
    public bool AllowConsultationForBibleReading { get; set; } = true;
    public double InstrumentalHideSeconds { get; set; } = 10.0;
    public double LostSyncHideSeconds { get; set; } = 3.8;
    public double ManualCorrectionWindowSeconds { get; set; } = 4.0;
    public double VocalPresenceConfidence { get; set; } = 0.48;
    public double BibleDuplicateCooldownSeconds { get; set; } = 8.0;
    public double BibleNavigationCooldownSeconds { get; set; } = 2.5;
    private double _lastVocalMatchSeconds = -1e9;
    private double _lastObservedTimestampSeconds = -1e9;
    private int _consecutiveModerateVocalHits;

    public void UpdateOptions(SlideTrackerOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (Tracker is not null)
        {
            int idx = Tracker.CurrentIndex;
            Tracker = new SlideTracker(Tracker.Song, _options, idx);
        }
    }

    /// <param name="remoteIndexesReliable">
    /// <c>false</c> quando os índices locais podem não coincidir com os do software de projeção (numeração com lacunas
    /// ou letra obtida fora da apresentação): nesse caso o avanço simples usa "próximo slide" em vez de índice absoluto.
    /// </param>
    public IReadOnlyList<string> LoadSong(Song song, int startIndex = 0, bool remoteIndexesReliable = true)
    {
        _remoteIndexesReliable = remoteIndexesReliable;
        Tracker = new SlideTracker(song, _options, startIndex);
        CurrentSongSignature = SongTransitionWeights.ComputeSongSignature(song);
        _lastVocalMatchSeconds = -1e9;
        _consecutiveModerateVocalHits = 0;
        _consecutiveOffSongChunks = 0;
        _firstOffSongChunkSeconds = -1e9;
        _inLostSyncRecovery = false;
        _lastAutoTransition = null;
        return TextNormalizer.ExtractUniqueKeyterms(song.Items.Select(s => s.Text));
    }

    /// <summary>
    /// Descarta a música carregada: sem ela, nenhum comando de slide é enviado.
    /// </summary>
    public void UnloadSong()
    {
        Tracker = null;
        CurrentSongSignature = null;
        _lastAutoTransition = null;
        _inLostSyncRecovery = false;
    }

    /// <summary>
    /// Carrega os pesos de transição aprendidos no SQLite para a música atualmente carregada
    /// (vinculados à assinatura estrutural dos slides — nunca aplica índices de outra edição).
    /// </summary>
    public async Task LoadLearnedTransitionPriorsAsync(CancellationToken cancellationToken = default)
    {
        if (_transitionMemoryStore is null || Tracker is null || string.IsNullOrWhiteSpace(CurrentSongSignature))
        {
            return;
        }

        try
        {
            IReadOnlyDictionary<(int FromIndex, int ToIndex), double> priors = await _transitionMemoryStore
                .GetTransitionPriorsAsync(CurrentSongSignature, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            Tracker.SetTransitionPriors(priors);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Falha na leitura de memória auxiliar nunca interrompe a projeção ao vivo.
        }
    }

    /// <summary>
    /// Reinicia temporizadores dependentes do relógio da sessão de áudio (ex.: ao reiniciar Mic/Replay WAV).
    /// </summary>
    public void ResetSessionTiming()
    {
        _lastVocalMatchSeconds = -1e9;
        _lastObservedTimestampSeconds = -1e9;
        _lastAutoBibleProjectionSeconds = -1e9;
        _lastAutoNavSeconds = -1e9;
        _lastAutoNavSignature = null;
        _consecutiveModerateVocalHits = 0;
        _consecutiveOffSongChunks = 0;
        _firstOffSongChunkSeconds = -1e9;
        _inLostSyncRecovery = false;
        _lastAutoTransition = null;
        Tracker?.ResetTiming();
        ReadingTracker.Reset();
    }

    public async Task SetTextHiddenAsync(bool hidden, CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureRemoteStateKnownAsync(cancellationToken).ConfigureAwait(false);
            await SetTextHiddenCoreAsync(hidden, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    private async Task SetTextHiddenCoreAsync(bool hidden, CancellationToken cancellationToken)
    {
        if (IsTextHidden == hidden && !_isTextHiddenUnknown)
        {
            return;
        }

        // Só atualiza o estado local APÓS o envio ao controlador concluir com sucesso.
        await SendCommandAsync(() => _controller.SetTextHiddenAsync(hidden, cancellationToken)).ConfigureAwait(false);
        IsTextHidden = hidden;
        _isTextHiddenUnknown = false;

        // Se o operador revelou manualmente um versículo preparado em backstage, promove-o para leitura ativa.
        if (!hidden && ReadingTracker.IsStagedHidden)
        {
            double ts = _lastObservedTimestampSeconds > -1e8 ? _lastObservedTimestampSeconds : 0.0;
            ReadingTracker.PromoteStagedToReading(ts);
        }
    }

    /// <summary>
    /// Envia um comando ao controlador. Em timeout, queda de rede ou erro interno do servidor não há como saber
    /// se ele chegou a ser executado: o próximo comando relê o estado real antes de agir.
    /// Uma recusa explícita (4xx ou erro da API) não deixa dúvida e dispensa a releitura.
    /// </summary>
    private async Task SendCommandAsync(Func<Task> send)
    {
        try
        {
            await send().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            bool refused = ex is HttpRequestException { StatusCode: { } status } && (int)status < 500;
            if (!refused && !_controller.ShadowMode)
            {
                _needsRemoteResync = true;
            }

            throw;
        }
    }

    private async Task EnsureRemoteStateKnownAsync(CancellationToken cancellationToken)
    {
        if (!_needsRemoteResync || _controller.ShadowMode)
        {
            return;
        }

        RemoteProjectionState? state;
        try
        {
            state = await _controller.GetProjectionStateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is not null)
        {
            // O servidor respondeu, mas não permite a leitura: segue com o último estado conhecido.
            state = null;
        }

        ApplyRemoteState(state);
        _needsRemoteResync = false;
    }

    private void ApplyRemoteState(RemoteProjectionState? state)
    {
        if (state is null)
        {
            return;
        }

        if (state.IsTextHidden is bool hidden)
        {
            IsTextHidden = hidden;
            _isTextHiddenUnknown = false;
        }

        if (state.SlideIndex is int index
            && Tracker is { } tracker
            && string.Equals(state.PresentationId, tracker.Song.Id, StringComparison.Ordinal)
            && (state.SlideCount is null || state.SlideCount == tracker.Song.Items.Count)
            && index != tracker.CurrentIndex)
        {
            tracker.SetCurrentIndex(index);
            tracker.ResetWindow();
        }
    }

    /// <summary>
    /// Sai do SHADOW MODE descartando o que foi apenas simulado e adotando o estado real do controlador.
    /// Se a leitura falhar, lança a exceção e permanece em SHADOW MODE.
    /// </summary>
    public async Task EnterLiveModeAsync(CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_controller.ShadowMode)
            {
                return;
            }

            RemoteProjectionState? state = await _controller.GetProjectionStateAsync(cancellationToken).ConfigureAwait(false);

            IsTextHidden = false;
            _isTextHiddenUnknown = true;
            _inLostSyncRecovery = false;
            _consecutiveModerateVocalHits = 0;
            _consecutiveOffSongChunks = 0;
            _firstOffSongChunkSeconds = -1e9;
            _lastAutoTransition = null;
            _lastAutoBibleKey = null;
            _lastManualBibleKey = null;
            _lastAutoNavSignature = null;
            CurrentBibleReference = null;
            ReadingTracker.Reset();
            Tracker?.SetCurrentIndex(0);
            Tracker?.ResetWindow();
            Tracker?.ResetTiming();
            ApplyRemoteState(state);
            _needsRemoteResync = false;
            _controller.ShadowMode = false;
        }
        finally
        {
            _commandGate.Release();
        }
    }

    /// <summary>
    /// Projeta um versículo escolhido pelo operador, reexibindo o texto se ele estava preparado em backstage.
    /// </summary>
    public async Task ProjectManualVerseAsync(BibleReference reference, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        await _commandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureRemoteStateKnownAsync(cancellationToken).ConfigureAwait(false);
            await SendCommandAsync(() => _controller.ShowVerseAsync(reference, cancellationToken)).ConfigureAwait(false);
            if (IsBibleStagedHidden)
            {
                await SetTextHiddenCoreAsync(false, cancellationToken).ConfigureAwait(false);
            }

            RecordManualBibleProjection(reference);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    /// <summary>
    /// Janela sem palavras novas. Devolve a troca de slide feita com o que ficou retido no cooldown, se houver.
    /// </summary>
    public async Task<AlignmentDecision?> OnSilenceTickAsync(
        double timestampSeconds,
        WindowTrace? trace = null,
        bool applyHeldWords = true,
        CancellationToken cancellationToken = default)
    {
        if (_lastObservedTimestampSeconds > -1e8 && timestampSeconds < _lastObservedTimestampSeconds)
        {
            ResetSessionTiming();
        }

        _lastObservedTimestampSeconds = timestampSeconds;
        _consecutiveModerateVocalHits = 0;

        if (applyHeldWords
            && Tracker is { HasHeldWords: true }
            && await TryApplyHeldWordsAsync(timestampSeconds, trace, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        if (!ShouldHideForInstrumental(timestampSeconds))
        {
            return null;
        }

        await _commandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureRemoteStateKnownAsync(cancellationToken).ConfigureAwait(false);

            // Reavalia: o operador pode ter pausado ou trocado de slide durante a espera.
            if (ShouldHideForInstrumental(timestampSeconds))
            {
                await SetTextHiddenCoreAsync(true, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _commandGate.Release();
        }

        return null;
    }

    private async Task<AlignmentDecision?> TryApplyHeldWordsAsync(
        double timestampSeconds,
        WindowTrace? trace,
        CancellationToken cancellationToken)
    {
        await _commandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsPaused || IsTextHidden || Tracker is null)
            {
                return null;
            }

            await EnsureRemoteStateKnownAsync(cancellationToken).ConfigureAwait(false);
            SlideTracker tracker = Tracker;
            SlideTrackerState preState = tracker.CaptureState();
            if (tracker.ReevaluateHeldWords(timestampSeconds) is not { } decision)
            {
                return null;
            }

            trace?.MarkDecision(decision);
            if (decision.Action == AlignmentAction.Hold)
            {
                return null;
            }

            await SendTransitionAsync(tracker, preState, decision, trace, cancellationToken).ConfigureAwait(false);
            _lastVocalMatchSeconds = timestampSeconds;
            _consecutiveOffSongChunks = 0;
            _firstOffSongChunkSeconds = -1e9;
            _lastAutoTransition = (decision.CurrentIndex, decision.TargetIndex, DateTimeOffset.UtcNow);
            await RecordAutoTransitionAsync(decision.CurrentIndex, decision.TargetIndex, cancellationToken).ConfigureAwait(false);
            return decision;
        }
        finally
        {
            _commandGate.Release();
        }
    }

    private bool ShouldHideForInstrumental(double timestampSeconds) =>
        !IsPaused
        && AutoHideInstrumental
        && Tracker is not null
        && !IsTextHidden
        && _lastVocalMatchSeconds > -1e8
        && (timestampSeconds - _lastVocalMatchSeconds) >= InstrumentalHideSeconds;

    public void Pause() => IsPaused = true;

    public void Resume(int? currentIndex = null)
    {
        IsPaused = false;
        _consecutiveModerateVocalHits = 0;
        if (Tracker is not null)
        {
            Tracker.ResetWindow();
            if (currentIndex.HasValue)
            {
                Tracker.SetCurrentIndex(currentIndex.Value);
            }
        }
    }

    public async Task SyncManualSlideAsync(int index, double? timestampSeconds = null, CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SyncManualSlideCoreAsync(index, timestampSeconds, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    private async Task SyncManualSlideCoreAsync(int index, double? timestampSeconds, CancellationToken cancellationToken)
    {
        await EnsureRemoteStateKnownAsync(cancellationToken).ConfigureAwait(false);
        if (IsTextHidden)
        {
            await SetTextHiddenCoreAsync(false, cancellationToken).ConfigureAwait(false);
        }

        // Só confirma a mudança local no Tracker APÓS o comando ao controlador concluir com sucesso,
        // preservando a sincronização local/remota em caso de erro HTTP.
        await SendCommandAsync(() => _controller.GoToIndexAsync(index, cancellationToken)).ConfigureAwait(false);

        double? effectiveTs = timestampSeconds
            ?? (_lastObservedTimestampSeconds > -1e8 ? _lastObservedTimestampSeconds : null);

        if (effectiveTs.HasValue)
        {
            if (_lastObservedTimestampSeconds > -1e8 && effectiveTs.Value < _lastObservedTimestampSeconds)
            {
                ResetSessionTiming();
            }

            _lastObservedTimestampSeconds = effectiveTs.Value;
            if (_lastVocalMatchSeconds > -1e8)
            {
                _lastVocalMatchSeconds = effectiveTs.Value;
            }
        }

        _consecutiveModerateVocalHits = 0;
        _consecutiveOffSongChunks = 0;
        _firstOffSongChunkSeconds = -1e9;
        _inLostSyncRecovery = false;

        int? previousIndex = Tracker?.CurrentIndex;
        if (Tracker is not null)
        {
            Tracker.SetCurrentIndex(index, effectiveTs);
            Tracker.ResetWindow();
        }

        await RecordManualTransitionFeedbackAsync(previousIndex, index, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reabre uma música no controlador pelo ID real retido (ShowLyrics / ShowSong).
    /// Em SHADOW MODE o controlador bloqueia escritas HTTP.
    /// </summary>
    public async Task ReopenSongAsync(string realSongId, int? initialIndex = null, CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SendCommandAsync(() => _controller.ShowSongAsync(realSongId, initialIndex, cancellationToken)).ConfigureAwait(false);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    public async Task<AlignmentDecision?> OnTranscriptAsync(TranscriptChunk chunk, CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await OnTranscriptCoreAsync(chunk, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    private async Task<AlignmentDecision?> OnTranscriptCoreAsync(TranscriptChunk chunk, CancellationToken cancellationToken)
    {
        if (IsPaused || Tracker is null)
        {
            return null;
        }

        await EnsureRemoteStateKnownAsync(cancellationToken).ConfigureAwait(false);

        // Mantém a mesma instância até o fim: a música pode ser trocada durante o envio HTTP.
        SlideTracker tracker = Tracker;

        if (_lastObservedTimestampSeconds > -1e8 && chunk.TimestampSeconds < _lastObservedTimestampSeconds)
        {
            ResetSessionTiming();
        }

        _lastObservedTimestampSeconds = chunk.TimestampSeconds;

        SlideTrackerState preState = tracker.CaptureState();
        bool wasRecoverySearch = IsTextHidden;
        AlignmentDecision decision = tracker.Update(chunk, isRecoverySearch: wasRecoverySearch);

        chunk.Trace?.MarkDecision(decision);

        bool isCooldownHold = decision.IsCooldownHold;
        bool strongVocal = decision.Confidence >= _options.MinConfidence || decision.Action != AlignmentAction.Hold;
        bool moderateVocal = decision.Confidence >= VocalPresenceConfidence;
        int incomingTokenCount = TextNormalizer.Tokenize(chunk.Text).Length;
        double incomingBestScore = !strongVocal && !isCooldownHold && incomingTokenCount >= 2
            ? tracker.EvaluateIncomingChunkBestScore(chunk.Text)
            : 1.0;
        bool isOffSongIncomingChunk = !strongVocal && !isCooldownHold && incomingTokenCount >= 2 && incomingBestScore < 0.44;

        if (strongVocal)
        {
            _lastVocalMatchSeconds = chunk.TimestampSeconds;
            _consecutiveModerateVocalHits = 0;
            _consecutiveOffSongChunks = 0;
            _firstOffSongChunkSeconds = -1e9;
        }
        else if (isOffSongIncomingChunk)
        {
            // Mesmo que palavras antigas em `_window` ainda segurem `moderateVocal` no 1º chunk,
            // se o chunk recém-chegado claramente não pertence à música, já conta para detecção de descompasso.
            _consecutiveModerateVocalHits = 0;
            if (_consecutiveOffSongChunks == 0)
            {
                _firstOffSongChunkSeconds = chunk.TimestampSeconds;
            }

            _consecutiveOffSongChunks++;
        }
        else if (moderateVocal || isCooldownHold)
        {
            // Canto parcialmente reconhecido ou trecho logo após troca recente mantém texto visível (não conta como instrumental).
            if (_lastVocalMatchSeconds > -1e8 || moderateVocal)
            {
                _lastVocalMatchSeconds = chunk.TimestampSeconds;
            }

            _consecutiveOffSongChunks = 0;
            _firstOffSongChunkSeconds = -1e9;

            if (moderateVocal)
            {
                _consecutiveModerateVocalHits++;
            }
        }
        else
        {
            _consecutiveModerateVocalHits = 0;
        }

        // 1. Primeiro executa a troca de slide (se houver) — assim, ao sair do F9 em recuperação global,
        //    o Holyrics já posiciona no slide correto ANTES de reexibir o texto (evita piscar slide antigo!).
        if (decision.Action != AlignmentAction.Hold)
        {
            await SendTransitionAsync(tracker, preState, decision, chunk.Trace, cancellationToken).ConfigureAwait(false);
        }

        // 2. Controle de F9: falhar aqui não desfaz a troca de slide, que já foi confirmada.
        //    (reexibir ao reencontrar a música ou ocultar em descompasso / instrumental)
        if (IsTextHidden && (strongVocal || _consecutiveModerateVocalHits >= 2))
        {
            await SetTextHiddenCoreAsync(false, cancellationToken).ConfigureAwait(false);
            _consecutiveModerateVocalHits = 0;
            _inLostSyncRecovery = false;
        }
        else if (!strongVocal && !moderateVocal && !isCooldownHold
            && AutoHideInstrumental && !IsTextHidden)
        {
            bool lostSyncConfirmed = _consecutiveOffSongChunks >= 3
                && _firstOffSongChunkSeconds > -1e8
                && (chunk.TimestampSeconds - _firstOffSongChunkSeconds) >= LostSyncHideSeconds;
            bool instrumentalConfirmed = _lastVocalMatchSeconds > -1e8
                && (chunk.TimestampSeconds - _lastVocalMatchSeconds) >= InstrumentalHideSeconds;

            if (lostSyncConfirmed || instrumentalConfirmed)
            {
                await SetTextHiddenCoreAsync(true, cancellationToken).ConfigureAwait(false);
                if (lostSyncConfirmed)
                {
                    _inLostSyncRecovery = true;
                    tracker.ResetWindow();
                }
            }
        }

        if (decision.Action != AlignmentAction.Hold && decision.CurrentIndex != decision.TargetIndex)
        {
            _lastAutoTransition = (decision.CurrentIndex, decision.TargetIndex, DateTimeOffset.UtcNow);
            await RecordAutoTransitionAsync(decision.CurrentIndex, decision.TargetIndex, cancellationToken).ConfigureAwait(false);
        }

        return decision;
    }

    private async Task SendTransitionAsync(
        SlideTracker tracker,
        SlideTrackerState preState,
        AlignmentDecision decision,
        WindowTrace? trace,
        CancellationToken cancellationToken)
    {
        bool useRelativeAdvance = !_remoteIndexesReliable
            && decision.Action == AlignmentAction.Advance
            && decision.TargetIndex == decision.CurrentIndex + 1;

        // Em SHADOW nada é enviado: não há tempo de resposta a medir.
        WindowTrace? sendTrace = _controller.ShadowMode ? null : trace;
        sendTrace?.MarkSendStarted();
        try
        {
            await SendCommandAsync(() => useRelativeAdvance
                ? _controller.NextSlideAsync(cancellationToken)
                : _controller.GoToIndexAsync(decision.TargetIndex, cancellationToken)).ConfigureAwait(false);
            sendTrace?.MarkSendFinished(failed: false);
        }
        catch
        {
            // A troca não foi confirmada: volta ao slide anterior.
            sendTrace?.MarkSendFinished(failed: true);
            tracker.RestoreState(preState);
            throw;
        }
    }

    private async Task RecordAutoTransitionAsync(int fromIndex, int toIndex, CancellationToken cancellationToken)
    {
        if (IsOfflineTestSession || _controller.ShadowMode || _transitionMemoryStore is null || Tracker is null || string.IsNullOrWhiteSpace(CurrentSongSignature))
        {
            return;
        }

        try
        {
            await _transitionMemoryStore
                .RecordTransitionAsync(CurrentSongSignature, Tracker.Song.Title, fromIndex, toIndex, isManual: false, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // Falha na gravação de memória auxiliar nunca interrompe o culto.
        }
    }

    private async Task RecordManualTransitionFeedbackAsync(int? previousIndex, int newIndex, CancellationToken cancellationToken)
    {
        if (IsOfflineTestSession || _controller.ShadowMode || _transitionMemoryStore is null || Tracker is null || string.IsNullOrWhiteSpace(CurrentSongSignature))
        {
            return;
        }

        try
        {
            if (_lastAutoTransition is { } recentAuto
                && (DateTimeOffset.UtcNow - recentAuto.TimestampUtc).TotalSeconds <= ManualCorrectionWindowSeconds
                && recentAuto.ToIndex != newIndex)
            {
                // Autocorreção imediata: operador corrigiu a IA em < 4s -> penaliza transição errada e reforça a certa!
                await _transitionMemoryStore
                    .RecordCorrectionPenaltyAsync(
                        CurrentSongSignature,
                        Tracker.Song.Title,
                        recentAuto.FromIndex,
                        recentAuto.ToIndex,
                        newIndex,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                _lastAutoTransition = null;
                await LoadLearnedTransitionPriorsAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (previousIndex is int prev && prev != newIndex)
            {
                await _transitionMemoryStore
                    .RecordTransitionAsync(CurrentSongSignature, Tracker.Song.Title, prev, newIndex, isManual: true, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch
        {
            // Falha na gravação de memória auxiliar nunca interrompe o operador.
        }
    }

    /// <summary>
    /// Registra uma projeção manual de versículo sem sobrescrever a supressão da janela deslizante
    /// da referência automática anterior (evita que a janela anterior desfaça o ajuste manual).
    /// </summary>
    public void RecordManualBibleProjection(BibleReference reference, double? timestampSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(reference);
        CurrentBibleReference = reference;
        _lastManualBibleKey = BuildBibleKey(reference);
        _lastAutoNavSignature = null;
        double ts = timestampSeconds ?? (_lastObservedTimestampSeconds > -1e8 ? _lastObservedTimestampSeconds : 0.0);
        BibleParser.SetContext(reference.Book, reference.Chapter, ts);
        ReadingTracker.StartReading(reference, ts);
    }

    /// <summary>
    /// Atualiza apenas a referência bíblica local (ex.: ao trocar a versão na UI antes de projetar).
    /// </summary>
    public void SetCurrentBibleVersion(string bibleVersion)
    {
        if (CurrentBibleReference is not null && !string.IsNullOrWhiteSpace(bibleVersion))
        {
            CurrentBibleReference = CurrentBibleReference with { Version = bibleVersion.Trim().ToUpperInvariant() };
        }
    }

    /// <summary>
    /// Navegação manual por botões (← Verso ant. / Verso próx. →), respeitando limites de capítulo,
    /// versão selecionada, SHADOW MODE e preservação de estado em falha HTTP.
    /// </summary>
    public async Task<BibleProjectionResult> StepBibleVerseAsync(
        int delta,
        string bibleVersion,
        double? timestampSeconds = null,
        CancellationToken cancellationToken = default)
    {
        if (delta == 0)
        {
            return new BibleProjectionResult(
                BibleProjectionStatus.Ignored,
                CurrentBibleReference,
                BibleParser.LastBook,
                BibleParser.LastChapter);
        }

        await _commandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureRemoteStateKnownAsync(cancellationToken).ConfigureAwait(false);

            BibleReference? cur = CurrentBibleReference;
            if (cur is null)
            {
                return new BibleProjectionResult(
                    BibleProjectionStatus.Ignored,
                    null,
                    BibleParser.LastBook,
                    BibleParser.LastChapter,
                    Note: "Nenhum versículo ativo para navegar.");
            }

            BibleNavigationDirection dir = delta > 0 ? BibleNavigationDirection.Next : BibleNavigationDirection.Previous;
            int steps = Math.Abs(delta);
            (BibleReference? targetRef, BibleProjectionStatus? blockedStatus, string? boundaryNote) = await ResolveSteppedReferenceAsync(
                cur,
                dir,
                steps,
                bibleVersion,
                cancellationToken).ConfigureAwait(false);

            if (targetRef is null)
            {
                return new BibleProjectionResult(
                    blockedStatus ?? BibleProjectionStatus.BoundaryReached,
                    cur with { Version = bibleVersion },
                    BibleParser.LastBook,
                    BibleParser.LastChapter,
                    Note: boundaryNote);
            }

            await SendCommandAsync(() => _controller.ShowVerseAsync(targetRef, cancellationToken)).ConfigureAwait(false);
            if (IsBibleStagedHidden)
            {
                await SetTextHiddenCoreAsync(false, cancellationToken).ConfigureAwait(false);
            }

            double ts = timestampSeconds ?? (_lastObservedTimestampSeconds > -1e8 ? _lastObservedTimestampSeconds : 0.0);
            CurrentBibleReference = targetRef;
            _lastManualBibleKey = BuildBibleKey(targetRef);
            _lastAutoNavSignature = null;
            BibleParser.SetContext(targetRef.Book, targetRef.Chapter, ts);
            ReadingTracker.StartReading(targetRef, ts);

            return new BibleProjectionResult(
                _controller.ShadowMode ? BibleProjectionStatus.SimulatedShadow : BibleProjectionStatus.ProjectedLive,
                targetRef,
                BibleParser.LastBook,
                BibleParser.LastChapter,
                Note: boundaryNote);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    /// <summary>
    /// Executa um comando vocal contextual de navegação bíblica (ex.: "próximo versículo", "avança",
    /// "volta um versículo") preservando contexto, versão, deduplicação, limites de capítulo,
    /// SHADOW MODE, pausa e rollback em falha de envio.
    /// </summary>
    public async Task<BibleProjectionResult> OnBibleVoiceCommandAsync(
        string deltaText,
        double timestampSeconds,
        string bibleVersion,
        string? fullContextText = null,
        CancellationToken cancellationToken = default)
    {
        BibleVoiceCommand? cmd = BibleVoiceCommandParser.Parse(deltaText, fullContextText);
        if (cmd is null)
        {
            return new BibleProjectionResult(
                BibleProjectionStatus.Ignored,
                CurrentBibleReference,
                BibleParser.LastBook,
                BibleParser.LastChapter);
        }

        await _commandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureRemoteStateKnownAsync(cancellationToken).ConfigureAwait(false);

            if (_lastObservedTimestampSeconds > -1e8 && timestampSeconds < _lastObservedTimestampSeconds)
            {
                _lastAutoNavSeconds = -1e9;
                _lastAutoNavSignature = null;
            }

            _lastObservedTimestampSeconds = timestampSeconds;

            BibleReference? cur = CurrentBibleReference;
            if (cur is null || BibleParser.LastBook is null || BibleParser.LastChapter is null)
            {
                return new BibleProjectionResult(
                    BibleProjectionStatus.Ignored,
                    null,
                    BibleParser.LastBook,
                    BibleParser.LastChapter,
                    NavigationCommand: cmd,
                    Note: "Comando vocal de versículo ignorado: nenhum versículo ativo no contexto.");
            }

            if (IsPaused)
            {
                return new BibleProjectionResult(
                    BibleProjectionStatus.DetectedPaused,
                    cur with { Version = bibleVersion },
                    BibleParser.LastBook,
                    BibleParser.LastChapter,
                    NavigationCommand: cmd,
                    Note: $"Comando '{cmd.MatchedPhrase}' detectado (IA pausada — não executado).");
            }

            string navSignature = $"{cmd.Direction}|{cmd.Steps}";
            if (_lastAutoNavSeconds > -1e8 && timestampSeconds < _lastAutoNavSeconds)
            {
                _lastAutoNavSeconds = -1e9;
            }

            bool isDuplicateCommand = string.Equals(navSignature, _lastAutoNavSignature, StringComparison.Ordinal)
                && (timestampSeconds - _lastAutoNavSeconds) < BibleNavigationCooldownSeconds;
            if (isDuplicateCommand)
            {
                return new BibleProjectionResult(
                    BibleProjectionStatus.DuplicateSuppressed,
                    cur with { Version = bibleVersion },
                    BibleParser.LastBook,
                    BibleParser.LastChapter,
                    NavigationCommand: cmd,
                    Note: "Comando repetido na janela deslizante suprimido.");
            }

            (BibleReference? targetRef, BibleProjectionStatus? blockedStatus, string? boundaryNote) = await ResolveSteppedReferenceAsync(
                cur,
                cmd.Direction,
                cmd.Steps,
                bibleVersion,
                cancellationToken).ConfigureAwait(false);

            if (targetRef is null)
            {
                // Só aplica cooldown de duplicata quando o limite real do capítulo foi atingido;
                // se a contagem estava indisponível/falhou, não suprime retry posterior caso o provedor se recupere.
                if (blockedStatus == BibleProjectionStatus.BoundaryReached)
                {
                    _lastAutoNavSignature = navSignature;
                    _lastAutoNavSeconds = timestampSeconds;
                }

                return new BibleProjectionResult(
                    blockedStatus ?? BibleProjectionStatus.BoundaryReached,
                    cur with { Version = bibleVersion },
                    BibleParser.LastBook,
                    BibleParser.LastChapter,
                    NavigationCommand: cmd,
                    Note: boundaryNote);
            }

            // Só confirma referência e deduplicação APÓS o envio ao controlador concluir com sucesso.
            await SendCommandAsync(() => _controller.ShowVerseAsync(targetRef, cancellationToken)).ConfigureAwait(false);
            if (IsBibleStagedHidden)
            {
                await SetTextHiddenCoreAsync(false, cancellationToken).ConfigureAwait(false);
            }

            CurrentBibleReference = targetRef;
            BibleParser.SetContext(targetRef.Book, targetRef.Chapter, timestampSeconds);
            ReadingTracker.StartReading(targetRef, timestampSeconds);
            _lastAutoNavSignature = navSignature;
            _lastAutoNavSeconds = timestampSeconds;
            _lastAutoBibleKey = BuildBibleKey(targetRef);
            _lastAutoBibleProjectionSeconds = timestampSeconds;
            _lastManualBibleKey = null;

            return new BibleProjectionResult(
                _controller.ShadowMode ? BibleProjectionStatus.SimulatedShadow : BibleProjectionStatus.ProjectedLive,
                targetRef,
                BibleParser.LastBook,
                BibleParser.LastChapter,
                NavigationCommand: cmd,
                Note: boundaryNote ?? $"Navegação por voz ({cmd.MatchedPhrase}): {targetRef.Formatted}.");
        }
        finally
        {
            _commandGate.Release();
        }
    }

    /// <summary>
    /// Processa um trecho transcrito no modo Palavra e, quando `autoProject` estiver ativo,
    /// `IsPaused` for falso e não for repetição imediata da janela deslizante, projeta o versículo
    /// no controlador (em SHADOW MODE o controlador bloqueia escritas HTTP).
    /// </summary>
    public async Task<BibleProjectionResult> OnBibleTranscriptAsync(
        string text,
        double timestampSeconds,
        string bibleVersion,
        bool autoProject = true,
        CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureRemoteStateKnownAsync(cancellationToken).ConfigureAwait(false);

            _lastObservedTimestampSeconds = timestampSeconds;
            BibleReference? parsed = BibleParser.Parse(text, timestampSeconds);
            if (parsed is null)
            {
                return new BibleProjectionResult(
                    BibleProjectionStatus.Ignored,
                    null,
                    BibleParser.LastBook,
                    BibleParser.LastChapter);
            }

            BibleReference resolved = parsed with { Version = bibleVersion };
            if (!autoProject)
            {
                CurrentBibleReference = resolved;
                ReadingTracker.StartReading(resolved, -1e9);
                _lastAutoNavSignature = null;
                return new BibleProjectionResult(
                    BibleProjectionStatus.DetectedOnly,
                    resolved,
                    BibleParser.LastBook,
                    BibleParser.LastChapter,
                    Note: resolved.IsImplicitVerseOne
                        ? "Capítulo sem versículo — abrindo no v.1 (aguardando versículo ou projeção manual)."
                        : null);
            }

            if (IsPaused)
            {
                return new BibleProjectionResult(
                    BibleProjectionStatus.DetectedPaused,
                    resolved,
                    BibleParser.LastBook,
                    BibleParser.LastChapter);
            }

            string key = BuildBibleKey(resolved);
            if (_lastAutoBibleProjectionSeconds > -1e8 && timestampSeconds < _lastAutoBibleProjectionSeconds)
            {
                _lastAutoBibleProjectionSeconds = -1e9;
            }

            bool isSlidingWindowRepeat = string.Equals(key, _lastAutoBibleKey, StringComparison.OrdinalIgnoreCase)
                && (timestampSeconds - _lastAutoBibleProjectionSeconds) < BibleDuplicateCooldownSeconds;
            bool alreadyProjectedManually = string.Equals(key, _lastManualBibleKey, StringComparison.OrdinalIgnoreCase);

            if (isSlidingWindowRepeat || alreadyProjectedManually)
            {
                return new BibleProjectionResult(
                    BibleProjectionStatus.DuplicateSuppressed,
                    resolved,
                    BibleParser.LastBook,
                    BibleParser.LastChapter);
            }

            // Só grava a referência ativa e a deduplicação APÓS o envio bem-sucedido para não suprimir retry em caso de falha
            await SendCommandAsync(() => _controller.ShowVerseAsync(resolved, cancellationToken)).ConfigureAwait(false);
            if (IsBibleStagedHidden)
            {
                await SetTextHiddenCoreAsync(false, cancellationToken).ConfigureAwait(false);
            }

            CurrentBibleReference = resolved;
            ReadingTracker.StartReading(resolved, timestampSeconds);
            _lastAutoBibleKey = key;
            _lastAutoBibleProjectionSeconds = timestampSeconds;
            _lastManualBibleKey = null;
            _lastAutoNavSignature = null;

            return new BibleProjectionResult(
                _controller.ShadowMode ? BibleProjectionStatus.SimulatedShadow : BibleProjectionStatus.ProjectedLive,
                resolved,
                BibleParser.LastBook,
                BibleParser.LastChapter,
                Note: resolved.IsImplicitVerseOne
                    ? "Capítulo sem versículo — aberto no v.1."
                    : null);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    private async Task<(BibleReference? Target, BibleProjectionStatus? BlockedStatus, string? Note)> ResolveSteppedReferenceAsync(
        BibleReference current,
        BibleNavigationDirection direction,
        int steps,
        string bibleVersion,
        CancellationToken cancellationToken)
    {
        int clampedSteps = Math.Clamp(steps, 1, 5);

        // Retrocesso (Previous): o limite inferior é invariante (v.1) em todos os capítulos e traduções.
        if (direction == BibleNavigationDirection.Previous)
        {
            if (current.VerseStart <= 1 && current.VerseEnd is null)
            {
                return (null, BibleProjectionStatus.BoundaryReached,
                    $"Já está no versículo 1 de {current.Book} {current.Chapter} (início do capítulo).");
            }

            int rawPrev = current.VerseStart - clampedSteps;
            int targetPrev = Math.Max(1, rawPrev);
            string? prevNote = rawPrev < 1
                ? $"Ajustado ao início de {current.Book} {current.Chapter} (v.1)."
                : null;

            return (
                new BibleReference(
                    current.Book,
                    current.Chapter,
                    targetPrev,
                    VerseEnd: null,
                    Version: bibleVersion,
                    ResolvedFromContext: true,
                    IsImplicitVerseOne: false),
                null,
                prevNote);
        }

        // Avanço (Next): como ShowVerse é documentado como método sem retorno na API do Holyrics
        // (não garante erro nem confirma fim de capítulo), NUNCA usa MaxVerseInBible (176) como fallback
        // quando a contagem real do capítulo é desconhecida ou falhou — evita fabricar versículo inexistente.
        int currentAnchor = current.VerseEnd ?? current.VerseStart;
        if (_bibleTextProvider is null && (!AllowConsultationForBibleReading || _bibleReadingFallbackProvider is null))
        {
            return (null, BibleProjectionStatus.ChapterLimitUnknown,
                $"Avanço bloqueado: limite de versículos de {current.Book} {current.Chapter} ({bibleVersion}) desconhecido sem fonte bíblica verificada. Informe o versículo explicitamente.");
        }

        int? maxVerseInChapter = null;
        if (_bibleTextProvider is not null)
        {
            try
            {
                maxVerseInChapter = await _bibleTextProvider
                    .GetChapterVerseCountAsync(current.Book, current.Chapter, bibleVersion, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return (null, BibleProjectionStatus.ChapterLimitUnknown,
                    $"Avanço bloqueado: falha ao consultar o limite de versículos de {current.Book} {current.Chapter} ({bibleVersion}): {ex.Message}");
            }
        }

        // Quando não há catálogo JSON local da versão exata (ex.: ARA/NVI), usa a contagem de versículos
        // da base embutida de consulta (Bíblia Livre) como limite estrutural seguro do capítulo,
        // mantendo intacta a versão projetada (`bibleVersion`) enviada ao Holyrics.
        if ((maxVerseInChapter is null || maxVerseInChapter < 1)
            && AllowConsultationForBibleReading
            && _bibleReadingFallbackProvider is not null)
        {
            try
            {
                BibleConsultationResult consult = await _bibleReadingFallbackProvider
                    .GetConsultationTextAsync(current, cancellationToken)
                    .ConfigureAwait(false);
                maxVerseInChapter = consult.ConsultationChapterVerseCount;

                if (maxVerseInChapter is null or < 1)
                {
                    BibleConsultationResult firstVerse = await _bibleReadingFallbackProvider
                        .GetConsultationTextAsync(
                            new BibleReference(current.Book, current.Chapter, 1, null, bibleVersion),
                            cancellationToken)
                        .ConfigureAwait(false);
                    maxVerseInChapter = firstVerse.ConsultationChapterVerseCount;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                maxVerseInChapter = null;
            }
        }

        if (maxVerseInChapter is not int maxV || maxV < 1)
        {
            return (null, BibleProjectionStatus.ChapterLimitUnknown,
                $"Avanço bloqueado: contagem de versículos de {current.Book} {current.Chapter} indisponível para {bibleVersion} (ShowVerse não valida fim de capítulo). Informe o versículo explicitamente.");
        }

        if (currentAnchor >= maxV)
        {
            return (null, BibleProjectionStatus.BoundaryReached,
                $"Fim do capítulo: {current.Book} {current.Chapter} possui {maxV} versículo(s) em {bibleVersion}.");
        }

        int rawTarget = currentAnchor + clampedSteps;
        int targetVerse = Math.Min(rawTarget, maxV);
        string? note = rawTarget > maxV
            ? $"Ajustado ao último versículo de {current.Book} {current.Chapter} (v.{maxV})."
            : null;

        return (
            new BibleReference(
                current.Book,
                current.Chapter,
                targetVerse,
                VerseEnd: null,
                Version: bibleVersion,
                ResolvedFromContext: true,
                IsImplicitVerseOne: false),
            null,
            note);
    }

    public Task<BibleProjectionResult> OnBibleReadingTranscriptAsync(
        string spokenDelta,
        double timestampSeconds,
        string bibleVersion,
        CancellationToken cancellationToken = default) =>
        OnBibleReadingTranscriptAsync(spokenDelta, fullWindowText: null, timestampSeconds, bibleVersion, cancellationToken);

    /// <summary>
    /// Reavalia a leitura acumulada durante silêncio/pausa do pastor (ex.: fim de versículo seguido de pausa).
    /// </summary>
    public Task<BibleProjectionResult> OnBibleSilenceTickAsync(
        double timestampSeconds,
        string bibleVersion,
        CancellationToken cancellationToken = default) =>
        OnBibleReadingTranscriptAsync(spokenDelta: string.Empty, fullWindowText: null, timestampSeconds, bibleVersion, cancellationToken);

    /// <summary>
    /// Acompanha a leitura falada do versículo ativo e executa o fluxo automático de backstage via F9:
    /// 1) Fim da leitura do versículo atual -> F9 ON (oculta para a igreja) + ShowVerse(v+1) no backstage.
    /// 2) Se o pastor continuar lendo v+1 -> F9 OFF (revela para a igreja).
    /// 3) Se o pastor comentar/explicar -> mantém F9 ON (tela da igreja limpa).
    /// </summary>
    public async Task<BibleProjectionResult> OnBibleReadingTranscriptAsync(
        string spokenDelta,
        string? fullWindowText,
        double timestampSeconds,
        string bibleVersion,
        CancellationToken cancellationToken = default)
    {
        if (!AutoAdvanceBibleReading || IsPaused)
        {
            return new BibleProjectionResult(
                BibleProjectionStatus.Ignored,
                CurrentBibleReference,
                BibleParser.LastBook,
                BibleParser.LastChapter);
        }

        await _commandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureRemoteStateKnownAsync(cancellationToken).ConfigureAwait(false);

            if (!AutoAdvanceBibleReading || IsPaused || CurrentBibleReference is null)
            {
                return new BibleProjectionResult(
                    BibleProjectionStatus.Ignored,
                    CurrentBibleReference,
                    BibleParser.LastBook,
                    BibleParser.LastChapter);
            }

            if (_lastObservedTimestampSeconds > -1e8 && timestampSeconds < _lastObservedTimestampSeconds)
            {
                ReadingTracker.Reset();
            }

            _lastObservedTimestampSeconds = timestampSeconds;

            BibleReference activeRef = CurrentBibleReference with
            {
                Version = string.IsNullOrWhiteSpace(bibleVersion) ? CurrentBibleReference.Version : bibleVersion
            };

            bool skipNextLookup = ReadingTracker.Stage is BibleReadingStage.StagedHiddenNext or BibleReadingStage.GraceNextVisible;
            BibleReadingContext? context = await ResolveReadingContextAsync(
                activeRef,
                skipNextLookup,
                cancellationToken).ConfigureAwait(false);

            if (context is null)
            {
                return new BibleProjectionResult(
                    BibleProjectionStatus.Ignored,
                    CurrentBibleReference,
                    BibleParser.LastBook,
                    BibleParser.LastChapter);
            }

            BibleReadingTrackerState preState = ReadingTracker.CaptureState();
            BibleReadingDecision decision = string.IsNullOrWhiteSpace(spokenDelta) && string.IsNullOrWhiteSpace(fullWindowText)
                ? ReadingTracker.EvaluateSilence(timestampSeconds, context)
                : ReadingTracker.Update(spokenDelta, timestampSeconds, context, fullWindowText);

            try
            {
                switch (decision.Action)
                {
                    case BibleReadingAction.AdvanceGraceVisible when decision.TargetReference is not null:
                    {
                        await SendCommandAsync(() => _controller.ShowVerseAsync(decision.TargetReference, cancellationToken)).ConfigureAwait(false);
                        if (IsTextHidden)
                        {
                            await SetTextHiddenCoreAsync(false, cancellationToken).ConfigureAwait(false);
                        }

                        CurrentBibleReference = decision.TargetReference;
                        BibleParser.SetContext(decision.TargetReference.Book, decision.TargetReference.Chapter, timestampSeconds);
                        _lastAutoBibleKey = BuildBibleKey(decision.TargetReference);
                        _lastAutoBibleProjectionSeconds = timestampSeconds;
                        _lastManualBibleKey = null;

                        return new BibleProjectionResult(
                            _controller.ShadowMode ? BibleProjectionStatus.SimulatedShadow : BibleProjectionStatus.ProjectedLive,
                            decision.TargetReference,
                            BibleParser.LastBook,
                            BibleParser.LastChapter,
                            Note: decision.Reason,
                            ReadingAction: decision.Action);
                    }

                    case BibleReadingAction.HideGraceToBackstage:
                    {
                        await SetTextHiddenCoreAsync(true, cancellationToken).ConfigureAwait(false);
                        BibleReference target = decision.TargetReference ?? CurrentBibleReference;

                        return new BibleProjectionResult(
                            BibleProjectionStatus.StagedHiddenNext,
                            target,
                            BibleParser.LastBook,
                            BibleParser.LastChapter,
                            Note: decision.Reason,
                            ReadingAction: decision.Action);
                    }

                    case BibleReadingAction.StageNextHidden when decision.TargetReference is not null:
                    {
                        bool wasHidden = IsTextHidden;
                        await SetTextHiddenCoreAsync(true, cancellationToken).ConfigureAwait(false);
                        try
                        {
                            await SendCommandAsync(() => _controller.ShowVerseAsync(decision.TargetReference, cancellationToken)).ConfigureAwait(false);
                        }
                        catch when (!wasHidden)
                        {
                            await TryRevealTextAsync(cancellationToken).ConfigureAwait(false);
                            throw;
                        }

                        CurrentBibleReference = decision.TargetReference;
                        BibleParser.SetContext(decision.TargetReference.Book, decision.TargetReference.Chapter, timestampSeconds);
                        _lastAutoBibleKey = BuildBibleKey(decision.TargetReference);
                        _lastAutoBibleProjectionSeconds = timestampSeconds;
                        _lastManualBibleKey = null;

                        return new BibleProjectionResult(
                            BibleProjectionStatus.StagedHiddenNext,
                            decision.TargetReference,
                            BibleParser.LastBook,
                            BibleParser.LastChapter,
                            Note: decision.Reason,
                            ReadingAction: decision.Action);
                    }

                    case BibleReadingAction.AdvanceVisible when decision.TargetReference is not null:
                    {
                        await SendCommandAsync(() => _controller.ShowVerseAsync(decision.TargetReference, cancellationToken)).ConfigureAwait(false);
                        if (IsTextHidden)
                        {
                            await SetTextHiddenCoreAsync(false, cancellationToken).ConfigureAwait(false);
                        }

                        CurrentBibleReference = decision.TargetReference;
                        BibleParser.SetContext(decision.TargetReference.Book, decision.TargetReference.Chapter, timestampSeconds);
                        _lastAutoBibleKey = BuildBibleKey(decision.TargetReference);
                        _lastAutoBibleProjectionSeconds = timestampSeconds;
                        _lastManualBibleKey = null;

                        return new BibleProjectionResult(
                            _controller.ShadowMode ? BibleProjectionStatus.SimulatedShadow : BibleProjectionStatus.ProjectedLive,
                            decision.TargetReference,
                            BibleParser.LastBook,
                            BibleParser.LastChapter,
                            Note: decision.Reason,
                            ReadingAction: decision.Action);
                    }

                    case BibleReadingAction.RevealStagedVerse when decision.TargetReference is not null:
                    {
                        await SetTextHiddenCoreAsync(false, cancellationToken).ConfigureAwait(false);
                        CurrentBibleReference = decision.TargetReference;
                        BibleParser.SetContext(decision.TargetReference.Book, decision.TargetReference.Chapter, timestampSeconds);

                        return new BibleProjectionResult(
                            BibleProjectionStatus.RevealedStaged,
                            decision.TargetReference,
                            BibleParser.LastBook,
                            BibleParser.LastChapter,
                            Note: decision.Reason,
                            ReadingAction: decision.Action);
                    }

                    case BibleReadingAction.HideAtEndOfChapter:
                    {
                        await SetTextHiddenCoreAsync(true, cancellationToken).ConfigureAwait(false);

                        return new BibleProjectionResult(
                            BibleProjectionStatus.HiddenEndOfChapter,
                            decision.TargetReference ?? CurrentBibleReference,
                            BibleParser.LastBook,
                            BibleParser.LastChapter,
                            Note: decision.Reason,
                            ReadingAction: decision.Action);
                    }

                    default:
                        return new BibleProjectionResult(
                            BibleProjectionStatus.Ignored,
                            CurrentBibleReference,
                            BibleParser.LastBook,
                            BibleParser.LastChapter,
                            Note: decision.Reason,
                            ReadingAction: decision.Action);
                }
            }
            catch
            {
                ReadingTracker.RestoreState(preState);
                throw;
            }
        }
        finally
        {
            _commandGate.Release();
        }
    }

    /// <summary>
    /// Desfaz o F9 quando o versículo seguinte não pôde ser preparado, para a igreja não ficar sem texto.
    /// </summary>
    private async Task TryRevealTextAsync(CancellationToken cancellationToken)
    {
        try
        {
            await SetTextHiddenCoreAsync(false, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // A falha original é a que interessa ao operador; o próximo comando relê o estado real.
        }
    }

    private async Task<BibleReadingContext?> ResolveReadingContextAsync(
        BibleReference activeRef,
        bool isStagedHidden,
        CancellationToken cancellationToken)
    {
        string version = string.IsNullOrWhiteSpace(activeRef.Version) ? "ARA" : activeRef.Version.Trim().ToUpperInvariant();
        BibleReference normalized = activeRef with { Version = version };
        int nextVerseNumber = (normalized.VerseEnd ?? normalized.VerseStart) + 1;

        // 1. Preferência absoluta: base verificada exata da versão selecionada.
        if (_bibleTextProvider is not null)
        {
            try
            {
                BibleTextLookupResult cur = await _bibleTextProvider
                    .GetVerseTextAsync(normalized, cancellationToken)
                    .ConfigureAwait(false);

                if (cur.Status == BibleTextLookupStatus.Found && !string.IsNullOrWhiteSpace(cur.Text))
                {
                    BibleReference? nextRef = null;
                    string? nextText = null;
                    if (!isStagedHidden)
                    {
                        int? maxV = cur.ChapterVerseCount ?? await _bibleTextProvider
                            .GetChapterVerseCountAsync(normalized.Book, normalized.Chapter, version, cancellationToken)
                            .ConfigureAwait(false);

                        if (maxV is int chapterMax && nextVerseNumber <= chapterMax)
                        {
                            BibleReference candidateNext = new(normalized.Book, normalized.Chapter, nextVerseNumber, null, version, ResolvedFromContext: true);
                            BibleTextLookupResult nextLookup = await _bibleTextProvider
                                .GetVerseTextAsync(candidateNext, cancellationToken)
                                .ConfigureAwait(false);

                            if (nextLookup.Status == BibleTextLookupStatus.Found && !string.IsNullOrWhiteSpace(nextLookup.Text))
                            {
                                nextRef = candidateNext;
                                nextText = nextLookup.Text;
                            }
                        }
                    }

                    return new BibleReadingContext(
                        normalized,
                        cur.Text,
                        nextRef,
                        nextText,
                        IsApproximateReference: false,
                        SourceLabel: cur.SourceName ?? version);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Tenta fallback de consulta abaixo se habilitado.
            }
        }

        // 2. Fallback opcional apenas para rastreamento aproximado de leitura (ex.: Bíblia Livre CC BY 3.0 BR),
        //    preservando integralmente a versão projetada (`version`) enviada ao Holyrics.
        if (AllowConsultationForBibleReading && _bibleReadingFallbackProvider is not null)
        {
            try
            {
                BibleConsultationResult curConsult = await _bibleReadingFallbackProvider
                    .GetConsultationTextAsync(normalized, cancellationToken)
                    .ConfigureAwait(false);

                if (curConsult.Status == BibleTextLookupStatus.Found && !string.IsNullOrWhiteSpace(curConsult.Text))
                {
                    BibleReference? nextRef = null;
                    string? nextText = null;
                    if (!isStagedHidden)
                    {
                        bool withinConsultBounds = curConsult.ConsultationChapterVerseCount is not int maxC
                            || nextVerseNumber <= maxC;
                        if (withinConsultBounds)
                        {
                            BibleReference candidateNext = new(normalized.Book, normalized.Chapter, nextVerseNumber, null, version, ResolvedFromContext: true);
                            BibleConsultationResult nextConsult = await _bibleReadingFallbackProvider
                                .GetConsultationTextAsync(candidateNext, cancellationToken)
                                .ConfigureAwait(false);

                            if (nextConsult.Status == BibleTextLookupStatus.Found && !string.IsNullOrWhiteSpace(nextConsult.Text))
                            {
                                nextRef = candidateNext;
                                nextText = nextConsult.Text;
                            }
                        }
                    }

                    string label = curConsult.Metadata?.TranslationName ?? "Bíblia Livre (consulta)";
                    return new BibleReadingContext(
                        normalized,
                        curConsult.Text,
                        nextRef,
                        nextText,
                        IsApproximateReference: true,
                        SourceLabel: label);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private static string BuildBibleKey(BibleReference reference) =>
        $"{reference.Formatted}|{reference.Version ?? string.Empty}";
}
