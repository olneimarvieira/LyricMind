using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using AgenteMultimidia.Core.Audit;
using AgenteMultimidia.Core.Bible;
using AgenteMultimidia.Core.Discovery;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Core.Orchestration;
using AgenteMultimidia.Infrastructure.Audio;
using AgenteMultimidia.Infrastructure.Bible;
using AgenteMultimidia.Infrastructure.Persistence;
using AgenteMultimidia.Infrastructure.Projection;
using AgenteMultimidia.Infrastructure.Stt;
using Avalonia;
using Avalonia.Styling;
using Avalonia.Threading;

namespace AgenteMultimidia.Desktop.ViewModels;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }

    protected void RaisePropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute())
    {
    }

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => _execute(parameter);
    public void NotifyCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class SlideItemViewModel : ObservableObject
{
    private bool _isCurrent;
    private bool _shadowMode = true;

    public SlideItemViewModel(Slide slide)
    {
        Slide = slide;
    }

    public Slide Slide { get; }
    public string Header => $"{Slide.Index + 1}. {Slide.Section ?? "Slide"}";
    public string Text => Slide.Text;

    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (SetField(ref _isCurrent, value))
            {
                RaisePropertyChanged(nameof(BorderColor));
                RaisePropertyChanged(nameof(BackgroundColor));
                RaisePropertyChanged(nameof(BadgeText));
            }
        }
    }

    public bool ShadowMode
    {
        get => _shadowMode;
        set
        {
            if (SetField(ref _shadowMode, value))
            {
                RaisePropertyChanged(nameof(BorderColor));
                RaisePropertyChanged(nameof(BadgeText));
            }
        }
    }

    public string BorderColor => !IsCurrent ? "#3364748B" : (ShadowMode ? "#D97706" : "#10B981");
    public string BackgroundColor => IsCurrent ? (ShadowMode ? "#1FD97706" : "#1F10B981") : "Transparent";
    public string BadgeText => !IsCurrent ? string.Empty : (ShadowMode ? "SHADOW" : "NO AR");
}

public sealed class AuditTimelineItemViewModel : ObservableObject
{
    private AuditVerdict _verdict;

    public AuditTimelineItemViewModel(
        AuditLogEntry entry,
        AuditVerdict initialVerdict,
        Action<AuditTimelineItemViewModel, AuditVerdict> onEvaluate)
    {
        Entry = entry;
        _verdict = initialVerdict;

        MarkCorrectCommand = new RelayCommand(() => onEvaluate(this, AuditVerdict.Correct));
        MarkIncorrectCommand = new RelayCommand(() => onEvaluate(this, AuditVerdict.Incorrect));
        MarkMissedCommand = new RelayCommand(() => onEvaluate(this, AuditVerdict.Missed));
        ClearVerdictCommand = new RelayCommand(() => onEvaluate(this, AuditVerdict.Unreviewed));
    }

    public AuditLogEntry Entry { get; }
    public string EntryId => Entry.EntryId;

    public string TimestampLabel
    {
        get
        {
            string localTime = Entry.TimestampUtc.ToLocalTime().ToString("HH:mm:ss");
            string offset = Entry.SessionSeconds is double s ? $" (+{s:0.0}s)" : string.Empty;
            string sess = Entry.SessionId.Length >= 4 ? Entry.SessionId[..4] : Entry.SessionId;
            string corr = !string.IsNullOrWhiteSpace(Entry.CorrelationId)
                ? $" · #{(Entry.CorrelationId.Length >= 4 ? Entry.CorrelationId[..4] : Entry.CorrelationId)}"
                : string.Empty;
            return $"{localTime}{offset} · S:{sess}{corr}";
        }
    }

    public string KindBadge => Entry.Kind switch
    {
        AuditEventKind.TranscriptChunk => "WHISPER",
        AuditEventKind.SlideTransition => "SLIDE",
        AuditEventKind.BibleReference => "BÍBLIA",
        AuditEventKind.TextVisibility => "F9",
        AuditEventKind.ModeSwitch => "MODO",
        AuditEventKind.ControlState => "CONTROLE",
        _ => Entry.Kind.ToString().ToUpperInvariant()
    };

    public string KindBadgeColor => Entry.Kind switch
    {
        AuditEventKind.TranscriptChunk => "#38BDF8",
        AuditEventKind.SlideTransition => "#10B981",
        AuditEventKind.BibleReference => "#A78BFA",
        AuditEventKind.TextVisibility => "#F59E0B",
        AuditEventKind.ModeSwitch => "#60A5FA",
        _ => "#94A3B8"
    };

    public string OriginLabel => Entry.Origin switch
    {
        AuditEventOrigin.Automatic => "Auto",
        AuditEventOrigin.Manual => "Manual",
        AuditEventOrigin.RemoteSync => "Remoto",
        _ => "Sistema"
    };

    public string ModeLabel => Entry.ExecutionMode == AuditExecutionMode.Shadow ? "SHADOW" : "AO VIVO";

    public string OutcomeLabel => Entry.Outcome switch
    {
        AuditActionOutcome.Observed => "Observado",
        AuditActionOutcome.SimulatedShadow => "Simulado (SHADOW)",
        AuditActionOutcome.SentUnconfirmed => "Enviado (sem retorno)",
        AuditActionOutcome.Confirmed => "Confirmado",
        AuditActionOutcome.BlockedPaused => "Bloqueado (Pausa)",
        AuditActionOutcome.BlockedGuard => "Bloqueado (Guarda)",
        AuditActionOutcome.Failed => "Falha",
        _ => Entry.Outcome.ToString()
    };

    public string SummaryText => Entry.Kind switch
    {
        AuditEventKind.TranscriptChunk =>
            $"“{(!string.IsNullOrWhiteSpace(Entry.TranscriptDelta) ? Entry.TranscriptDelta : Entry.TranscriptFull ?? string.Empty)}”",
        AuditEventKind.SlideTransition =>
            Entry.FromSlideIndex is int f && Entry.ToSlideIndex is int t
                ? $"Slide {f + 1} → {t + 1} ({Entry.ActionLabel ?? "Slide"}){(string.IsNullOrWhiteSpace(Entry.SongTitle) ? string.Empty : $" · {Entry.SongTitle}")}"
                : $"{Entry.ActionLabel ?? "Slide"}{(string.IsNullOrWhiteSpace(Entry.SongTitle) ? string.Empty : $" · {Entry.SongTitle}")}",
        AuditEventKind.BibleReference =>
            $"{Entry.BibleReference ?? "Sem ref."}{(string.IsNullOrWhiteSpace(Entry.BibleVersion) ? string.Empty : $" ({Entry.BibleVersion})")} · {Entry.ActionLabel ?? "Palavra"}{(string.IsNullOrWhiteSpace(Entry.VoiceCommand) ? string.Empty : $" · “{Entry.VoiceCommand}”")}",
        _ => Entry.ActionLabel ?? Entry.Phase
    };

    public string SimilarityText => Entry.SimilarityScore is double s
        ? $"Sim. algoritmo: {s * 100:0}% (não é taxa de acerto)"
        : string.Empty;

    public bool HasSimilarity => Entry.SimilarityScore is double s && s > 0;
    public string DetailText => Entry.Detail ?? string.Empty;
    public bool HasDetail => !string.IsNullOrWhiteSpace(Entry.Detail);

    public AuditVerdict Verdict
    {
        get => _verdict;
        set
        {
            if (SetField(ref _verdict, value))
            {
                RaisePropertyChanged(nameof(VerdictLabel));
                RaisePropertyChanged(nameof(VerdictColor));
            }
        }
    }

    public string VerdictLabel => Verdict switch
    {
        AuditVerdict.Correct => "✓ Acerto",
        AuditVerdict.Incorrect => "✗ Erro",
        AuditVerdict.Missed => "⊘ Omissão",
        _ => "Não avaliado"
    };

    public string VerdictColor => Verdict switch
    {
        AuditVerdict.Correct => "#10B981",
        AuditVerdict.Incorrect => "#EF4444",
        AuditVerdict.Missed => "#F59E0B",
        _ => "#64748B"
    };

    public ICommand MarkCorrectCommand { get; }
    public ICommand MarkIncorrectCommand { get; }
    public ICommand MarkMissedCommand { get; }
    public ICommand ClearVerdictCommand { get; }
}

public sealed class MainWindowViewModel : ObservableObject
{
    private const string SundaySongTitle = "Cântico de Demonstração (Fictício)";
    private const string SundayLyrics = """
        [Verso 1]
        Ao romper da nova aurora
        Ergue-se a nossa voz em paz
        Cada passo em Teu caminho
        Força e esperança traz

        [Verso 2]
        Mesmo quando o vento sopra
        Firme está o nosso altar
        Tua luz acende o dia
        E nos guia ao caminhar

        [Refrão]
        Toda honra e gratidão
        Cantaremos sem cessar

        [Refrão 2]
        Tua graça nos sustenta
        E renova o nosso lar
        """;

    private const string ExampleSongTitle = "Exemplo de Louvor (offline)";
    private const string ExampleLyrics = """
        [Verso 1]
        Na calma desta manhã
        Ergamos nossa canção
        Com fé e gratidão
        Abrimos o coração

        [Refrão]
        Brilha Tua luz aqui
        Guia os passos até o fim
        Tua graça me sustenta
        E renova o meu viver

        [Verso 2]
        Mesmo em meio à tempestade
        Tua voz traz calmaria
        Meu abrigo é seguro
        És a minha alegria

        [Ponte]
        Para sempre cantarei
        Teu amor celebrarei
        """;

    private const string BiblePrompt =
        "Gênesis, Êxodo, Salmos, Provérbios, Isaías, Jeremias, Mateus, Marcos, Lucas, João, Atos, " +
        "Romanos, Coríntios, Gálatas, Efésios, Filipenses, Colossenses, Timóteo, Hebreus, Tiago, Pedro, Judas, Apocalipse, " +
        "capítulo, versículo, verso, próximo versículo, versículo anterior, volta um versículo, avança, NVI, ARA, ACF.";

    private readonly HttpClient _httpClient = new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(4)
    })
    {
        Timeout = TimeSpan.FromSeconds(5)
    };
    private readonly HolyricsClient _holyrics;
    private readonly LocalJsonBibleTextProvider _bibleTextProvider = new();
    private readonly LocalConsultationBibleProvider _bibleConsultationProvider = new();
    private readonly BiblePreviewService _biblePreviewService;
    private readonly JsonSettingsStore _settingsStore = new();
    private readonly JsonlEventAuditStore _auditStore = new();
    private readonly EventAuditRecorder _auditRecorder;
    private readonly LiveProjectionRunner _runner;
    private readonly ServiceModeRouter _modeRouter;
    private readonly NativeWhisperSession _whisperSession = new();
    private bool _isLoadingSettings;

    private CancellationTokenSource? _simCts;
    private CancellationTokenSource? _audioCts;
    private CancellationTokenSource? _holyricsPollCts;
    private string? _lastSyncedHolyricsSongId;
    private bool _isHolyricsConnected;
    private string _activeRawLyrics = SundayLyrics;
    private string _activeBridgeMode = string.Empty;
    private double _vuPercent;

    private int _selectedTabIndex;
    private bool _shadowMode = true;
    private bool _isPaused;
    private bool _isTextHidden;
    private bool _exactMode = true;
    private bool _autoHideInstrumental = true;
    private int _currentSlideIndex;
    private string _songTitle = string.Empty;
    private string _transcriptLine = "“Aguardando áudio...”";
    private string _decisionLabel = "HOLD";
    private string _decisionReason = "Clique em ● Microfone ou ▶ Replay WAV para testar o Whisper.net ao vivo.";
    private double _confidencePercent;
    private string _connectionStatus = "Não testado";
    private string _engineStatus = "Whisper.net (C# nativo) · pronto";
    private string _latencyText = "—";
    private bool _isEditingLyrics;
    private string _lyricsEditorText = SundayLyrics;
    private string _lyricsEditorTitle = SundaySongTitle;
    private string _selectedPreset = SundaySongTitle;

    // Palavra
    private string _bibleInput = "Isaías 55 diz assim...";
    private string _detectedReferenceText = "Nenhum versículo detectado";
    private string _currentVersePreviewText = "Fale ou analise uma referência (ex.: Romanos 8:28 ou João três dezesseis).";
    private string _nextBibleHint = "Aguardando próxima referência ou versículo seguinte";
    private string _nextVersePreviewText = "O texto do próximo versículo aparecerá aqui quando houver base verificada.";
    private string _biblePreviewSourceText = "Preview fiel: aguardando referência";
    private bool _useConsultationBibleText = true;
    private bool _hasConsultationPreview;
    private string _consultationDisclaimerText = string.Empty;
    private string _consultationCurrentText = string.Empty;
    private string _consultationNextHeader = string.Empty;
    private string _consultationNextText = string.Empty;
    private string _consultationAttributionText = string.Empty;
    private string _bibleContextText = "Memória: vazia";
    private BibleReference? _lastReference;
    private double _bibleClock;

    // Setup
    private string _holyricsUrl = "http://127.0.0.1:8080";
    private string _holyricsToken = string.Empty;
    private string _selectedBibleVersion = "ARA";
    private string _selectedTheme = "Escuro";
    private string _selectedAudioSource = "Padrão do sistema";
    private string _micDeviceFilter = string.Empty;
    private string _selectedSttProvider = "Whisper.net Local (C# · Offline · US$ 0)";
    private string _setupMessage = string.Empty;

    // Auditoria local & Relatório pós-culto (Setup)
    private bool _enableAuditLogging;
    private int _auditLogRetentionDays = 30;
    private string _activeEventName = string.Empty;
    private EventLogSummary? _selectedReportEvent;
    private string _auditReportHeadline = "Nenhum evento selecionado";
    private string _auditAssertivenessSummary = "Assertividade ainda não avaliada (nenhum evento carregado).";
    private string _auditSimilaritySummary = "Similaridade média do algoritmo (não é taxa de acerto): —";
    private string _auditOutcomesSummary = "SHADOW: 0 · Enviado s/ retorno: 0 · Confirmado: 0 · Bloqueado: 0 · Falha: 0";
    private string _auditReportStatusMessage = "Registro local desativado por padrão. Ative acima para gravar eventos neste computador.";

    public MainWindowViewModel()
    {
        _auditRecorder = new EventAuditRecorder(_auditStore);
        _activeEventName = _auditRecorder.ActiveEventName;

        _holyrics = new HolyricsClient(_httpClient, _holyricsUrl, _holyricsToken, shadowMode: true);
        _biblePreviewService = new BiblePreviewService(_bibleTextProvider, _bibleConsultationProvider);
        // Intencionalmente NÃO passa `_bibleConsultationProvider` para `_runner`:
        // texto de consulta nunca substitui a versão projetada nem infere limites de capítulo do Holyrics.
        _runner = new LiveProjectionRunner(_holyrics, bibleTextProvider: _bibleTextProvider);
        _modeRouter = new ServiceModeRouter(_runner);

        HardwareRecommendation hw = HardwareAdvisor.Evaluate();
        HardwareSummary = hw.Summary;

        SelectTabCommand = new RelayCommand(p =>
        {
            if (p is string s && int.TryParse(s, out int idx))
            {
                SelectedTabIndex = idx;
            }
        });
        ToggleShadowCommand = new RelayCommand(() => ShadowMode = !ShadowMode);
        TogglePauseCommand = new RelayCommand(TogglePause);
        ToggleHideTextCommand = new RelayCommand(() => _ = ToggleHideTextAsync());
        PrevSlideCommand = new RelayCommand(() => _ = GoToSlideManualAsync(_currentSlideIndex - 1));
        NextSlideCommand = new RelayCommand(() => _ = GoToSlideManualAsync(_currentSlideIndex + 1));
        ChorusCommand = new RelayCommand(JumpToChorus);
        SelectSlideCommand = new RelayCommand(p =>
        {
            if (p is SlideItemViewModel item)
            {
                _ = GoToSlideManualAsync(item.Slide.Index);
            }
        });

        ToggleMicCommand = new RelayCommand(() => _ = ToggleNativeSessionAsync("mic"));
        ToggleRealServiceCommand = new RelayCommand(() => _ = ToggleNativeSessionAsync("file"));
        RefreshAudioDevicesCommand = new RelayCommand(RefreshAudioDevices);
        SimulateCommand = new RelayCommand(() => _ = RunSimulationAsync());

        OpenLyricsEditorCommand = new RelayCommand(() =>
        {
            LyricsEditorTitle = SongTitle;
            LyricsEditorText = _activeRawLyrics;
            IsEditingLyrics = true;
        });
        CancelLyricsEditorCommand = new RelayCommand(() => IsEditingLyrics = false);
        ApplyLyricsEditorCommand = new RelayCommand(() =>
        {
            string title = string.IsNullOrWhiteSpace(LyricsEditorTitle) ? "Música Personalizada" : LyricsEditorTitle.Trim();
            LoadLyrics(title, LyricsEditorText);
            IsEditingLyrics = false;
            DecisionReason = "Nova letra aplicada. Se o microfone estiver ativo, clique Parar e Escutar novamente para atualizar o prompt.";
        });

        ParseBibleCommand = new RelayCommand(() => _ = ParseBibleInputAsync());
        ProjectBibleCommand = new RelayCommand(() => _ = ProjectLastBibleAsync());
        PrevBibleVerseCommand = new RelayCommand(() => _ = StepBibleVerseAsync(-1));
        NextBibleVerseCommand = new RelayCommand(() => _ = StepBibleVerseAsync(1));
        TestHolyricsCommand = new RelayCommand(() => _ = TestHolyricsAsync());
        SyncHolyricsCommand = new RelayCommand(() => _ = SyncFromHolyricsAsync(showFeedback: true));
        SaveSettingsCommand = new RelayCommand(() => _ = SaveSettingsAsync());
        StartNewEventCommand = new RelayCommand(() => _ = StartNewEventAsync());
        RefreshAuditReportCommand = new RelayCommand(() => _ = RefreshAuditEventsAsync());
        DeleteSelectedEventCommand = new RelayCommand(() => _ = DeleteSelectedEventAsync());

        RefreshAudioDevices();
        LoadLyrics(SundaySongTitle, SundayLyrics);
        _ = LoadSettingsAsync();
    }

    public ObservableCollection<SlideItemViewModel> Slides { get; } = [];
    public ObservableCollection<string> BibleLog { get; } = [];
    public ObservableCollection<string> AudioSources { get; } = [];
    public ObservableCollection<EventLogSummary> SavedEvents { get; } = [];
    public ObservableCollection<AuditTimelineItemViewModel> AuditTimeline { get; } = [];
    public IReadOnlyList<string> SongPresets { get; } = [SundaySongTitle, ExampleSongTitle];
    public IReadOnlyList<string> BibleVersions { get; } = ["ARA", "NVI", "ACF", "NTLH", "NVT"];
    public IReadOnlyList<string> Themes { get; } = ["Escuro", "Claro", "Sistema"];
    public IReadOnlyList<string> SttProviders { get; } =
    [
        "Whisper.net Local (C# · Offline · US$ 0)",
        "Groq (Nuvem Ultra-Rápida)",
        "Deepgram (Nuvem · US$ 200 grátis)"
    ];

    public string HardwareSummary { get; }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            int previous = _selectedTabIndex;
            if (SetField(ref _selectedTabIndex, value))
            {
                if (value == 0)
                {
                    _modeRouter.SetManualPhase(ServicePhase.Worship);
                    if (previous == 1)
                    {
                        _ = _auditRecorder.RecordModeSwitchAsync(
                            null, "Sermon", "Worship", AuditEventOrigin.Manual, ShadowMode, AuditActionOutcome.Observed, detail: "Aba Louvor selecionada manualmente");
                    }
                }
                else if (value == 1)
                {
                    _modeRouter.SetManualPhase(ServicePhase.Sermon);
                    if (previous == 0)
                    {
                        _ = _auditRecorder.RecordModeSwitchAsync(
                            null, "Worship", "Sermon", AuditEventOrigin.Manual, ShadowMode, AuditActionOutcome.Observed, detail: "Aba Palavra selecionada manualmente");
                    }
                }
                else if (value == 2)
                {
                    _ = RefreshAuditEventsAsync();
                }

                RaiseTabPropertiesChanged();
            }
        }
    }

    private void ApplyTabSelectionUiOnly(int index)
    {
        if (SetField(ref _selectedTabIndex, index, nameof(SelectedTabIndex)))
        {
            RaiseTabPropertiesChanged();
        }
    }

    private void RaiseTabPropertiesChanged()
    {
        RaisePropertyChanged(nameof(IsWorshipTab));
        RaisePropertyChanged(nameof(IsSermonTab));
        RaisePropertyChanged(nameof(IsSetupTab));
        RaisePropertyChanged(nameof(WorshipTabBg));
        RaisePropertyChanged(nameof(SermonTabBg));
        RaisePropertyChanged(nameof(SetupTabBg));
        RaisePropertyChanged(nameof(WorshipTabFg));
        RaisePropertyChanged(nameof(SermonTabFg));
        RaisePropertyChanged(nameof(SetupTabFg));
    }

    public bool IsWorshipTab => _selectedTabIndex == 0;
    public bool IsSermonTab => _selectedTabIndex == 1;
    public bool IsSetupTab => _selectedTabIndex == 2;
    public string WorshipTabBg => IsWorshipTab ? "#2563EB" : "Transparent";
    public string SermonTabBg => IsSermonTab ? "#2563EB" : "Transparent";
    public string SetupTabBg => IsSetupTab ? "#2563EB" : "Transparent";
    public string WorshipTabFg => IsWorshipTab ? "#FFFFFF" : "#64748B";
    public string SermonTabFg => IsSermonTab ? "#FFFFFF" : "#64748B";
    public string SetupTabFg => IsSetupTab ? "#FFFFFF" : "#64748B";

    public bool IsTextHidden
    {
        get => _isTextHidden;
        private set
        {
            if (SetField(ref _isTextHidden, value))
            {
                RaisePropertyChanged(nameof(HideTextButtonLabel));
                RaisePropertyChanged(nameof(HideTextButtonBg));
                RaisePropertyChanged(nameof(HideTextButtonBorder));
                RaisePropertyChanged(nameof(StageTextOpacity));
            }
        }
    }

    public string HideTextButtonLabel => IsTextHidden ? "F9 · Mostrar Texto" : "F9 · Ocultar Texto";
    public string HideTextButtonBg => IsTextHidden ? "#2BD97706" : "Transparent";
    public string HideTextButtonBorder => IsTextHidden ? "#D97706" : "#64748B";
    public double StageTextOpacity => IsTextHidden ? 0.16 : 1.0;

    public bool ExactMode
    {
        get => _exactMode;
        set
        {
            if (SetField(ref _exactMode, value))
            {
                _runner.UpdateOptions(new AgenteMultimidia.Core.Alignment.SlideTrackerOptions
                {
                    EnableAnticipation = !value
                });
                DecisionReason = value
                    ? "Modo Exato ativo: avança somente ao concluir a frase/iniciar o próximo slide."
                    : "Modo Antecipação ativo: adianta a troca nas últimas palavras do slide.";
            }
        }
    }

    public bool AutoHideInstrumental
    {
        get => _autoHideInstrumental;
        set
        {
            if (SetField(ref _autoHideInstrumental, value))
            {
                _runner.AutoHideInstrumental = value;
            }
        }
    }

    public bool ShadowMode
    {
        get => _shadowMode;
        set
        {
            if (SetField(ref _shadowMode, value))
            {
                _holyrics.ShadowMode = value;
                foreach (SlideItemViewModel item in Slides)
                {
                    item.ShadowMode = value;
                }

                RaisePropertyChanged(nameof(ShadowButtonText));
                RaisePropertyChanged(nameof(ShadowButtonBg));
                RaisePropertyChanged(nameof(OnAirLabel));
                RaisePropertyChanged(nameof(OnAirBorderColor));
                RaisePropertyChanged(nameof(OnAirLabelColor));

                if (!_isLoadingSettings)
                {
                    _ = _auditRecorder.RecordControlStateAsync(
                        value ? "Mode:SHADOW" : "Mode:LIVE",
                        value,
                        _modeRouter.CurrentPhase.ToString(),
                        value ? "Alternado para SHADOW MODE (simulação)" : "Alternado para AO VIVO");
                }
            }
        }
    }

    public string ShadowButtonText => ShadowMode ? "SHADOW MODE" : "AO VIVO";
    public string OnAirLabel => ShadowMode ? "SIMULADO (SHADOW — NÃO PROJETA)" : "NO AR (HOLYRICS)";
    public string OnAirBorderColor => ShadowMode ? "#D97706" : "#10B981";
    public string OnAirLabelColor => ShadowMode ? "#FBBF24" : "#34D399";

    public bool IsPaused
    {
        get => _isPaused;
        private set
        {
            if (SetField(ref _isPaused, value))
            {
                RaisePropertyChanged(nameof(PauseButtonText));
                RaisePropertyChanged(nameof(PauseButtonBg));
                RaisePropertyChanged(nameof(PauseButtonBorder));
            }
        }
    }

    public string PauseButtonText => IsPaused ? "IA PAUSADA · Retomar" : "PAUSAR IA";
    public string PauseButtonBg => IsPaused ? "#2EEF4444" : "Transparent";
    public string PauseButtonBorder => IsPaused ? "#EF4444" : "#64748B";
    public string ShadowButtonBg => ShadowMode ? "#26D97706" : "#2410B981";

    public bool IsMicActive => _activeBridgeMode == "mic";
    public bool IsRealServiceActive => _activeBridgeMode == "file";
    public string MicButtonText => IsMicActive ? "■ Parar Microfone" : "● Microfone";
    public string RealServiceButtonText => IsRealServiceActive ? "■ Parar Replay" : "▶ Replay WAV";
    public string MicButtonBg => IsMicActive ? "#2BEF4444" : "#1F3B82F6";
    public string RealServiceButtonBg => IsRealServiceActive ? "#2BEF4444" : "#1F10B981";
    public string MicButtonBorder => IsMicActive ? "#EF4444" : "#3B82F6";
    public string RealServiceButtonBorder => IsRealServiceActive ? "#EF4444" : "#10B981";

    public string SongTitle { get => _songTitle; private set => SetField(ref _songTitle, value); }
    public string CurrentSlideText => Slides.Count > 0 ? Slides[_currentSlideIndex].Text : string.Empty;
    public string CurrentSlideMeta => Slides.Count > 0 ? Slides[_currentSlideIndex].Header : string.Empty;
    public string NextSlideText => Slides.Count > 0 ? Slides[(_currentSlideIndex + 1) % Slides.Count].Text : string.Empty;
    public string NextSlideMeta => Slides.Count > 0 ? Slides[(_currentSlideIndex + 1) % Slides.Count].Header : string.Empty;

    public string TranscriptLine { get => _transcriptLine; private set => SetField(ref _transcriptLine, value); }
    public string DecisionLabel { get => _decisionLabel; private set => SetField(ref _decisionLabel, value); }
    public string DecisionReason { get => _decisionReason; private set => SetField(ref _decisionReason, value); }
    public double ConfidencePercent { get => _confidencePercent; private set => SetField(ref _confidencePercent, value); }
    public string ConnectionStatus { get => _connectionStatus; private set => SetField(ref _connectionStatus, value); }
    public string EngineStatus { get => _engineStatus; private set => SetField(ref _engineStatus, value); }
    public string LatencyText { get => _latencyText; private set => SetField(ref _latencyText, value); }
    public double VuPercent { get => _vuPercent; private set => SetField(ref _vuPercent, value); }

    public bool IsEditingLyrics { get => _isEditingLyrics; set => SetField(ref _isEditingLyrics, value); }
    public string LyricsEditorText { get => _lyricsEditorText; set => SetField(ref _lyricsEditorText, value); }
    public string LyricsEditorTitle { get => _lyricsEditorTitle; set => SetField(ref _lyricsEditorTitle, value); }

    public string SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (SetField(ref _selectedPreset, value))
            {
                if (value == SundaySongTitle)
                {
                    LoadLyrics(SundaySongTitle, SundayLyrics);
                }
                else if (value == ExampleSongTitle)
                {
                    LoadLyrics(ExampleSongTitle, ExampleLyrics);
        _runner.ResetSessionTiming();
        _modeRouter.ResetSessionTiming();
                }
            }
        }
    }

    public string BibleInput { get => _bibleInput; set => SetField(ref _bibleInput, value); }
    public string DetectedReferenceText { get => _detectedReferenceText; private set => SetField(ref _detectedReferenceText, value); }
    public string CurrentVersePreviewText { get => _currentVersePreviewText; private set => SetField(ref _currentVersePreviewText, value); }
    public string NextBibleHint { get => _nextBibleHint; private set => SetField(ref _nextBibleHint, value); }
    public string NextVersePreviewText { get => _nextVersePreviewText; private set => SetField(ref _nextVersePreviewText, value); }
    public string BiblePreviewSourceText { get => _biblePreviewSourceText; private set => SetField(ref _biblePreviewSourceText, value); }
    public bool HasConsultationPreview { get => _hasConsultationPreview; private set => SetField(ref _hasConsultationPreview, value); }
    public string ConsultationDisclaimerText { get => _consultationDisclaimerText; private set => SetField(ref _consultationDisclaimerText, value); }
    public string ConsultationCurrentText { get => _consultationCurrentText; private set => SetField(ref _consultationCurrentText, value); }
    public string ConsultationNextHeader { get => _consultationNextHeader; private set => SetField(ref _consultationNextHeader, value); }
    public string ConsultationNextText { get => _consultationNextText; private set => SetField(ref _consultationNextText, value); }
    public string ConsultationAttributionText { get => _consultationAttributionText; private set => SetField(ref _consultationAttributionText, value); }
    public bool UseConsultationBibleText
    {
        get => _useConsultationBibleText;
        set
        {
            if (SetField(ref _useConsultationBibleText, value) && _lastReference is not null)
            {
                _ = RefreshBiblePreviewAsync(_lastReference);
            }
        }
    }
    public string BibleContextText { get => _bibleContextText; private set => SetField(ref _bibleContextText, value); }

    public string HolyricsUrl { get => _holyricsUrl; set => SetField(ref _holyricsUrl, value ?? string.Empty); }
    public string HolyricsToken { get => _holyricsToken; set => SetField(ref _holyricsToken, value ?? string.Empty); }
    public string SelectedBibleVersion
    {
        get => _selectedBibleVersion;
        set
        {
            if (SetField(ref _selectedBibleVersion, value) && !string.IsNullOrWhiteSpace(value))
            {
                _runner.SetCurrentBibleVersion(value);
                if (_lastReference is not null)
                {
                    _lastReference = _lastReference with { Version = value };
                    UpdateBibleReferenceHeaders(_lastReference);
                    _ = RefreshBiblePreviewAsync(_lastReference);
                }
            }
        }
    }
    public string SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            if (SetField(ref _selectedTheme, value))
            {
                ApplyTheme(value);
            }
        }
    }
    public string SelectedAudioSource { get => _selectedAudioSource; set => SetField(ref _selectedAudioSource, value); }
    public string MicDeviceFilter { get => _micDeviceFilter; set => SetField(ref _micDeviceFilter, value); }
    public string SelectedSttProvider { get => _selectedSttProvider; set => SetField(ref _selectedSttProvider, value); }
    public string SetupMessage { get => _setupMessage; private set => SetField(ref _setupMessage, value); }

    public bool EnableAuditLogging
    {
        get => _enableAuditLogging;
        set
        {
            if (SetField(ref _enableAuditLogging, value))
            {
                _auditRecorder.IsEnabled = value;
                AuditReportStatusMessage = value
                    ? $"Registro local ativo para “{ActiveEventName}” (somente texto/eventos, sem áudio ou tokens)."
                    : "Registro local desativado. Os eventos já salvos continuam consultáveis abaixo.";
                if (!_isLoadingSettings)
                {
                    _ = PersistAuditSettingsOnlyAsync();
                }
            }
        }
    }

    public int AuditLogRetentionDays
    {
        get => _auditLogRetentionDays;
        set
        {
            int clamped = Math.Clamp(value, 1, 365);
            if (SetField(ref _auditLogRetentionDays, clamped))
            {
                RaisePropertyChanged(nameof(AuditLogRetentionDaysValue));
            }
        }
    }

    public decimal? AuditLogRetentionDaysValue
    {
        get => _auditLogRetentionDays;
        set
        {
            if (value is decimal d)
            {
                AuditLogRetentionDays = (int)Math.Round(d);
            }
        }
    }

    public string ActiveEventName
    {
        get => _activeEventName;
        set
        {
            string clean = value ?? string.Empty;
            if (SetField(ref _activeEventName, clean) && !_isLoadingSettings)
            {
                _auditRecorder.ConfigureEvent(_auditRecorder.ActiveEventId, clean);
            }
        }
    }

    public string AuditStoragePath => _auditStore.StorageDirectory;
    public string ActiveEventIdBadge => $"ID: {_auditRecorder.ActiveEventId}";

    public EventLogSummary? SelectedReportEvent
    {
        get => _selectedReportEvent;
        set
        {
            if (SetField(ref _selectedReportEvent, value))
            {
                _ = LoadSelectedAuditReportAsync();
            }
        }
    }

    public string AuditReportHeadline { get => _auditReportHeadline; private set => SetField(ref _auditReportHeadline, value); }
    public string AuditAssertivenessSummary { get => _auditAssertivenessSummary; private set => SetField(ref _auditAssertivenessSummary, value); }
    public string AuditSimilaritySummary { get => _auditSimilaritySummary; private set => SetField(ref _auditSimilaritySummary, value); }
    public string AuditOutcomesSummary { get => _auditOutcomesSummary; private set => SetField(ref _auditOutcomesSummary, value); }
    public string AuditReportStatusMessage { get => _auditReportStatusMessage; private set => SetField(ref _auditReportStatusMessage, value); }

    public ICommand SelectTabCommand { get; }
    public ICommand ToggleShadowCommand { get; }
    public ICommand TogglePauseCommand { get; }
    public ICommand ToggleHideTextCommand { get; }
    public ICommand PrevSlideCommand { get; }
    public ICommand NextSlideCommand { get; }
    public ICommand ChorusCommand { get; }
    public ICommand SelectSlideCommand { get; }
    public ICommand ToggleMicCommand { get; }
    public ICommand ToggleRealServiceCommand { get; }
    public ICommand RefreshAudioDevicesCommand { get; }
    public ICommand SimulateCommand { get; }
    public ICommand OpenLyricsEditorCommand { get; }
    public ICommand CancelLyricsEditorCommand { get; }
    public ICommand ApplyLyricsEditorCommand { get; }
    public ICommand ParseBibleCommand { get; }
    public ICommand ProjectBibleCommand { get; }
    public ICommand PrevBibleVerseCommand { get; }
    public ICommand NextBibleVerseCommand { get; }
    public ICommand TestHolyricsCommand { get; }
    public ICommand SyncHolyricsCommand { get; }
    public ICommand SaveSettingsCommand { get; }
    public ICommand StartNewEventCommand { get; }
    public ICommand RefreshAuditReportCommand { get; }
    public ICommand DeleteSelectedEventCommand { get; }

    public void Shutdown()
    {
        StopAudioSession();
        StopHolyricsPolling();
        _simCts?.Cancel();
        _simCts?.Dispose();
        _biblePreviewService.Dispose();
        _ = _whisperSession.DisposeAsync();
        _httpClient.Dispose();
    }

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

    private void LoadLyrics(string title, string rawLyrics)
    {
        IReadOnlyList<Slide> formatted = LyricsFormatter.Format(rawLyrics);
        if (formatted.Count == 0)
        {
            return;
        }

        _activeRawLyrics = rawLyrics;
        Song song = new(Guid.NewGuid().ToString("N")[..8], title, "", formatted);
        _runner.LoadSong(song);
        _modeRouter.ClearRetainedHolyricsSong();

        SongTitle = song.Title;
        Slides.Clear();
        foreach (Slide s in song.Items)
        {
            Slides.Add(new SlideItemViewModel(s) { ShadowMode = ShadowMode });
        }

        UpdateCurrentSlide(0);
    }

    private void UpdateCurrentSlide(int index)
    {
        if (Slides.Count == 0)
        {
            return;
        }

        _currentSlideIndex = Math.Clamp(index, 0, Slides.Count - 1);
        for (int i = 0; i < Slides.Count; i++)
        {
            Slides[i].IsCurrent = i == _currentSlideIndex;
        }

        RaisePropertyChanged(nameof(CurrentSlideText));
        RaisePropertyChanged(nameof(CurrentSlideMeta));
        RaisePropertyChanged(nameof(NextSlideText));
        RaisePropertyChanged(nameof(NextSlideMeta));
    }

    private void SetBridgeMode(string mode)
    {
        _activeBridgeMode = mode;
        RaisePropertyChanged(nameof(IsMicActive));
        RaisePropertyChanged(nameof(IsRealServiceActive));
        RaisePropertyChanged(nameof(MicButtonText));
        RaisePropertyChanged(nameof(RealServiceButtonText));
        RaisePropertyChanged(nameof(MicButtonBg));
        RaisePropertyChanged(nameof(RealServiceButtonBg));
        RaisePropertyChanged(nameof(MicButtonBorder));
        RaisePropertyChanged(nameof(RealServiceButtonBorder));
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
            SetBridgeMode(string.Empty);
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

        if (mode == "file")
        {
            LoadLyrics(SundaySongTitle, SundayLyrics);
        }

        _runner.ResetSessionTiming();
        _modeRouter.ResetSessionTiming();
        _auditRecorder.StartNewSession();
        _ = _auditRecorder.RecordControlStateAsync(
            $"SessionStart:{mode}",
            ShadowMode,
            _modeRouter.CurrentPhase.ToString(),
            mode == "file" ? "Sessão Replay WAV iniciada" : "Sessão Microfone iniciada");

        CancellationTokenSource cts = new();
        _audioCts = cts;
        CancellationToken ct = cts.Token;
        SetBridgeMode(mode);

        EngineStatus = "Iniciando Whisper.net nativo...";
        DecisionLabel = "WAIT";
        DecisionReason = "Preparando motor C# nativo (Metal/CPU)...";
        TranscriptLine = "“Preparando áudio...”";

        string? preferredDevice = !string.IsNullOrWhiteSpace(MicDeviceFilter)
            ? MicDeviceFilter.Trim()
            : SelectedAudioSource;

        await Task.Run(async () =>
        {
            try
            {
                if (mode == "file")
                {
                    string? envWav = Environment.GetEnvironmentVariable("LYRICMIND_SAMPLE_WAV");
                    string? wavPath = !string.IsNullOrWhiteSpace(envWav) && File.Exists(envWav)
                        ? envWav
                        : NativeWhisperSession.ResolveProjectFile(
                            string.IsNullOrWhiteSpace(envWav) ? "data/audio/sample.wav" : envWav);
                    if (wavPath is null)
                    {
                        Dispatcher.UIThread.Post(() => HandleNativeEvent(
                            new NativeWhisperEvent("error", "Nenhum WAV configurado. Defina LYRICMIND_SAMPLE_WAV ou salve um WAV 16 kHz mono em data/audio/sample.wav."),
                            cts));
                        return;
                    }

                    double startSec = double.TryParse(
                        Environment.GetEnvironmentVariable("LYRICMIND_SAMPLE_START_SEC"),
                        System.Globalization.CultureInfo.InvariantCulture,
                        out double parsedStart) ? parsedStart : 0.0;
                    double durationSec = double.TryParse(
                        Environment.GetEnvironmentVariable("LYRICMIND_SAMPLE_DURATION_SEC"),
                        System.Globalization.CultureInfo.InvariantCulture,
                        out double parsedDur) ? parsedDur : 0.0;

                    await _whisperSession.RunWavFileAsync(
                        wavPath,
                        startSeconds: startSec,
                        durationSeconds: durationSec,
                        promptText: _activeRawLyrics,
                        onEvent: ev => Dispatcher.UIThread.Post(() => _ = HandleNativeEventAsync(ev, cts)),
                        cancellationToken: ct).ConfigureAwait(false);
                }
                else
                {
                    await _whisperSession.RunMicrophoneAsync(
                        preferredDeviceName: preferredDevice,
                        promptProvider: BuildAdaptivePrompt,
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
                    new NativeWhisperEvent("error", $"Falha no áudio/Whisper.net: {ex.Message}"),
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
                    TranscriptLine = IsSermonTab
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
                break;
            case "done":
                EngineStatus = "Reprodução concluída";
                DecisionLabel = "DONE";
                break;
            case "silence":
                if (IsWorshipTab && !IsPaused)
                {
                    try
                    {
                        bool wasHidden = _runner.IsTextHidden;
                        await _runner.OnSilenceTickAsync(ev.TimestampSeconds);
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
                        string safe = HolyricsClient.SanitizeMessage(ex.Message);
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

                string correlationId = EventAuditRecorder.NewCorrelationId();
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
                        SelectedBibleVersion);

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

                        if (IsWorshipTab || IsSermonTab)
                        {
                            int targetTab = route.TargetPhase == ServicePhase.Sermon ? 1 : 0;
                            if (_selectedTabIndex != targetTab)
                            {
                                ApplyTabSelectionUiOnly(targetTab);
                            }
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

                    if (route.WorshipDecision is not null)
                    {
                        DecisionLabel = route.RequiresManualSongOpenInHolyrics
                            ? "LOUVOR (LOCAL)"
                            : route.WorshipDecision.Action.ToString().ToUpperInvariant();
                        ConfidencePercent = Math.Round(route.WorshipDecision.Confidence * 100, 0);
                        DecisionReason = route.Note ?? route.WorshipDecision.Reason;
                        IsTextHidden = _runner.IsTextHidden;
                        if (route.WorshipDecision.Action != AlignmentAction.Hold || route.ModeChanged)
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
                    }
                }
                catch (HttpRequestException ex)
                {
                    string safe = HolyricsClient.SanitizeMessage(ex.Message);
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
                        if (IsWorshipTab)
                        {
                            ApplyTabSelectionUiOnly(1);
                        }

                        BibleLog.Insert(0, $"Erro Holyrics (Palavra): {safe}");
                    }
                    else
                    {
                        DecisionReason = $"Erro HTTP Holyrics: {safe}";
                    }
                }

                break;
        }
    }

    private void TogglePause()
    {
        if (IsPaused)
        {
            _runner.Resume(_currentSlideIndex);
            IsPaused = false;
            _modeRouter.NotifyPauseStateChanged();
            DecisionLabel = "HOLD";
            DecisionReason = "Automação retomada com janela limpa.";
            _ = _auditRecorder.RecordControlStateAsync("Pause:Off", ShadowMode, _modeRouter.CurrentPhase.ToString(), "Automação retomada");
        }
        else
        {
            _simCts?.Cancel();
            _runner.Pause();
            IsPaused = true;
            _modeRouter.NotifyPauseStateChanged();
            DecisionLabel = "PAUSED";
            ConfidencePercent = 0;
            DecisionReason = "Kill-switch ativo: nenhum comando é enviado ao Holyrics.";
            _ = _auditRecorder.RecordControlStateAsync("Pause:On", ShadowMode, _modeRouter.CurrentPhase.ToString(), "Kill-switch ativado");
        }
    }

    private async Task ToggleHideTextAsync()
    {
        bool next = !IsTextHidden;
        try
        {
            await _runner.SetTextHiddenAsync(next);
            IsTextHidden = _runner.IsTextHidden;
            DecisionLabel = IsTextHidden ? "F9 OCULTO" : "VISÍVEL";
            DecisionReason = IsTextHidden
                ? "Texto ocultado manualmente (F9) sem sair do slide atual."
                : "Texto reexibido (F9).";
            _ = _auditRecorder.RecordF9Async(IsTextHidden, ShadowMode, AuditEventOrigin.Manual, succeeded: true, detail: DecisionReason);
        }
        catch (HttpRequestException ex)
        {
            string safe = HolyricsClient.SanitizeMessage(ex.Message);
            IsTextHidden = _runner.IsTextHidden;
            DecisionLabel = "ERRO";
            DecisionReason = $"Erro HTTP Holyrics (F9): {safe}";
            _ = _auditRecorder.RecordF9Async(next, ShadowMode, AuditEventOrigin.Manual, succeeded: false, detail: safe);
        }
    }

    private async Task GoToSlideManualAsync(int index)
    {
        if (Slides.Count == 0)
        {
            return;
        }

        int previous = _currentSlideIndex;
        int clamped = Math.Clamp(index, 0, Slides.Count - 1);
        try
        {
            await _runner.SyncManualSlideAsync(clamped);
            UpdateCurrentSlide(clamped);
            IsTextHidden = _runner.IsTextHidden;
            DecisionLabel = "MANUAL";
            ConfidencePercent = 100;
            DecisionReason = $"Slide {clamped + 1} selecionado manualmente.";
            _ = _auditRecorder.RecordManualSlideAsync(SongTitle, previous, clamped, ShadowMode, succeeded: true, detail: DecisionReason);
        }
        catch (HttpRequestException ex)
        {
            string safe = HolyricsClient.SanitizeMessage(ex.Message);
            if (_runner.Tracker is not null)
            {
                UpdateCurrentSlide(_runner.Tracker.CurrentIndex);
            }

            IsTextHidden = _runner.IsTextHidden;
            DecisionLabel = "ERRO";
            DecisionReason = $"Erro ao enviar ao Holyrics: {safe}";
            _ = _auditRecorder.RecordManualSlideAsync(SongTitle, previous, clamped, ShadowMode, succeeded: false, detail: safe);
        }
    }

    private void JumpToChorus()
    {
        SlideItemViewModel? chorus = Slides.FirstOrDefault(s => s.Slide.IsChorusLike);
        if (chorus is not null)
        {
            _ = GoToSlideManualAsync(chorus.Slide.Index);
        }
    }

    private async Task RunSimulationAsync()
    {
        StopAudioSession();
        if (IsPaused)
        {
            TogglePause();
        }

        _simCts?.Cancel();
        _simCts = new CancellationTokenSource();
        CancellationToken ct = _simCts.Token;

        LoadLyrics(ExampleSongTitle, ExampleLyrics);
        _runner.ResetSessionTiming();
        _modeRouter.ResetSessionTiming();
        (double Ts, string Text)[] steps =
        [
            (0.0, "na calma desta manha ergamos nossa cancao"),
            (2.5, "com fe e gratidao abrimos o coracao"),
            (5.0, "brilha tua luz aqui guia os passos"),
            (7.5, "tua graca me sustenta e renova o meu viver"),
            (10.0, "igreja levanta as maos vamos adorar agora"),
            (12.5, "brilha tua luz aqui guia os passos ate o fim")
        ];

        try
        {
            foreach ((double ts, string text) in steps)
            {
                ct.ThrowIfCancellationRequested();
                TranscriptLine = $"“{text}”";
                AlignmentDecision? decision = await _runner.OnTranscriptAsync(new TranscriptChunk(text, ts), ct);
                if (decision is not null)
                {
                    DecisionLabel = decision.Action.ToString().ToUpperInvariant();
                    ConfidencePercent = Math.Round(decision.Confidence * 100, 0);
                    DecisionReason = decision.Reason;
                    UpdateCurrentSlide(decision.TargetIndex);
                }

                await Task.Delay(1400, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelado.
        }
        catch (HttpRequestException ex)
        {
            DecisionReason = $"Erro HTTP Holyrics: {ex.Message}";
        }
    }

    private string BuildAdaptivePrompt()
    {
        // Combina termos do modo ativo com termos-chave do modo secundário para o Whisper reconhecer
        // tanto referências bíblicas quanto a letra carregada independentemente da aba selecionada.
        return IsSermonTab
            ? $"{BiblePrompt} {_activeRawLyrics}"
            : $"{_activeRawLyrics} {BiblePrompt}";
    }

    private Task ParseBibleInputAsync()
    {
        _bibleClock += 10.0;
        return ProcessBibleTextAsync(BibleInput, _bibleClock, autoProject: false);
    }

    private async Task ProcessBibleTextAsync(string text, double timestampSeconds, bool autoProject)
    {
        try
        {
            BibleProjectionResult result = await _runner.OnBibleTranscriptAsync(
                text,
                timestampSeconds,
                SelectedBibleVersion,
                autoProject);

            ApplyBibleResultToUi(result, text);
        }
        catch (HttpRequestException ex)
        {
            BibleLog.Insert(0, $"Erro Holyrics (Palavra): {HolyricsClient.SanitizeMessage(ex.Message)}");
        }
    }

    private void ApplyBibleResultToUi(BibleProjectionResult result, string rawText)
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
                BibleLog.Insert(0, result.Note);
            }

            return;
        }

        if (result.Reference is null)
        {
            if (result.ContextBook is not null && result.ContextChapter is null)
            {
                BibleLog.Insert(0, $"Livro em memória: {result.ContextBook} — aguardando capítulo/versículo.");
            }
            else
            {
                BibleLog.Insert(0, $"Ignorado: “{rawText}”");
            }

            return;
        }

        _lastReference = result.Reference;
        UpdateBibleReferenceHeaders(_lastReference);
        _ = RefreshBiblePreviewAsync(_lastReference);

        string implicitSuffix = _lastReference.IsImplicitVerseOne ? " (capítulo sem versículo → v.1)" : string.Empty;
        string navPrefix = result.NavigationCommand is not null ? $"[{result.NavigationCommand.MatchedPhrase}] " : string.Empty;

        switch (result.Status)
        {
            case BibleProjectionStatus.ProjectedLive:
                BibleLog.Insert(0, $"{navPrefix}Projetado automaticamente no Holyrics: {DetectedReferenceText}{implicitSuffix}");
                break;
            case BibleProjectionStatus.SimulatedShadow:
                BibleLog.Insert(0, $"{navPrefix}[SHADOW] Projetaria automaticamente: {DetectedReferenceText}{implicitSuffix}");
                break;
            case BibleProjectionStatus.DetectedPaused:
                BibleLog.Insert(0, $"{navPrefix}Detectado (IA pausada — não projetado): {DetectedReferenceText}");
                break;
            case BibleProjectionStatus.DuplicateSuppressed:
                break;
            default:
                BibleLog.Insert(0, $"{navPrefix}Detectado: {DetectedReferenceText}{implicitSuffix}");
                break;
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
                    BibleLog.Insert(0, res.Note);
                }

                return;
            }

            if (res.Reference is not null)
            {
                _lastReference = res.Reference;
                UpdateBibleReferenceHeaders(res.Reference);
                _ = RefreshBiblePreviewAsync(res.Reference);
                if (!ShadowMode && res.Status == BibleProjectionStatus.ProjectedLive)
                {
                    _modeRouter.MarkManualBibleProjectedLive(res.Reference);
                }

                BibleLog.Insert(0, ShadowMode
                    ? $"[SHADOW] Projetaria {res.Reference.Formatted} · {res.Reference.Version}"
                    : $"Projetado no Holyrics: {res.Reference.Formatted} · {res.Reference.Version}");
            }
        }
        catch (HttpRequestException ex)
        {
            string safe = HolyricsClient.SanitizeMessage(ex.Message);
            BibleLog.Insert(0, $"Erro Holyrics: {safe}");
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

    private static void ApplyTheme(string themeName)
    {
        if (Application.Current is null)
        {
            return;
        }

        Application.Current.RequestedThemeVariant = themeName switch
        {
            "Claro" => ThemeVariant.Light,
            "Sistema" => ThemeVariant.Default,
            _ => ThemeVariant.Dark
        };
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
            _runner.RecordManualBibleProjection(target);
            if (!ShadowMode)
            {
                _modeRouter.MarkManualBibleProjectedLive(target);
            }

            BibleLog.Insert(0, ShadowMode
                ? $"[SHADOW] Projetaria {target.Formatted} · {target.Version}"
                : $"Projetado no Holyrics: {target.Formatted} · {target.Version}");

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
            string safe = HolyricsClient.SanitizeMessage(ex.Message);
            BibleLog.Insert(0, $"Erro Holyrics: {safe}");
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

    private async Task TestHolyricsAsync()
    {
        ConnectionStatus = "Testando...";
        SetupMessage = "Testando conexão com o Holyrics API Server...";
        try
        {
            _holyrics.Configure(HolyricsUrl, HolyricsToken);
            HolyricsConnectionResult result = await _holyrics.TestConnectionDetailedAsync();
            _isHolyricsConnected = result.Success;
            ConnectionStatus = result.Success
                ? "Conectado ✓"
                : result.StatusCode is int code ? $"Falha (HTTP {code})" : "Falha na conexão";

            if (result.Success)
            {
                SetupMessage = $"{result.Summary} Sincronização automática ativada.";
                StartHolyricsPolling();
                await SyncFromHolyricsAsync(showFeedback: false);
            }
            else
            {
                StopHolyricsPolling();
                SetupMessage = string.IsNullOrWhiteSpace(result.DiagnosticDetail)
                    ? result.Summary
                    : $"{result.Summary} {result.DiagnosticDetail}";
            }
        }
        catch (Exception ex)
        {
            _isHolyricsConnected = false;
            StopHolyricsPolling();
            ConnectionStatus = "Falha na conexão";
            SetupMessage = $"Erro inesperado ao testar conexão: {HolyricsClient.SanitizeMessage(ex.Message)}";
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
                    await Task.Delay(TimeSpan.FromSeconds(3), cts.Token).ConfigureAwait(false);
                    if (_isHolyricsConnected)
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
        _holyrics.Configure(HolyricsUrl, HolyricsToken);
        try
        {
            long pollEpoch = _modeRouter.CaptureRemoteSyncEpoch();
            HolyricsPresentationInfo? info = await _holyrics.GetCurrentPresentationAsync(includeSlides: true).ConfigureAwait(false);
            if (info is null)
            {
                if (showFeedback)
                {
                    Dispatcher.UIThread.Post(() =>
                        DecisionReason = "Holyrics respondeu, mas nenhuma apresentação está aberta no momento.");
                }

                return;
            }

            // Se o Holyrics estiver exibindo Bíblia, notifica o roteador com epoch (edge-triggered, não desfaz Louvor repetidamente)
            if (string.Equals(info.Type, "BIBLE", StringComparison.OrdinalIgnoreCase)
                || string.Equals(info.Type, "VERSE", StringComparison.OrdinalIgnoreCase))
            {
                string bibleRemoteKey = $"{info.Id ?? string.Empty}|{info.Title ?? string.Empty}|{info.SlideIndex}";
                Dispatcher.UIThread.Post(() =>
                {
                    _isHolyricsConnected = true;
                    ConnectionStatus = "Conectado ✓";
                    bool switched = _modeRouter.NotifyRemotePresentation(info.Type, bibleRemoteKey, pollEpoch);
                    if (switched)
                    {
                        _ = _auditRecorder.RecordModeSwitchAsync(
                            null, "Worship", "Sermon", AuditEventOrigin.RemoteSync, ShadowMode, AuditActionOutcome.Confirmed,
                            detail: $"Holyrics exibindo Bíblia ({info.Title ?? info.Type})");
                        if (IsWorshipTab)
                        {
                            ApplyTabSelectionUiOnly(1);
                        }
                    }
                    else if (showFeedback)
                    {
                        DecisionReason = $"Apresentação ativa no Holyrics é bíblica ({info.Title ?? info.Type}).";
                    }
                });
                return;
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
                    string safe = HolyricsClient.SanitizeMessage(ex.Message);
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

            Dispatcher.UIThread.Post(() =>
            {
                _isHolyricsConnected = true;
                ConnectionStatus = "Conectado ✓";
                bool switched = _modeRouter.NotifyRemotePresentation(info.Type ?? "song", songFingerprint, pollEpoch);
                if (switched)
                {
                    _ = _auditRecorder.RecordModeSwitchAsync(
                        null, "Sermon", "Worship", AuditEventOrigin.RemoteSync, ShadowMode, AuditActionOutcome.Confirmed,
                        detail: $"Holyrics exibindo música ({song.Title})");
                    if (IsSermonTab)
                    {
                        ApplyTabSelectionUiOnly(0);
                    }
                }

                int idx = info.SlideIndex is int si ? Math.Clamp(si, 0, song.Items.Count - 1) : 0;

                if (isNewSong || showFeedback)
                {
                    _activeRawLyrics = string.Join("\n\n", song.Items.Where(s => !string.IsNullOrWhiteSpace(s.Text)).Select(s => s.Text));
                    _runner.LoadSong(song, startIndex: idx);
                    _modeRouter.RetainLoadedHolyricsSong(info.Id, song, info.HasSlideNumberGaps);
                    SongTitle = $"{song.Title} (Holyrics)";
                    Slides.Clear();
                    foreach (Slide s in song.Items)
                    {
                        Slides.Add(new SlideItemViewModel(s) { ShadowMode = ShadowMode });
                    }

                    UpdateCurrentSlide(idx);
                    DecisionReason = $"Música sincronizada do Holyrics: {song.Title} ({song.Items.Count} slides · slide {idx + 1}).";
                }
                else if (info.SlideIndex is int remoteIdx && !IsMicActive && remoteIdx != _currentSlideIndex)
                {
                    int clamped = Math.Clamp(remoteIdx, 0, Slides.Count - 1);
                    _runner.Tracker?.SetCurrentIndex(clamped);
                    _runner.Tracker?.ResetWindow();
                    UpdateCurrentSlide(clamped);
                }
            });
        }
        catch (Exception ex) when (showFeedback)
        {
            string safe = HolyricsClient.SanitizeMessage(ex.Message);
            Dispatcher.UIThread.Post(() =>
                DecisionReason = $"Não foi possível sincronizar do Holyrics: {safe}");
        }
    }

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

            ShadowMode = settings.StartInShadowMode;
            if (!string.IsNullOrWhiteSpace(settings.Theme) && Themes.Contains(settings.Theme))
            {
                SelectedTheme = settings.Theme;
            }

            AuditLogRetentionDays = settings.AuditLogRetentionDays;
            if (!string.IsNullOrWhiteSpace(settings.ActiveEventId) || !string.IsNullOrWhiteSpace(settings.ActiveEventName))
            {
                _auditRecorder.ConfigureEvent(settings.ActiveEventId, settings.ActiveEventName);
            }

            ActiveEventName = _auditRecorder.ActiveEventName;
            RaisePropertyChanged(nameof(ActiveEventIdBadge));
            EnableAuditLogging = settings.EnableAuditLogging;

            _holyrics.Configure(HolyricsUrl, HolyricsToken);
        }
        finally
        {
            _isLoadingSettings = false;
        }

        try
        {
            int pruned = await _auditStore.PruneExpiredEventsAsync(AuditLogRetentionDays);
            if (pruned > 0)
            {
                AuditReportStatusMessage = $"{pruned} evento(s) expirado(s) removido(s) pela retenção ({AuditLogRetentionDays} dias).";
            }

            await RefreshAuditEventsAsync();
        }
        catch (Exception ex)
        {
            AuditReportStatusMessage = $"Aviso ao carregar logs locais: {ex.Message}";
        }
    }

    private async Task SaveSettingsAsync()
    {
        string normalizedUrl = HolyricsClient.NormalizeBaseUrl(HolyricsUrl);
        string cleanToken = (HolyricsToken ?? string.Empty).Trim();
        _auditRecorder.ConfigureEvent(_auditRecorder.ActiveEventId, ActiveEventName);
        AppSettings settings = new()
        {
            HolyricsBaseUrl = string.IsNullOrWhiteSpace(normalizedUrl) ? (HolyricsUrl ?? string.Empty).Trim() : normalizedUrl,
            HolyricsToken = cleanToken,
            DefaultBibleVersion = SelectedBibleVersion,
            AudioDeviceName = SelectedAudioSource,
            StartInShadowMode = ShadowMode,
            Theme = SelectedTheme,
            EnableAuditLogging = EnableAuditLogging,
            AuditLogRetentionDays = AuditLogRetentionDays,
            ActiveEventId = _auditRecorder.ActiveEventId,
            ActiveEventName = _auditRecorder.ActiveEventName
        };
        await _settingsStore.SaveAsync(settings);
        HolyricsUrl = settings.HolyricsBaseUrl;
        HolyricsToken = settings.HolyricsToken;
        _holyrics.Configure(settings.HolyricsBaseUrl, settings.HolyricsToken);
        SetupMessage = "Configurações salvas localmente ✓";
    }

    private async Task PersistAuditSettingsOnlyAsync()
    {
        try
        {
            AppSettings current = await _settingsStore.LoadAsync();
            AppSettings updated = new()
            {
                HolyricsBaseUrl = current.HolyricsBaseUrl,
                HolyricsToken = current.HolyricsToken,
                DefaultBibleVersion = current.DefaultBibleVersion,
                AudioDeviceName = current.AudioDeviceName,
                StartInShadowMode = current.StartInShadowMode,
                Theme = current.Theme,
                EnableAuditLogging = EnableAuditLogging,
                AuditLogRetentionDays = AuditLogRetentionDays,
                ActiveEventId = _auditRecorder.ActiveEventId,
                ActiveEventName = _auditRecorder.ActiveEventName
            };
            await _settingsStore.SaveAsync(updated);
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
            AuditReportStatusMessage = $"Erro ao listar eventos locais: {ex.Message}";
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
            AuditReportStatusMessage = $"Erro ao carregar relatório: {ex.Message}";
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
                (item, newVerdict) => _ = EvaluateAuditEntryAsync(report.EventId, item, newVerdict)));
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
            : "Linha do tempo mais recente no topo. Use os botões em cada item para julgar acertos, erros ou omissões.";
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
            AuditReportStatusMessage = $"Erro ao salvar avaliação: {ex.Message}";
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
            string name = _selectedReportEvent.EventName;
            await _auditStore.DeleteEventAsync(_selectedReportEvent.EventId);
            AuditReportStatusMessage = $"Evento “{name}” removido do disco local.";
            await RefreshAuditEventsAsync();
        }
        catch (Exception ex)
        {
            AuditReportStatusMessage = $"Erro ao apagar evento: {ex.Message}";
        }
    }
}
