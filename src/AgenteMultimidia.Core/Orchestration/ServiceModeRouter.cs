using System.Text.RegularExpressions;
using AgenteMultimidia.Core.Alignment;
using AgenteMultimidia.Core.Bible;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Orchestration;

public sealed record ServiceModeRouteResult(
    ServicePhase TargetPhase,
    bool ModeChanged,
    BibleProjectionResult? BibleResult = null,
    AlignmentDecision? WorshipDecision = null,
    bool RequiresManualSongOpenInHolyrics = false,
    bool ReopenedSongInHolyrics = false,
    bool ReopenSimulatedInShadow = false,
    string? Note = null);

/// <summary>
/// Roteador conservador de contexto entre Louvor e Palavra, independente da aba atual.
/// - Usa `deltaText` como fonte primária para evitar que sobreposição antiga em `fullText`
///   bloqueie o retorno para Louvor ou reprojete versículos antigos.
/// - Serializa chamadas concorrentes de `ProcessTranscriptAsync` e descarta transições obsoletas
///   se o operador pausar ou trocar a aba manualmente durante uma chamada HTTP em voo.
/// - Trata eventos remotos do Holyrics por borda (edge-triggered) e época (`epoch`), evitando
///   que polling atrasado ou estado bíblico repetido desfaça a seleção local de Louvor.
/// </summary>
public sealed partial class ServiceModeRouter
{
    [GeneratedRegex(@"(\d+|\b(vers[ií]culo|verso|cap[ií]tulo|salmo|salmos|g[eê]nesis|[eê]xodo|isa[ií]as|jeremias|mateus|marcos|lucas|jo[aã]o|atos|romanos|cor[ií]ntios|g[aá]latas|ef[eé]sios|filipenses|colossenses|tim[oó]teo|hebreus|tiago|pedro|apocalipse)\b)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BibleHintTokenRegex();

    private readonly LiveProjectionRunner _runner;
    private readonly SemaphoreSlim _routeGate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly Queue<string> _recentDeltaWords = new();

    private ServicePhase _currentPhase = ServicePhase.Worship;
    private bool _remotePresentationIsBible;
    private string? _retainedHolyricsSongId;
    private string? _retainedSongInstanceId;
    private bool _retainedSongHasNumberGaps;
    private string? _lastRemoteType;
    private string? _lastRemoteKey;
    private string? _lastSeenBibleKey;
    private string? _lastProcessedFullText;
    private string? _lastWorshipEvidenceSignature;
    private double _lastSwitchSeconds = -1e9;
    private int _consecutiveWorshipHits;
    private int _lastWorshipMatchedSlide = -1;
    private long _stateVersion;
    private long _remoteEpoch;

    public ServiceModeRouter(LiveProjectionRunner runner)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
    }

    public ServicePhase CurrentPhase
    {
        get { lock (_stateLock) { return _currentPhase; } }
    }

    public bool AutoSwitchEnabled { get; set; } = true;

    public bool RemotePresentationIsBible
    {
        get { lock (_stateLock) { return _remotePresentationIsBible; } }
    }

    public string? RetainedHolyricsSongId
    {
        get { lock (_stateLock) { return _retainedHolyricsSongId; } }
    }

    /// <summary>
    /// Retém o ID real de uma música sincronizada do Holyrics (data.id quando data.type == "song")
    /// vinculado à instância atual carregada no Tracker. Nunca aceita IDs locais/sintéticos.
    /// </summary>
    public void RetainLoadedHolyricsSong(string? realHolyricsSongId, Song loadedSong, bool hasNumberGaps = false)
    {
        ArgumentNullException.ThrowIfNull(loadedSong);
        lock (_stateLock)
        {
            if (string.IsNullOrWhiteSpace(realHolyricsSongId)
                || realHolyricsSongId.StartsWith("holyrics:", StringComparison.OrdinalIgnoreCase))
            {
                _retainedHolyricsSongId = null;
                _retainedSongInstanceId = null;
                _retainedSongHasNumberGaps = false;
                return;
            }

            _retainedHolyricsSongId = realHolyricsSongId.Trim();
            _retainedSongInstanceId = loadedSong.Id;
            _retainedSongHasNumberGaps = hasNumberGaps;
        }
    }

    /// <summary>
    /// Limpa o ID remoto retido quando o usuário carrega uma música local/preset/editor,
    /// garantindo que ShowLyrics nunca reabra uma música diferente da atualmente carregada.
    /// </summary>
    public void ClearRetainedHolyricsSong()
    {
        lock (_stateLock)
        {
            _retainedHolyricsSongId = null;
            _retainedSongInstanceId = null;
            _retainedSongHasNumberGaps = false;
        }
    }

    public double SwitchCooldownSeconds { get; set; } = 4.0;
    public double SingleHitWorshipConfidence { get; set; } = 0.85;
    public int SingleHitMinWords { get; set; } = 5;
    public double ConsecutiveHitWorshipConfidence { get; set; } = 0.74;
    public int ConsecutiveHitMinWords { get; set; } = 4;

    /// <summary>
    /// Captura a época atual antes de iniciar um polling assíncrono do Holyrics para descartar respostas atrasadas.
    /// </summary>
    public long CaptureRemoteSyncEpoch() => Interlocked.Read(ref _remoteEpoch);

    /// <summary>
    /// Reinicia o cooldown de troca de modo dependente do relógio da sessão de áudio.
    /// </summary>
    public void ResetSessionTiming()
    {
        lock (_stateLock)
        {
            _lastSwitchSeconds = -1e9;
            _consecutiveWorshipHits = 0;
            _lastWorshipMatchedSlide = -1;
            _lastWorshipEvidenceSignature = null;
            _lastProcessedFullText = null;
            _recentDeltaWords.Clear();
        }
    }

    /// <summary>
    /// Seleção manual de aba pelo operador (não bloqueia em chamadas HTTP em voo e invalida transições em andamento).
    /// </summary>
    public void SetManualPhase(ServicePhase phase)
    {
        if (phase is not (ServicePhase.Worship or ServicePhase.Sermon))
        {
            return;
        }

        lock (_stateLock)
        {
            _currentPhase = phase;
            _consecutiveWorshipHits = 0;
            _lastWorshipMatchedSlide = -1;
            _recentDeltaWords.Clear();
            _stateVersion++;
            Interlocked.Increment(ref _remoteEpoch);
        }
    }

    /// <summary>
    /// Invalida transições em voo quando o operador ativa/altera a pausa (Kill-Switch).
    /// </summary>
    public void NotifyPauseStateChanged()
    {
        lock (_stateLock)
        {
            _consecutiveWorshipHits = 0;
            _lastWorshipMatchedSlide = -1;
            _stateVersion++;
        }
    }

    public void NotifyRemotePresentationType(string? remoteType) =>
        NotifyRemotePresentation(remoteType, presentationKey: null, capturedEpoch: null);

    /// <summary>
    /// Atualiza o estado conhecido da apresentação remota no Holyrics com proteção contra polling atrasado
    /// e contra repetição do mesmo estado bíblico/musical (edge-triggered).
    /// Retorna true se a fase local foi alterada automaticamente.
    /// </summary>
    public bool NotifyRemotePresentation(string? remoteType, string? presentationKey, long? capturedEpoch = null)
    {
        if (string.IsNullOrWhiteSpace(remoteType))
        {
            return false;
        }

        string normalized = remoteType.Trim().ToUpperInvariant();
        bool isMusic = normalized is "MUSIC" or "SONG" or "LYRICS";
        bool isBible = normalized is "BIBLE" or "VERSE";
        if (!isMusic && !isBible)
        {
            return false;
        }

        lock (_stateLock)
        {
            if (capturedEpoch.HasValue && capturedEpoch.Value != Interlocked.Read(ref _remoteEpoch))
            {
                // Resposta de polling iniciada antes de uma mudança local mais recente — descarta para evitar estado obsoleto.
                return false;
            }

            string? prevType = _lastRemoteType;
            string? prevKey = _lastRemoteKey;
            bool wasRemoteBible = _remotePresentationIsBible;
            bool isDifferentKey = !string.IsNullOrWhiteSpace(presentationKey)
                && !string.Equals(presentationKey, prevKey, StringComparison.Ordinal);

            _lastRemoteType = normalized;
            if (!string.IsNullOrWhiteSpace(presentationKey))
            {
                _lastRemoteKey = presentationKey;
            }

            if (isMusic)
            {
                _remotePresentationIsBible = false;
                bool remoteReopenedMusic = wasRemoteBible || prevType is not ("MUSIC" or "SONG" or "LYRICS") || isDifferentKey;
                if (remoteReopenedMusic)
                {
                    Interlocked.Increment(ref _remoteEpoch);
                }

                if (remoteReopenedMusic && AutoSwitchEnabled && !_runner.IsPaused && _currentPhase != ServicePhase.Worship)
                {
                    _currentPhase = ServicePhase.Worship;
                    _consecutiveWorshipHits = 0;
                    _lastWorshipMatchedSlide = -1;
                    _lastSeenBibleKey = null;
                    _stateVersion++;
                    return true;
                }

                return false;
            }

            // isBible: só alterna para Palavra na borda (quando Holyrics acabou de mudar para Bíblia ou para novo versículo),
            // nunca em polls repetidos do mesmo estado bíblico após o operador ou o canto voltar para Louvor.
            _remotePresentationIsBible = true;
            bool isNewRemoteBibleTransition = !wasRemoteBible || isDifferentKey;
            if (isNewRemoteBibleTransition)
            {
                Interlocked.Increment(ref _remoteEpoch);
            }

            if (isNewRemoteBibleTransition && AutoSwitchEnabled && !_runner.IsPaused && _currentPhase != ServicePhase.Sermon)
            {
                _currentPhase = ServicePhase.Sermon;
                _consecutiveWorshipHits = 0;
                _lastWorshipMatchedSlide = -1;
                _stateVersion++;
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Registra que uma música acabou de ser aberta no Holyrics, sem esperar o próximo polling confirmar.
    /// </summary>
    public void MarkSongOpenedLive(string holyricsSongId)
    {
        lock (_stateLock)
        {
            _remotePresentationIsBible = false;
            _lastRemoteType = "SONG";
            _lastRemoteKey = holyricsSongId;
            _lastSeenBibleKey = null;
            Interlocked.Increment(ref _remoteEpoch);
        }
    }

    public void MarkManualBibleProjectedLive(BibleReference? reference = null)
    {
        lock (_stateLock)
        {
            _remotePresentationIsBible = true;
            _lastRemoteType = "BIBLE";
            if (reference is not null)
            {
                string key = $"{reference.Formatted}|{reference.Version ?? string.Empty}";
                _lastSeenBibleKey = key;
                _lastRemoteKey = key;
            }

            Interlocked.Increment(ref _remoteEpoch);
        }
    }

    /// <summary>
    /// Janela de louvor sem palavras novas. Com um versículo no telão, nenhuma troca de slide da música é enviada.
    /// </summary>
    public Task<AlignmentDecision?> ProcessWorshipSilenceAsync(
        double timestampSeconds,
        WindowTrace? trace = null,
        CancellationToken cancellationToken = default)
    {
        bool remoteIsBible;
        lock (_stateLock)
        {
            remoteIsBible = _remotePresentationIsBible;
        }

        return _runner.OnSilenceTickAsync(timestampSeconds, trace, applyHeldWords: !remoteIsBible, cancellationToken);
    }

    public async Task<ServiceModeRouteResult> ProcessTranscriptAsync(
        string fullText,
        string deltaText,
        double timestampSeconds,
        string bibleVersion,
        CancellationToken cancellationToken = default,
        WindowTrace? trace = null)
    {
        await _routeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ServicePhase phase;
            bool remoteIsBible;
            long version;
            long epoch;
            double lastSwitch;
            string? lastSeenBibleKey;
            string? prevFullText;

            lock (_stateLock)
            {
                phase = _currentPhase;
                remoteIsBible = _remotePresentationIsBible;
                version = _stateVersion;
                epoch = Interlocked.Read(ref _remoteEpoch);
                lastSwitch = _lastSwitchSeconds;
                lastSeenBibleKey = _lastSeenBibleKey;
                prevFullText = _lastProcessedFullText;
            }

            string trimmedDelta = (deltaText ?? string.Empty).Trim();
            string trimmedFull = (fullText ?? string.Empty).Trim();

            // Se `deltaText` vier vazio, só usa `fullText` se ele for realmente diferente do último `fullText` processado;
            // evita reintroduzir texto antigo ou contar repetição idêntica como novo hit independente.
            string primaryDelta;
            if (!string.IsNullOrWhiteSpace(trimmedDelta))
            {
                primaryDelta = trimmedDelta;
            }
            else if (!string.IsNullOrWhiteSpace(trimmedFull)
                && !string.Equals(trimmedFull, prevFullText, StringComparison.OrdinalIgnoreCase))
            {
                primaryDelta = trimmedFull;
            }
            else
            {
                return new ServiceModeRouteResult(phase, ModeChanged: false);
            }

            lock (_stateLock)
            {
                if (!string.IsNullOrWhiteSpace(trimmedFull))
                {
                    _lastProcessedFullText = trimmedFull;
                }
            }

            string evidenceSignature = string.Join(' ', TextNormalizer.Tokenize(primaryDelta));

            // Acumula apenas palavras novas (delta) para detectar louvor mesmo quando dividido em 2 ticks,
            // sem herdar palavras antigas de versículos que ainda estejam no buffer de 4s de `fullText`,
            // e sem duplicar a mesma evidência consecutiva no buffer.
            bool isRepeatedDelta;
            lock (_stateLock)
            {
                isRepeatedDelta = !string.IsNullOrEmpty(evidenceSignature)
                    && string.Equals(evidenceSignature, _lastWorshipEvidenceSignature, StringComparison.Ordinal);
            }

            if (!isRepeatedDelta)
            {
                AppendDeltaWords(primaryDelta);
            }

            string recentDeltaWindow = string.Join(' ', _recentDeltaWords);

            bool canSwitch = lastSwitch <= -1e8
                || timestampSeconds < lastSwitch
                || (timestampSeconds - lastSwitch) >= SwitchCooldownSeconds;

            // 1. Estando em LOUVOR: verifica referência bíblica explícita (livro + capítulo) sem depender de memória antiga.
            //    Também permite preparar contexto de livro quando há abertura explícita ("abra no livro de Romanos"),
            //    alternando para Palavra apenas quando o capítulo/versículo chegar em seguida.
            if (phase == ServicePhase.Worship && AutoSwitchEnabled && !_runner.IsPaused && canSwitch)
            {
                bool hasFreshBookOnlyPrime = _runner.BibleParser.LastBook is not null
                    && _runner.BibleParser.LastChapter is null
                    && _runner.BibleParser.LastContextTimestampSeconds > -1e8
                    && timestampSeconds >= _runner.BibleParser.LastContextTimestampSeconds
                    && (timestampSeconds - _runner.BibleParser.LastContextTimestampSeconds) <= 25.0;

                string? candidateText = SelectFreshBibleCandidate(
                    primaryDelta,
                    fullText,
                    bibleVersion,
                    explicitOnly: !hasFreshBookOnlyPrime,
                    lastSeenBibleKey);
                if (candidateText is not null)
                {
                    BibleProjectionResult bibleRes = await _runner
                        .OnBibleTranscriptAsync(candidateText, timestampSeconds, bibleVersion, autoProject: true, cancellationToken)
                        .ConfigureAwait(false);

                    lock (_stateLock)
                    {
                        if (_stateVersion != version || Interlocked.Read(ref _remoteEpoch) != epoch || _runner.IsPaused)
                        {
                            // Operador pausou, trocou aba manualmente ou chegou observação remota mais recente durante o await.
                            return new ServiceModeRouteResult(
                                TargetPhase: _currentPhase,
                                ModeChanged: false,
                                BibleResult: bibleRes,
                                Note: "Transição automática ignorada devido a pausa, seleção manual ou evento remoto mais recente.");
                        }

                        _currentPhase = ServicePhase.Sermon;
                        _lastSwitchSeconds = timestampSeconds;
                        _consecutiveWorshipHits = 0;
                        _lastWorshipMatchedSlide = -1;
                        _lastWorshipEvidenceSignature = null;
                        _recentDeltaWords.Clear();
                        if (bibleRes.Reference is not null)
                        {
                            _lastSeenBibleKey = $"{bibleRes.Reference.Formatted}|{bibleRes.Reference.Version ?? string.Empty}";
                        }

                        if (bibleRes.Status == BibleProjectionStatus.ProjectedLive)
                        {
                            _remotePresentationIsBible = true;
                            _lastRemoteType = "BIBLE";
                            _lastRemoteKey = _lastSeenBibleKey;
                            Interlocked.Increment(ref _remoteEpoch);
                        }
                    }

                    return new ServiceModeRouteResult(
                        TargetPhase: ServicePhase.Sermon,
                        ModeChanged: true,
                        BibleResult: bibleRes,
                        Note: $"Alternado automaticamente para Palavra ({bibleRes.Reference?.Formatted}).");
                }

                TryPrimeBookContext(primaryDelta, timestampSeconds, bibleVersion);
            }

            // 2. Estando em PALAVRA:
            //    (a) Referência bíblica (explícita ou em partes) tem precedência absoluta sobre comandos de voz.
            //    (b) Se não houve referência nova, avalia comandos vocais contextuais ("próximo versículo", "avança", "volta um versículo")
            //        exclusivamente em `primaryDelta` para evitar disparo em janela sobreposta antiga.
            if (phase == ServicePhase.Sermon)
            {
                string? candidateText = SelectFreshBibleCandidate(primaryDelta, fullText, bibleVersion, explicitOnly: false, lastSeenBibleKey);
                if (candidateText is not null)
                {
                    BibleProjectionResult bibleRes = await _runner
                        .OnBibleTranscriptAsync(candidateText, timestampSeconds, bibleVersion, autoProject: true, cancellationToken)
                        .ConfigureAwait(false);

                    if (bibleRes.Reference is not null)
                    {
                        lock (_stateLock)
                        {
                            if (_stateVersion != version || Interlocked.Read(ref _remoteEpoch) != epoch)
                            {
                                // Evento manual ou observação remota mais recente ocorreu durante o await — preserva ordem real.
                                return new ServiceModeRouteResult(
                                    TargetPhase: _currentPhase,
                                    ModeChanged: false,
                                    BibleResult: bibleRes,
                                    Note: "Estado local/remoto atualizado por evento mais recente durante projeção bíblica.");
                            }

                            _consecutiveWorshipHits = 0;
                            _lastWorshipMatchedSlide = -1;
                            _lastWorshipEvidenceSignature = null;
                            _lastSeenBibleKey = $"{bibleRes.Reference.Formatted}|{bibleRes.Reference.Version ?? string.Empty}";
                            if (bibleRes.Status == BibleProjectionStatus.ProjectedLive)
                            {
                                _remotePresentationIsBible = true;
                                _lastRemoteType = "BIBLE";
                                _lastRemoteKey = _lastSeenBibleKey;
                                Interlocked.Increment(ref _remoteEpoch);
                            }

                            return new ServiceModeRouteResult(
                                TargetPhase: _currentPhase,
                                ModeChanged: false,
                                BibleResult: bibleRes);
                        }
                    }
                }

                // Se houve abertura explícita de livro ("abra no livro de Romanos"), prepara contexto sem navegar
                TryPrimeBookContext(primaryDelta, timestampSeconds, bibleVersion);

                // Avalia comando vocal contextual de navegação sobre `primaryDelta`,
                // validando contra `trimmedFull` para bloquear negações/narrativas divididas entre ticks
                // (ex.: tick 1 "não há" -> tick 2 full="não há próximo versículo", delta="próximo versículo").
                // Também suporta comando concluído no tick atual quando a palavra final ("versículo"/"verso")
                // chega no delta após correção do Whisper (ex.: "volta um vento" -> "volta um versículo").
                string? voiceCommandInput = null;
                if (!isRepeatedDelta)
                {
                    if (BibleVoiceCommandParser.Parse(primaryDelta, trimmedFull) is not null)
                    {
                        voiceCommandInput = primaryDelta;
                    }
                    else
                    {
                        string normDelta = TextNormalizer.Normalize(primaryDelta);
                        if ((normDelta.Contains("versiculo", StringComparison.Ordinal) || normDelta.Contains("verso", StringComparison.Ordinal))
                            && !string.IsNullOrWhiteSpace(trimmedFull)
                            && BibleVoiceCommandParser.Parse(trimmedFull, trimmedFull) is not null)
                        {
                            voiceCommandInput = trimmedFull;
                        }
                    }
                }

                if (voiceCommandInput is not null)
                {
                    BibleProjectionResult navRes = await _runner
                        .OnBibleVoiceCommandAsync(voiceCommandInput, timestampSeconds, bibleVersion, trimmedFull, cancellationToken)
                        .ConfigureAwait(false);

                    if (navRes.Status != BibleProjectionStatus.Ignored)
                    {
                        lock (_stateLock)
                        {
                            if (_stateVersion != version || Interlocked.Read(ref _remoteEpoch) != epoch)
                            {
                                return new ServiceModeRouteResult(
                                    TargetPhase: _currentPhase,
                                    ModeChanged: false,
                                    BibleResult: navRes,
                                    Note: "Estado local/remoto atualizado por evento mais recente durante navegação bíblica.");
                            }

                            _consecutiveWorshipHits = 0;
                            _lastWorshipMatchedSlide = -1;
                            _lastWorshipEvidenceSignature = null;
                            if (navRes.Reference is not null)
                            {
                                _lastSeenBibleKey = $"{navRes.Reference.Formatted}|{navRes.Reference.Version ?? string.Empty}";
                            }

                            if (navRes.Status == BibleProjectionStatus.ProjectedLive)
                            {
                                _remotePresentationIsBible = true;
                                _lastRemoteType = "BIBLE";
                                _lastRemoteKey = _lastSeenBibleKey;
                                Interlocked.Increment(ref _remoteEpoch);
                            }

                            return new ServiceModeRouteResult(
                                TargetPhase: _currentPhase,
                                ModeChanged: false,
                                BibleResult: navRes,
                                Note: navRes.Note);
                        }
                    }
                }

                // Avalia retorno para LOUVOR usando apenas o delta recente (sem resquício bíblico de `fullText`).
                // Compara `primaryDelta` isolado com `recentDeltaWindow` para que falas anteriores não diluam
                // um refrão limpo recém-cantado, mantendo suporte a trechos divididos em 2 ticks.
                if (AutoSwitchEnabled && !_runner.IsPaused && canSwitch && _runner.Tracker is not null)
                {
                    (int matchedIndex, double score, int wordCount) = SelectBestSongMatch(primaryDelta, recentDeltaWindow, _runner.Tracker.Song);
                    bool strongSingleHit = wordCount >= SingleHitMinWords && score >= SingleHitWorshipConfidence;
                    bool qualifyingConsecutive = wordCount >= ConsecutiveHitMinWords && score >= ConsecutiveHitWorshipConfidence;

                    int hits;
                    int targetSlide;
                    lock (_stateLock)
                    {
                        if (_stateVersion != version || Interlocked.Read(ref _remoteEpoch) != epoch || _runner.IsPaused)
                        {
                            return new ServiceModeRouteResult(_currentPhase, ModeChanged: false);
                        }

                        bool isRepeatedEvidence = !string.IsNullOrEmpty(evidenceSignature)
                            && string.Equals(evidenceSignature, _lastWorshipEvidenceSignature, StringComparison.Ordinal);

                        if (qualifyingConsecutive && !isRepeatedEvidence)
                        {
                            _consecutiveWorshipHits++;
                            _lastWorshipMatchedSlide = matchedIndex;
                            _lastWorshipEvidenceSignature = evidenceSignature;
                        }
                        else if (!qualifyingConsecutive)
                        {
                            _consecutiveWorshipHits = 0;
                            _lastWorshipMatchedSlide = -1;
                            _lastWorshipEvidenceSignature = null;
                        }

                        hits = _consecutiveWorshipHits;
                        targetSlide = strongSingleHit ? matchedIndex : _lastWorshipMatchedSlide;
                    }

                    if (strongSingleHit || hits >= 2)
                    {
                        string? reopenSongId = null;
                        bool hasNumberGaps = false;
                        lock (_stateLock)
                        {
                            if (_stateVersion != version || Interlocked.Read(ref _remoteEpoch) != epoch || _runner.IsPaused)
                            {
                                return new ServiceModeRouteResult(_currentPhase, ModeChanged: false);
                            }

                            remoteIsBible = _remotePresentationIsBible;
                            if (!string.IsNullOrWhiteSpace(_retainedHolyricsSongId)
                                && string.Equals(_retainedSongInstanceId, _runner.Tracker.Song.Id, StringComparison.Ordinal))
                            {
                                reopenSongId = _retainedHolyricsSongId;
                                hasNumberGaps = _retainedSongHasNumberGaps;
                            }
                        }

                        if (remoteIsBible)
                        {
                            if (reopenSongId is not null)
                            {
                                // Se houver lacuna em `number`, omite initial_index (envia apenas {"id":...})
                                // para não enviar índice potencialmente ambíguo antes da revisão de mapeamento.
                                int? initialIndex = !hasNumberGaps && targetSlide > 0 ? targetSlide : null;
                                try
                                {
                                    await _runner
                                        .ReopenSongAsync(reopenSongId, initialIndex, cancellationToken)
                                        .ConfigureAwait(false);
                                }
                                catch
                                {
                                    // Em falha de rede/API, limpa o registro de evidência para permitir retry no próximo trecho.
                                    lock (_stateLock)
                                    {
                                        _consecutiveWorshipHits = 0;
                                        _lastWorshipMatchedSlide = -1;
                                        _lastWorshipEvidenceSignature = null;
                                        _recentDeltaWords.Clear();
                                    }

                                    throw;
                                }

                                bool isShadow = _runner.ShadowMode;
                                lock (_stateLock)
                                {
                                    if (_stateVersion != version || Interlocked.Read(ref _remoteEpoch) != epoch || _runner.IsPaused)
                                    {
                                        return new ServiceModeRouteResult(
                                            TargetPhase: _currentPhase,
                                            ModeChanged: false,
                                            Note: "Reabertura ignorada devido a pausa, seleção manual ou evento remoto mais recente.");
                                    }

                                    _currentPhase = ServicePhase.Worship;
                                    _lastSwitchSeconds = timestampSeconds;
                                    _consecutiveWorshipHits = 0;
                                    _lastWorshipMatchedSlide = -1;
                                    _lastWorshipEvidenceSignature = null;
                                    _lastSeenBibleKey = null;

                                    if (!isShadow)
                                    {
                                        _remotePresentationIsBible = false;
                                        _lastRemoteType = "SONG";
                                        _lastRemoteKey = reopenSongId;
                                        Interlocked.Increment(ref _remoteEpoch);
                                    }
                                }

                                _runner.Tracker.ResetWindow();
                                _runner.Tracker.SetCurrentIndex(targetSlide, timestampSeconds);
                                return new ServiceModeRouteResult(
                                    TargetPhase: ServicePhase.Worship,
                                    ModeChanged: true,
                                    WorshipDecision: new AlignmentDecision(
                                        AlignmentAction.Jump,
                                        targetSlide,
                                        targetSlide,
                                        score,
                                        isShadow
                                            ? $"[SHADOW] Reabriria louvor no Holyrics (slide {targetSlide + 1})."
                                            : $"Louvor reaberto no Holyrics via ShowLyrics (slide {targetSlide + 1})."),
                                    RequiresManualSongOpenInHolyrics: false,
                                    ReopenedSongInHolyrics: !isShadow,
                                    ReopenSimulatedInShadow: isShadow,
                                    Note: isShadow
                                        ? $"[SHADOW] Louvor detectado: aba Louvor ativada (reabriria música no Holyrics sem enviar HTTP)."
                                        : $"Louvor detectado: aba Louvor ativada e música reaberta no Holyrics.");
                            }

                            lock (_stateLock)
                            {
                                if (_stateVersion != version || Interlocked.Read(ref _remoteEpoch) != epoch || _runner.IsPaused)
                                {
                                    return new ServiceModeRouteResult(_currentPhase, ModeChanged: false);
                                }

                                _currentPhase = ServicePhase.Worship;
                                _lastSwitchSeconds = timestampSeconds;
                                _consecutiveWorshipHits = 0;
                                _lastWorshipMatchedSlide = -1;
                                _lastWorshipEvidenceSignature = null;
                                _lastSeenBibleKey = null;
                            }

                            _runner.Tracker.ResetWindow();
                            _runner.Tracker.SetCurrentIndex(targetSlide, timestampSeconds);
                            return new ServiceModeRouteResult(
                                TargetPhase: ServicePhase.Worship,
                                ModeChanged: true,
                                WorshipDecision: new AlignmentDecision(
                                    AlignmentAction.Jump,
                                    targetSlide,
                                    targetSlide,
                                    score,
                                    $"Louvor detectado ({score:P0}) — aba Louvor ativada localmente (sem ID real no Holyrics)."),
                                RequiresManualSongOpenInHolyrics: true,
                                Note: "Louvor detectado: aba Louvor ativada no LyricMind, mas esta música não possui ID real sincronizado do Holyrics. Reabra o louvor no Holyrics para retomar o avanço remoto.");
                        }

                        lock (_stateLock)
                        {
                            if (_stateVersion != version || Interlocked.Read(ref _remoteEpoch) != epoch || _runner.IsPaused)
                            {
                                return new ServiceModeRouteResult(_currentPhase, ModeChanged: false);
                            }

                            _currentPhase = ServicePhase.Worship;
                            _lastSwitchSeconds = timestampSeconds;
                            _consecutiveWorshipHits = 0;
                            _lastWorshipMatchedSlide = -1;
                            _lastWorshipEvidenceSignature = null;
                            _lastSeenBibleKey = null;
                        }

                        _runner.ReadingTracker.Reset();
                        _runner.Tracker.ResetWindow();
                        _runner.Tracker.SetCurrentIndex(targetSlide, timestampSeconds);
                        AlignmentDecision? decision = await _runner
                            .OnTranscriptAsync(new TranscriptChunk(primaryDelta, timestampSeconds, Trace: trace), cancellationToken)
                            .ConfigureAwait(false);

                        return new ServiceModeRouteResult(
                            TargetPhase: ServicePhase.Worship,
                            ModeChanged: true,
                            WorshipDecision: decision ?? new AlignmentDecision(
                                AlignmentAction.Hold,
                                targetSlide,
                                targetSlide,
                                score,
                                $"Alternado automaticamente para Louvor (slide {targetSlide + 1})."),
                            Note: $"Alternado automaticamente para Louvor ({_runner.Tracker.Song.Title}).");
                    }
                }

                // Acompanha a leitura falada do versículo ativo (fim da leitura -> F9 oculto + prepara v+1 no backstage;
                // continuação da leitura de v+1 -> F9 visível; comentário/explicação -> mantém F9 oculto).
                if (!_runner.IsPaused && _runner.AutoAdvanceBibleReading && _runner.CurrentBibleReference is not null && !isRepeatedDelta)
                {
                    BibleProjectionResult readingRes = await _runner
                        .OnBibleReadingTranscriptAsync(primaryDelta, trimmedFull, timestampSeconds, bibleVersion, cancellationToken)
                        .ConfigureAwait(false);

                    if (readingRes.Status != BibleProjectionStatus.Ignored)
                    {
                        lock (_stateLock)
                        {
                            if (_stateVersion != version || Interlocked.Read(ref _remoteEpoch) != epoch)
                            {
                                return new ServiceModeRouteResult(
                                    TargetPhase: _currentPhase,
                                    ModeChanged: false,
                                    BibleResult: readingRes,
                                    Note: "Estado local/remoto atualizado por evento mais recente durante avanço automático da leitura.");
                            }

                            _consecutiveWorshipHits = 0;
                            _lastWorshipMatchedSlide = -1;
                            _lastWorshipEvidenceSignature = null;
                            if (readingRes.Reference is not null)
                            {
                                _lastSeenBibleKey = $"{readingRes.Reference.Formatted}|{readingRes.Reference.Version ?? string.Empty}";
                            }

                            if (!_runner.ShadowMode
                                && readingRes.Status is BibleProjectionStatus.ProjectedLive
                                    or BibleProjectionStatus.StagedHiddenNext
                                    or BibleProjectionStatus.RevealedStaged)
                            {
                                _remotePresentationIsBible = true;
                                _lastRemoteType = "BIBLE";
                                _lastRemoteKey = _lastSeenBibleKey;
                                Interlocked.Increment(ref _remoteEpoch);
                            }

                            return new ServiceModeRouteResult(
                                TargetPhase: _currentPhase,
                                ModeChanged: false,
                                BibleResult: readingRes,
                                Note: readingRes.Note);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(readingRes.Note))
                    {
                        return new ServiceModeRouteResult(CurrentPhase, ModeChanged: false, Note: readingRes.Note);
                    }
                }

                return new ServiceModeRouteResult(CurrentPhase, ModeChanged: false);
            }

            // 3. Em LOUVOR normal: acompanha slides com `primaryDelta`
            if (_runner.IsPaused)
            {
                return new ServiceModeRouteResult(CurrentPhase, ModeChanged: false);
            }

            if (remoteIsBible)
            {
                AlignmentDecision? localDecision = _runner.Tracker?.Update(new TranscriptChunk(primaryDelta, timestampSeconds));
                if (localDecision is not null)
                {
                    trace?.MarkDecision(localDecision);
                }

                return new ServiceModeRouteResult(
                    TargetPhase: CurrentPhase,
                    ModeChanged: false,
                    WorshipDecision: localDecision,
                    RequiresManualSongOpenInHolyrics: true,
                    Note: "Aguardando reabertura do louvor no Holyrics (apresentação remota atual é versículo).");
            }

            AlignmentDecision? worshipDecision = await _runner
                .OnTranscriptAsync(new TranscriptChunk(primaryDelta, timestampSeconds, Trace: trace), cancellationToken)
                .ConfigureAwait(false);

            return new ServiceModeRouteResult(
                TargetPhase: CurrentPhase,
                ModeChanged: false,
                WorshipDecision: worshipDecision);
        }
        finally
        {
            _routeGate.Release();
        }
    }

    private void AppendDeltaWords(string deltaText)
    {
        foreach (string token in TextNormalizer.Tokenize(deltaText))
        {
            _recentDeltaWords.Enqueue(token);
            while (_recentDeltaWords.Count > 12)
            {
                _recentDeltaWords.Dequeue();
            }
        }
    }

    /// <summary>
    /// Seleciona se há uma referência bíblica NOVA neste trecho:
    /// 1) Avalia `deltaText` primeiro (cobre "Romanos 6:10" e "versículo 3" via memória).
    /// 2) Só consulta `fullText` quando `deltaText` traz pista bíblica (ex.: "6:10" dividido na borda da janela
    ///    após "Romanos") E a referência resultante de `fullText` não é a mesma já vista anteriormente.
    /// </summary>
    private string? SelectFreshBibleCandidate(
        string deltaText,
        string? fullText,
        string bibleVersion,
        bool explicitOnly,
        string? lastSeenBibleKey)
    {
        if (ProbeBible(deltaText, bibleVersion, explicitOnly) is not null)
        {
            return deltaText;
        }

        if (string.IsNullOrWhiteSpace(fullText)
            || string.Equals(fullText.Trim(), deltaText.Trim(), StringComparison.OrdinalIgnoreCase)
            || !BibleHintTokenRegex().IsMatch(deltaText))
        {
            return null;
        }

        BibleReference? fromFull = ProbeBible(fullText, bibleVersion, explicitOnly);
        if (fromFull is null)
        {
            return null;
        }

        string key = $"{fromFull.Formatted}|{bibleVersion}";
        return string.Equals(key, lastSeenBibleKey, StringComparison.OrdinalIgnoreCase)
            ? null
            : fullText;
    }

    private void TryPrimeBookContext(string text, double timestampSeconds, string bibleVersion)
    {
        BibleReferenceParser probe = new(defaultVersion: bibleVersion);
        BibleReference? parsed = probe.Parse(text, timestampSeconds);
        if (parsed is null && probe.LastBook is not null && probe.LastChapter is null)
        {
            _runner.BibleParser.PrimeBookContext(probe.LastBook, timestampSeconds);
        }
    }

    private BibleReference? ProbeBible(string text, string defaultVersion, bool explicitOnly)
    {
        // Usa cópia sem efeito colateral para decidir roteamento; o parser real do runner só é mutado quando roteado.
        BibleReferenceParser probe = new(defaultVersion: defaultVersion);
        if (!explicitOnly && _runner.BibleParser.LastBook is string book)
        {
            if (_runner.BibleParser.LastChapter is int cap)
            {
                probe.SetContext(book, cap, 0.0);
            }
            else
            {
                probe.PrimeBookContext(book, 0.0);
            }
        }

        BibleReference? parsed = probe.Parse(text, 0.0);
        if (parsed is null)
        {
            return null;
        }

        return explicitOnly && parsed.ResolvedFromContext ? null : parsed;
    }

    private (int SlideIndex, double BestScore, int WordCount) SelectBestSongMatch(
        string primaryDelta,
        string recentDeltaWindow,
        Song song)
    {
        (int SlideIndex, double BestScore, int WordCount) primary = MatchLoadedSong(primaryDelta, song);
        if (string.Equals(primaryDelta.Trim(), recentDeltaWindow.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return primary;
        }

        (int SlideIndex, double BestScore, int WordCount) window = MatchLoadedSong(recentDeltaWindow, song);
        bool primaryStrong = primary.WordCount >= SingleHitMinWords && primary.BestScore >= SingleHitWorshipConfidence;
        bool windowStrong = window.WordCount >= SingleHitMinWords && window.BestScore >= SingleHitWorshipConfidence;

        if (primaryStrong && !windowStrong)
        {
            return primary;
        }

        if (windowStrong && !primaryStrong)
        {
            return window;
        }

        if (primary.BestScore > window.BestScore)
        {
            return primary;
        }

        if (window.BestScore > primary.BestScore)
        {
            return window;
        }

        return primary.WordCount >= window.WordCount ? primary : window;
    }

    private static (int SlideIndex, double BestScore, int WordCount) MatchLoadedSong(string transcript, Song song)
    {
        string[] tokens = TextNormalizer.Tokenize(transcript);
        if (tokens.Length == 0)
        {
            return (0, 0.0, 0);
        }

        string normalizedSample = string.Join(' ', tokens.TakeLast(Math.Min(10, tokens.Length)));
        int bestIdx = 0;
        double bestScore = 0.0;

        foreach (Slide slide in song.Items)
        {
            if (string.IsNullOrWhiteSpace(slide.Text))
            {
                continue;
            }

            double score = TextNormalizer.PartialSimilarity(normalizedSample, slide.Text);
            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = slide.Index;
            }
        }

        return (bestIdx, Math.Round(bestScore, 4), tokens.Length);
    }
}
