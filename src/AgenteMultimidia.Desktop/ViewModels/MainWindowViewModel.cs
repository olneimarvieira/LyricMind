using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using AgenteMultimidia.Core.Appearance;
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
using Avalonia.Platform;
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

public sealed record UsedBibleVerseItem(
    BibleReference Reference,
    string DisplayTitle,
    string TimestampLabel,
    string StatusBadge,
    string BadgeColor);

public sealed record WavFileOption(string FullPath, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed class MainWindowViewModel : ObservableObject
{
    private const string SundaySongTitle = "Cântico de Demonstração";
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
    private readonly ThemePreferenceController _themeController = new();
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
    private bool _isDemoSongLoaded;
    private bool _isSimulationActive;
    private string _activeRawLyrics = string.Empty;
    private string _activeBridgeMode = string.Empty;
    private double _vuPercent;

    private int _selectedTabIndex;
    private int _selectedSetupSection;
    private bool _shadowMode = true;
    private bool _isPaused;
    private bool _isTextHidden;
    private bool _exactMode;
    private bool _autoHideInstrumental = true;
    private bool _autoAdvanceBibleReading = true;
    private int _currentSlideIndex;
    private string _songTitle = "Holyrics não conectado";
    private string _transcriptLine = "“Aguardando áudio...”";
    private string _decisionLabel = "IDLE";
    private string _decisionReason = "Conecte o Holyrics em Setup ou use Testes & Simulação para ensaios offline.";
    private double _confidencePercent;
    private string _connectionStatus = "Não conectado";
    private string _engineStatus = "Whisper.net (C# nativo) · pronto";
    private string _latencyText = "—";
    private bool _isEditingLyrics;
    private string _lyricsEditorText = SundayLyrics;
    private string _lyricsEditorTitle = SundaySongTitle;
    private WavFileOption? _selectedWavFile;
    private string _worshipSearchQuery = string.Empty;
    private string _worshipSearchStatus = string.Empty;

    // Palavra
    private string _bibleInput = string.Empty;
    private string _manualBibleBook = "João";
    private string _manualBibleChapter = "3";
    private string _manualBibleVerse = "16";
    private string? _suggestedBibleVersion;
    private string _versionSuggestionText = string.Empty;
    private string _bibleStatusMessage = "Fale ex.: 'Romanos oito vinte e oito', 'Isaías 55' → 'Versículo 3', ou 'próximo versículo' / 'volta um versículo'.";
    private string _testBibleInput = "Isaías 55 diz assim...";
    private string _testLabStatusMessage = "Use os controles abaixo para testar letras, WAV gravado e parser bíblico sem poluir as abas ao vivo.";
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
        // `_bibleConsultationProvider` é passado ao `_runner` APENAS como fallback opcional para
        // rastrear o fim/início da leitura falada (Auto-avanço F9) quando não há JSON local exato da versão —
        // nunca substitui a versão projetada nem contorna o bloqueio estrito de limite de capítulo na navegação manual/voz.
        _runner = new LiveProjectionRunner(
            _holyrics,
            options: new AgenteMultimidia.Core.Alignment.SlideTrackerOptions
            {
                EnableAnticipation = !_exactMode,
                CooldownSeconds = 1.25
            },
            bibleTextProvider: _bibleTextProvider,
            bibleReadingFallbackProvider: _bibleConsultationProvider);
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
        SelectSetupSectionCommand = new RelayCommand(p =>
        {
            if (p is string s && int.TryParse(s, out int idx))
            {
                SelectedSetupSection = idx;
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
        RefreshWavFilesCommand = new RelayCommand(RefreshWavFiles);
        LoadSelectedDemoSongCommand = new RelayCommand(LoadSelectedPreset);
        ClearDemoSongCommand = new RelayCommand(ClearLoadedSong);
        SimulateCommand = new RelayCommand(() => _ = RunSimulationAsync());
        SearchHolyricsSongsCommand = new RelayCommand(() => _ = SearchHolyricsSongsAsync());
        SelectHolyricsSongCommand = new RelayCommand(p =>
        {
            if (p is HolyricsSongSummary song)
            {
                _ = OpenHolyricsSongAsync(song);
            }
        });
        JumpManualBibleCommand = new RelayCommand(() => _ = JumpManualBibleAsync());
        AcceptVersionSuggestionCommand = new RelayCommand(AcceptVersionSuggestion);
        DismissVersionSuggestionCommand = new RelayCommand(DismissVersionSuggestion);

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
        TestBibleCommand = new RelayCommand(() => _ = TestBibleInputAsync());
        SelectUsedVerseCommand = new RelayCommand(p =>
        {
            if (p is UsedBibleVerseItem item)
            {
                SelectUsedVerse(item);
            }
        });
        ProjectBibleCommand = new RelayCommand(() => _ = ProjectLastBibleAsync());
        PrevBibleVerseCommand = new RelayCommand(() => _ = StepBibleVerseAsync(-1));
        NextBibleVerseCommand = new RelayCommand(() => _ = StepBibleVerseAsync(1));
        TestHolyricsCommand = new RelayCommand(() => _ = TestHolyricsAsync());
        SyncHolyricsCommand = new RelayCommand(() => _ = SyncFromHolyricsAsync(showFeedback: true));
        SaveSettingsCommand = new RelayCommand(() => _ = SaveSettingsAsync());
        ToggleSystemThemeCommand = new RelayCommand(ToggleSystemTheme);
        StartNewEventCommand = new RelayCommand(() => _ = StartNewEventAsync());
        RefreshAuditReportCommand = new RelayCommand(() => _ = RefreshAuditEventsAsync());
        DeleteSelectedEventCommand = new RelayCommand(() => _ = DeleteSelectedEventAsync());

        if (Application.Current is not null)
        {
            Application.Current.ActualThemeVariantChanged += OnActualThemeVariantChanged;
        }

        _themeController.LoadFromSettings(ThemePreferenceNames.System, DetectSystemIsDark());
        RefreshAudioDevices();
        RefreshWavFiles();
        _ = LoadSettingsAsync();
    }

    public ObservableCollection<SlideItemViewModel> Slides { get; } = [];
    public ObservableCollection<HolyricsSongSummary> HolyricsSearchResults { get; } = [];
    public ObservableCollection<HolyricsSongSummary> SessionSongs { get; } = [];
    public ObservableCollection<string> BibleLog { get; } = [];
    public ObservableCollection<UsedBibleVerseItem> UsedBibleVerses { get; } = [];
    public ObservableCollection<string> AudioSources { get; } = [];
    public ObservableCollection<WavFileOption> AvailableWavFiles { get; } = [];
    public ObservableCollection<EventLogSummary> SavedEvents { get; } = [];
    public ObservableCollection<AuditTimelineItemViewModel> AuditTimeline { get; } = [];
    public IReadOnlyList<string> BibleBooks { get; } = BibleCanon.AllBooks;
    public IReadOnlyList<string> BibleVersions { get; } = ["ARA", "NVI", "ACF", "NTLH", "NVT"];
    public IReadOnlyList<string> Themes { get; } = ThemePreferenceNames.All;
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

    public int SelectedSetupSection
    {
        get => _selectedSetupSection;
        set
        {
            if (SetField(ref _selectedSetupSection, Math.Clamp(value, 0, 2)))
            {
                RaisePropertyChanged(nameof(IsSetupConnectionsSection));
                RaisePropertyChanged(nameof(IsSetupLabSection));
                RaisePropertyChanged(nameof(IsSetupAuditSection));
                RaisePropertyChanged(nameof(SetupConnectionsBg));
                RaisePropertyChanged(nameof(SetupLabBg));
                RaisePropertyChanged(nameof(SetupAuditBg));
                RaisePropertyChanged(nameof(SetupConnectionsFg));
                RaisePropertyChanged(nameof(SetupLabFg));
                RaisePropertyChanged(nameof(SetupAuditFg));
                if (_selectedSetupSection == 2)
                {
                    _ = RefreshAuditEventsAsync();
                }
            }
        }
    }

    public bool IsSetupConnectionsSection => _selectedSetupSection == 0;
    public bool IsSetupLabSection => _selectedSetupSection == 1;
    public bool IsSetupAuditSection => _selectedSetupSection == 2;
    public string SetupConnectionsBg => IsSetupConnectionsSection ? "#2563EB" : "Transparent";
    public string SetupLabBg => IsSetupLabSection ? "#2563EB" : "Transparent";
    public string SetupAuditBg => IsSetupAuditSection ? "#2563EB" : "Transparent";
    public string SetupConnectionsFg => IsSetupConnectionsSection ? "#FFFFFF" : "#94A3B8";
    public string SetupLabFg => IsSetupLabSection ? "#FFFFFF" : "#94A3B8";
    public string SetupAuditFg => IsSetupAuditSection ? "#FFFFFF" : "#94A3B8";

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
                RaiseBibleStagedPropertiesChanged();
            }
        }
    }

    public bool IsBibleStagedHidden => _runner.IsBibleStagedHidden && IsTextHidden;
    public string BibleHiddenOverlayText => IsBibleStagedHidden
        ? "BACKSTAGE (F9 OCULTO) · PRÓXIMO PREPARADO"
        : "TEXTO OCULTO (F9)";
    public string BibleHiddenSubtext => IsBibleStagedHidden
        ? "Oculto para a igreja — revela automaticamente se o pastor começar a ler este versículo"
        : "Texto oculto para a igreja";

    private void RaiseBibleStagedPropertiesChanged()
    {
        RaisePropertyChanged(nameof(IsBibleStagedHidden));
        RaisePropertyChanged(nameof(BibleHiddenOverlayText));
        RaisePropertyChanged(nameof(BibleHiddenSubtext));
        RaiseTestMonitorPropertiesChanged();
    }

    public bool IsTestMonitorInSermon => _modeRouter.CurrentPhase == ServicePhase.Sermon && _lastReference is not null;
    public string TestMonitorModeBadge => IsTestMonitorInSermon ? "PALAVRA" : "LOUVOR";
    public string TestMonitorModeBadgeColor => IsTestMonitorInSermon ? "#A78BFA" : "#10B981";
    public string TestMonitorCurrentHeader => IsTestMonitorInSermon ? "VERSÍCULO ATUAL" : "SLIDE ATUAL";
    public string TestMonitorCurrentMeta => IsTestMonitorInSermon ? SelectedBibleVersion : CurrentSlideMeta;
    public string TestMonitorCurrentTitle => IsTestMonitorInSermon ? DetectedReferenceText : string.Empty;
    public bool TestMonitorHasCurrentTitle => IsTestMonitorInSermon && !string.IsNullOrWhiteSpace(DetectedReferenceText);
    public string TestMonitorCurrentBody => IsTestMonitorInSermon
        ? (HasConsultationPreview ? ConsultationCurrentText : CurrentVersePreviewText)
        : CurrentSlideText;
    public string TestMonitorNextHeader => IsTestMonitorInSermon ? "PRÓXIMO VERSÍCULO" : "PRÓXIMO SLIDE";
    public string TestMonitorNextMeta => IsTestMonitorInSermon ? BibleContextText : NextSlideMeta;
    public string TestMonitorNextTitle => IsTestMonitorInSermon
        ? (HasConsultationPreview ? ConsultationNextHeader : NextBibleHint)
        : string.Empty;
    public bool TestMonitorHasNextTitle => IsTestMonitorInSermon && !string.IsNullOrWhiteSpace(TestMonitorNextTitle);
    public string TestMonitorNextBody => IsTestMonitorInSermon
        ? (HasConsultationPreview ? ConsultationNextText : NextVersePreviewText)
        : NextSlideText;
    public string TestMonitorHiddenOverlayText => IsTestMonitorInSermon ? BibleHiddenOverlayText : "F9 OCULTO";
    public string TestMonitorReason => IsTestMonitorInSermon ? BibleStatusMessage : DecisionReason;

    private void RaiseTestMonitorPropertiesChanged()
    {
        RaisePropertyChanged(nameof(IsTestMonitorInSermon));
        RaisePropertyChanged(nameof(TestMonitorModeBadge));
        RaisePropertyChanged(nameof(TestMonitorModeBadgeColor));
        RaisePropertyChanged(nameof(TestMonitorCurrentHeader));
        RaisePropertyChanged(nameof(TestMonitorCurrentMeta));
        RaisePropertyChanged(nameof(TestMonitorCurrentTitle));
        RaisePropertyChanged(nameof(TestMonitorHasCurrentTitle));
        RaisePropertyChanged(nameof(TestMonitorCurrentBody));
        RaisePropertyChanged(nameof(TestMonitorNextHeader));
        RaisePropertyChanged(nameof(TestMonitorNextMeta));
        RaisePropertyChanged(nameof(TestMonitorNextTitle));
        RaisePropertyChanged(nameof(TestMonitorHasNextTitle));
        RaisePropertyChanged(nameof(TestMonitorNextBody));
        RaisePropertyChanged(nameof(TestMonitorHiddenOverlayText));
        RaisePropertyChanged(nameof(TestMonitorReason));
    }

    public string HideTextButtonLabel => IsTextHidden ? "F9 · Mostrar Texto" : "F9 · Ocultar Texto";
    public string HideTextButtonBg => IsTextHidden ? "#2BD97706" : "Transparent";
    public string HideTextButtonBorder => IsTextHidden ? "#D97706" : "#64748B";
    public double StageTextOpacity => IsTextHidden ? 0.16 : 1.0;

    public bool AutoAdvanceBibleReading
    {
        get => _autoAdvanceBibleReading;
        set
        {
            if (SetField(ref _autoAdvanceBibleReading, value))
            {
                _runner.AutoAdvanceBibleReading = value;
                BibleStatusMessage = value
                    ? "Auto-avanço F9 ativo: ao terminar a leitura do versículo, oculta (F9), prepara o próximo no backstage e revela se continuar lendo."
                    : "Auto-avanço F9 desativado: a troca de versículo segue apenas referências faladas, comandos de voz ou botões.";
            }
        }
    }

    public bool ExactMode
    {
        get => _exactMode;
        set
        {
            if (SetField(ref _exactMode, value))
            {
                _runner.UpdateOptions(new AgenteMultimidia.Core.Alignment.SlideTrackerOptions
                {
                    EnableAnticipation = !value,
                    CooldownSeconds = value ? 1.6 : 1.25
                });
                DecisionReason = value
                    ? "Modo Exato ativo: avança somente após concluir a última palavra ou iniciar o próximo slide."
                    : "Antecipação inteligente ativa: adianta a troca nas últimas palavras finais do slide (sem cortar no meio).";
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
    public string MicButtonText => IsMicActive ? "■ Parar Áudio" : "● Ativar Áudio";
    public string AudioButtonToolTip => $"Entrada configurada: {SelectedAudioSource}. Clique para ativar ou parar a captura de áudio.";
    public string RealServiceButtonText => IsRealServiceActive ? "■ Parar Replay" : "▶ Replay WAV";
    public string MicButtonBg => IsMicActive ? "#2BEF4444" : "#1F3B82F6";
    public string RealServiceButtonBg => IsRealServiceActive ? "#2BEF4444" : "#1F10B981";
    public string MicButtonBorder => IsMicActive ? "#EF4444" : "#3B82F6";
    public string RealServiceButtonBorder => IsRealServiceActive ? "#EF4444" : "#10B981";

    public string SongTitle { get => _songTitle; private set => SetField(ref _songTitle, value); }
    public bool HasLoadedSong => Slides.Count > 0;
    public bool IsHolyricsConnected => _isHolyricsConnected;
    public string EmptyWorshipStateText => _isHolyricsConnected
        ? "Holyrics conectado · abra uma música no Holyrics para carregar automaticamente."
        : "Holyrics não conectado · configure IP e token em Setup → Conexões & Áudio.";
    public string CurrentSlideText => Slides.Count > 0 ? Slides[_currentSlideIndex].Text : string.Empty;
    public string CurrentSlideMeta => Slides.Count > 0 ? $"{Slides[_currentSlideIndex].Header} ({_currentSlideIndex + 1}/{Slides.Count})" : string.Empty;
    public string NextSlideText => Slides.Count > 1 ? Slides[(_currentSlideIndex + 1) % Slides.Count].Text : string.Empty;
    public string NextSlideMeta => Slides.Count > 1 ? $"{Slides[(_currentSlideIndex + 1) % Slides.Count].Header} ({((_currentSlideIndex + 1) % Slides.Count) + 1}/{Slides.Count})" : string.Empty;
    public WavFileOption? SelectedWavFile { get => _selectedWavFile; set => SetField(ref _selectedWavFile, value); }
    public string WorshipSearchQuery { get => _worshipSearchQuery; set => SetField(ref _worshipSearchQuery, value ?? string.Empty); }
    public string WorshipSearchStatus { get => _worshipSearchStatus; private set => SetField(ref _worshipSearchStatus, value); }
    public bool HasWorshipSearchResults => HolyricsSearchResults.Count > 0;
    public bool HasSessionSongs => SessionSongs.Count > 0;
    public bool HasWorshipSearchStatus => !string.IsNullOrWhiteSpace(_worshipSearchStatus);

    public string TranscriptLine { get => _transcriptLine; private set => SetField(ref _transcriptLine, value); }
    public string DecisionLabel { get => _decisionLabel; private set => SetField(ref _decisionLabel, value); }
    public string DecisionReason
    {
        get => _decisionReason;
        private set
        {
            if (SetField(ref _decisionReason, value))
            {
                RaisePropertyChanged(nameof(TestMonitorReason));
            }
        }
    }
    public double ConfidencePercent { get => _confidencePercent; private set => SetField(ref _confidencePercent, value); }
    public string ConnectionStatus { get => _connectionStatus; private set => SetField(ref _connectionStatus, value); }
    public string EngineStatus { get => _engineStatus; private set => SetField(ref _engineStatus, value); }
    public string LatencyText { get => _latencyText; private set => SetField(ref _latencyText, value); }
    public double VuPercent { get => _vuPercent; private set => SetField(ref _vuPercent, value); }

    public bool IsEditingLyrics { get => _isEditingLyrics; set => SetField(ref _isEditingLyrics, value); }
    public string LyricsEditorText { get => _lyricsEditorText; set => SetField(ref _lyricsEditorText, value); }
    public string LyricsEditorTitle { get => _lyricsEditorTitle; set => SetField(ref _lyricsEditorTitle, value); }

    private void LoadSelectedPreset()
    {
        _isDemoSongLoaded = true;
        LoadLyrics(SundaySongTitle, SundayLyrics);
        _runner.ResetSessionTiming();
        _modeRouter.ResetSessionTiming();
        _modeRouter.SetManualPhase(ServicePhase.Worship);
        TestLabStatusMessage = $"Música demo carregada: {SongTitle} ({Slides.Count} slides) — sincronizada com sample.wav.";
        RaiseTestMonitorPropertiesChanged();
    }

    private void ClearLoadedSong()
    {
        _isDemoSongLoaded = false;
        Slides.Clear();
        _activeRawLyrics = string.Empty;
        _lastSyncedHolyricsSongId = null;
        _modeRouter.ClearRetainedHolyricsSong();
        SongTitle = _isHolyricsConnected ? "Nenhuma música aberta no Holyrics" : "Holyrics não conectado";
        UpdateCurrentSlide(0);
        TestLabStatusMessage = "Música demo limpa. Aba Louvor pronta para conexão com o Holyrics.";
    }

    public string BibleInput { get => _bibleInput; set => SetField(ref _bibleInput, value); }
    public string ManualBibleBook { get => _manualBibleBook; set => SetField(ref _manualBibleBook, value ?? "João"); }
    public string ManualBibleChapter { get => _manualBibleChapter; set => SetField(ref _manualBibleChapter, value ?? string.Empty); }
    public string ManualBibleVerse { get => _manualBibleVerse; set => SetField(ref _manualBibleVerse, value ?? string.Empty); }
    public string? SuggestedBibleVersion { get => _suggestedBibleVersion; private set => SetField(ref _suggestedBibleVersion, value); }
    public string VersionSuggestionText { get => _versionSuggestionText; private set => SetField(ref _versionSuggestionText, value); }
    public bool HasVersionSuggestion => !string.IsNullOrWhiteSpace(_suggestedBibleVersion);
    public string AcceptVersionButtonLabel => string.IsNullOrWhiteSpace(_suggestedBibleVersion) ? "Trocar" : $"Trocar para {_suggestedBibleVersion}";
    public string BibleStatusMessage
    {
        get => _bibleStatusMessage;
        private set
        {
            if (SetField(ref _bibleStatusMessage, value))
            {
                RaisePropertyChanged(nameof(TestMonitorReason));
            }
        }
    }
    public string TestBibleInput { get => _testBibleInput; set => SetField(ref _testBibleInput, value); }
    public string TestLabStatusMessage { get => _testLabStatusMessage; private set => SetField(ref _testLabStatusMessage, value); }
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
            if (SetField(ref _useConsultationBibleText, value))
            {
                _runner.AllowConsultationForBibleReading = value;
                if (_lastReference is not null)
                {
                    _ = RefreshBiblePreviewAsync(_lastReference);
                }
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
        get => _themeController.SelectedTheme;
        set
        {
            if (_themeController.SetTheme(value, DetectSystemIsDark()))
            {
                ApplyTheme(_themeController.SelectedTheme);
                RaiseThemePropertiesChanged();
                if (!_isLoadingSettings)
                {
                    _ = PersistThemeSafelyAsync();
                }
            }
        }
    }

    public bool IsDarkTheme
    {
        get => _themeController.IsDarkTheme;
        set
        {
            if (_themeController.SetDarkLightFromSwitch(value))
            {
                ApplyTheme(_themeController.SelectedTheme);
                RaiseThemePropertiesChanged();
                if (!_isLoadingSettings)
                {
                    _ = PersistThemeSafelyAsync();
                }
            }
        }
    }

    public bool IsSystemTheme => _themeController.IsSystemTheme;
    public string LightIconColor => !IsDarkTheme ? "#F59E0B" : "#64748B";
    public string DarkIconColor => IsDarkTheme ? "#60A5FA" : "#64748B";
    public string SystemThemeButtonBg => IsSystemTheme ? "#2563EB" : "Transparent";
    public string SystemThemeButtonBorder => IsSystemTheme ? "#3B82F6" : "#475569";
    public string SystemThemeButtonFg => IsSystemTheme ? "#FFFFFF" : "#94A3B8";
    public string ThemeSwitchToolTip => IsSystemTheme
        ? $"Seguindo o sistema ({_themeController.EffectiveTheme}). Use o switch para fixar Claro ou Escuro."
        : $"Tema {_themeController.SelectedTheme} ativo. Alterne entre Claro e Escuro.";
    public string SelectedAudioSource
    {
        get => _selectedAudioSource;
        set
        {
            if (SetField(ref _selectedAudioSource, value))
            {
                RaisePropertyChanged(nameof(AudioButtonToolTip));
            }
        }
    }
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
    public ICommand SelectSetupSectionCommand { get; }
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
    public ICommand RefreshWavFilesCommand { get; }
    public ICommand LoadSelectedDemoSongCommand { get; }
    public ICommand ClearDemoSongCommand { get; }
    public ICommand SimulateCommand { get; }
    public ICommand SearchHolyricsSongsCommand { get; }
    public ICommand SelectHolyricsSongCommand { get; }
    public ICommand JumpManualBibleCommand { get; }
    public ICommand AcceptVersionSuggestionCommand { get; }
    public ICommand DismissVersionSuggestionCommand { get; }
    public ICommand OpenLyricsEditorCommand { get; }
    public ICommand CancelLyricsEditorCommand { get; }
    public ICommand ApplyLyricsEditorCommand { get; }
    public ICommand ParseBibleCommand { get; }
    public ICommand TestBibleCommand { get; }
    public ICommand SelectUsedVerseCommand { get; }
    public ICommand ProjectBibleCommand { get; }
    public ICommand PrevBibleVerseCommand { get; }
    public ICommand NextBibleVerseCommand { get; }
    public ICommand TestHolyricsCommand { get; }
    public ICommand SyncHolyricsCommand { get; }
    public ICommand SaveSettingsCommand { get; }
    public ICommand ToggleSystemThemeCommand { get; }
    public ICommand StartNewEventCommand { get; }
    public ICommand RefreshAuditReportCommand { get; }
    public ICommand DeleteSelectedEventCommand { get; }

    public void Shutdown()
    {
        if (Application.Current is not null)
        {
            Application.Current.ActualThemeVariantChanged -= OnActualThemeVariantChanged;
        }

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

    private void RefreshWavFiles()
    {
        string? previousPath = _selectedWavFile?.FullPath;
        AvailableWavFiles.Clear();

        IReadOnlyList<string> files = NativeWhisperSession.DiscoverLocalWavFiles();
        foreach (string fullPath in files)
        {
            string name = Path.GetFileName(fullPath);
            string sizeLabel = string.Empty;
            try
            {
                double mb = new FileInfo(fullPath).Length / (1024.0 * 1024.0);
                sizeLabel = mb >= 1.0 ? $" ({mb:0.0} MB)" : $" ({new FileInfo(fullPath).Length / 1024.0:0} KB)";
            }
            catch
            {
                // Ignora erro de tamanho.
            }

            AvailableWavFiles.Add(new WavFileOption(fullPath, $"{name}{sizeLabel}"));
        }

        SelectedWavFile = AvailableWavFiles.FirstOrDefault(w => string.Equals(w.FullPath, previousPath, StringComparison.OrdinalIgnoreCase))
            ?? AvailableWavFiles.FirstOrDefault();

        TestLabStatusMessage = AvailableWavFiles.Count > 0
            ? $"{AvailableWavFiles.Count} arquivo(s) WAV pronto(s) em data/audio/."
            : "Nenhum arquivo .wav encontrado em data/audio/. Adicione um WAV 16 kHz mono e clique em ↻.";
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
        RaisePropertyChanged(nameof(HasLoadedSong));
    }

    private void UpdateCurrentSlide(int index)
    {
        if (Slides.Count == 0)
        {
            RaisePropertyChanged(nameof(HasLoadedSong));
            RaisePropertyChanged(nameof(CurrentSlideText));
            RaisePropertyChanged(nameof(CurrentSlideMeta));
            RaisePropertyChanged(nameof(NextSlideText));
            RaisePropertyChanged(nameof(NextSlideMeta));
            return;
        }

        _currentSlideIndex = Math.Clamp(index, 0, Slides.Count - 1);
        for (int i = 0; i < Slides.Count; i++)
        {
            Slides[i].IsCurrent = i == _currentSlideIndex;
        }

        RaisePropertyChanged(nameof(HasLoadedSong));
        RaisePropertyChanged(nameof(CurrentSlideText));
        RaisePropertyChanged(nameof(CurrentSlideMeta));
        RaisePropertyChanged(nameof(NextSlideText));
        RaisePropertyChanged(nameof(NextSlideMeta));
        RaiseTestMonitorPropertiesChanged();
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

        string? selectedWavPath = SelectedWavFile?.FullPath;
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
                && string.Equals(Path.GetFileName(resolvedWav), "sample.wav", StringComparison.OrdinalIgnoreCase);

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
        if (mode == "file")
        {
            TestLabStatusMessage = "Iniciando Replay WAV com Whisper.net...";
        }

        string? preferredDevice = !string.IsNullOrWhiteSpace(MicDeviceFilter)
            ? MicDeviceFilter.Trim()
            : SelectedAudioSource;
        string wavPrompt = $"{_activeRawLyrics} {BiblePrompt}";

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
                            new NativeWhisperEvent("error", "Nenhum arquivo .wav encontrado em data/audio/. Salve um WAV 16 kHz mono nessa pasta ou defina LYRICMIND_SAMPLE_WAV."),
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
                        promptText: wavPrompt,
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
                TestLabStatusMessage = DecisionReason;
                break;
            case "done":
                EngineStatus = "Reprodução concluída";
                DecisionLabel = "DONE";
                TestLabStatusMessage = "Replay WAV concluído.";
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
                        string safe = HolyricsClient.SanitizeMessage(ex.Message);
                        BibleStatusMessage = $"Erro HTTP Holyrics (Palavra/F9): {safe}";
                    }
                }
                else if ((IsWorshipTab || (IsSetupTab && IsSetupLabSection)) && !IsPaused)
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
                    else if (_modeRouter.CurrentPhase == ServicePhase.Sermon && _lastReference is BibleReference activeRef)
                    {
                        _ = CheckReadingBibleVersionAsync(activeRef, ev.FullText ?? ev.Text ?? string.Empty);
                    }

                    if (route.WorshipDecision is not null)
                    {
                        DecisionLabel = route.RequiresManualSongOpenInHolyrics
                            ? "LOUVOR (LOCAL)"
                            : route.WorshipDecision.Action.ToString().ToUpperInvariant();
                        ConfidencePercent = Math.Round(route.WorshipDecision.Confidence * 100, 0);
                        DecisionReason = route.Note ?? route.WorshipDecision.Reason;
                        IsTextHidden = _runner.IsTextHidden;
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
                        DecisionLabel = "ERRO HTTP";
                        DecisionReason = $"Erro HTTP Holyrics (slide mantido/revertido): {safe}";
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
            RaiseBibleStagedPropertiesChanged();
            DecisionLabel = IsTextHidden ? "F9 OCULTO" : "VISÍVEL";
            DecisionReason = IsTextHidden
                ? "Texto ocultado manualmente (F9) sem sair do slide atual."
                : "Texto reexibido (F9).";
            _ = _auditRecorder.RecordF9Async(
                IsTextHidden,
                ShadowMode,
                AuditEventOrigin.Manual,
                succeeded: true,
                detail: DecisionReason,
                phase: _modeRouter.CurrentPhase.ToString());
        }
        catch (HttpRequestException ex)
        {
            string safe = HolyricsClient.SanitizeMessage(ex.Message);
            IsTextHidden = _runner.IsTextHidden;
            RaiseBibleStagedPropertiesChanged();
            DecisionLabel = "ERRO";
            DecisionReason = $"Erro HTTP Holyrics (F9): {safe}";
            _ = _auditRecorder.RecordF9Async(
                next,
                ShadowMode,
                AuditEventOrigin.Manual,
                succeeded: false,
                detail: safe,
                phase: _modeRouter.CurrentPhase.ToString());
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

        if (!ShadowMode)
        {
            ShadowMode = true;
        }

        _simCts?.Cancel();
        _simCts = new CancellationTokenSource();
        CancellationToken ct = _simCts.Token;

        LoadSelectedPreset();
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
            DecisionReason = $"Erro HTTP Holyrics: {ex.Message}";
        }
        finally
        {
            _isSimulationActive = false;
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
            string msg = $"Erro Holyrics (Palavra): {HolyricsClient.SanitizeMessage(ex.Message)}";
            BibleLog.Insert(0, msg);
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
                BibleLog.Insert(0, result.Note);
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
                BibleLog.Insert(0, msg);
                BibleStatusMessage = msg;
                if (fromTestLab)
                {
                    TestLabStatusMessage = msg;
                }
            }
            else
            {
                string msg = $"Nenhuma referência bíblica reconhecida em “{rawText}”.";
                BibleLog.Insert(0, msg);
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
        ManualBibleChapter = _lastReference.Chapter.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ManualBibleVerse = _lastReference.VerseStart.ToString(System.Globalization.CultureInfo.InvariantCulture);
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
                BibleLog.Insert(0, BibleStatusMessage);
                break;
            case BibleProjectionStatus.SimulatedShadow:
                AddUsedBibleVerse(_lastReference, "SHADOW", "#D97706");
                BibleStatusMessage = result.ReadingAction is BibleReadingAction.AdvanceVisible or BibleReadingAction.AdvanceGraceVisible
                    ? $"[SHADOW] {result.Note ?? $"Avançaria para {DetectedReferenceText}"}"
                    : $"{navPrefix}[SHADOW] Projetaria: {DetectedReferenceText}{implicitSuffix}";
                BibleLog.Insert(0, BibleStatusMessage);
                break;
            case BibleProjectionStatus.StagedHiddenNext:
                AddUsedBibleVerse(_lastReference, "F9 BACKSTAGE", "#F59E0B");
                BibleStatusMessage = ShadowMode
                    ? $"[SHADOW · F9 OCULTO] {_lastReference.Formatted} preparado no backstage — aguardando leitura."
                    : (result.Note ?? $"[F9 OCULTO] {_lastReference.Formatted} preparado no backstage — aguardando leitura.");
                BibleLog.Insert(0, BibleStatusMessage);
                break;
            case BibleProjectionStatus.RevealedStaged:
                AddUsedBibleVerse(_lastReference, ShadowMode ? "SHADOW" : "NO AR", ShadowMode ? "#D97706" : "#10B981");
                BibleStatusMessage = ShadowMode
                    ? $"[SHADOW · F9 VISÍVEL] Leitura confirmada: {_lastReference.Formatted} revelado."
                    : (result.Note ?? $"[F9 VISÍVEL] Leitura confirmada: {_lastReference.Formatted} revelado na projeção.");
                BibleLog.Insert(0, BibleStatusMessage);
                break;
            case BibleProjectionStatus.HiddenEndOfChapter:
                BibleStatusMessage = ShadowMode
                    ? $"[SHADOW · F9 OCULTO] Fim do capítulo ({_lastReference.Formatted}) — texto ocultado."
                    : (result.Note ?? $"[F9 OCULTO] Fim do capítulo ({_lastReference.Formatted}) — texto ocultado.");
                BibleLog.Insert(0, BibleStatusMessage);
                break;
            case BibleProjectionStatus.DetectedPaused:
                AddUsedBibleVerse(_lastReference, "PAUSADO", "#EF4444");
                BibleStatusMessage = $"{navPrefix}Detectado (IA pausada): {DetectedReferenceText}";
                BibleLog.Insert(0, BibleStatusMessage);
                break;
            case BibleProjectionStatus.DuplicateSuppressed:
                break;
            default:
                AddUsedBibleVerse(_lastReference, "Preview", "#64748B");
                BibleStatusMessage = $"{navPrefix}Detectado: {DetectedReferenceText}{implicitSuffix}";
                BibleLog.Insert(0, BibleStatusMessage);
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
                    BibleLog.Insert(0, res.Note);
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
                BibleLog.Insert(0, BibleStatusMessage);
            }
        }
        catch (HttpRequestException ex)
        {
            string safe = HolyricsClient.SanitizeMessage(ex.Message);
            BibleStatusMessage = $"Erro Holyrics: {safe}";
            BibleLog.Insert(0, BibleStatusMessage);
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

    private void ToggleSystemTheme()
    {
        if (_themeController.ToggleSystemTheme(DetectSystemIsDark()))
        {
            ApplyTheme(_themeController.SelectedTheme);
            RaiseThemePropertiesChanged();
            if (!_isLoadingSettings)
            {
                _ = PersistThemeSafelyAsync();
            }
        }
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
    {
        if (_themeController.UpdateObservedSystemTheme(DetectSystemIsDark()))
        {
            RaiseThemePropertiesChanged();
        }
    }

    private void RaiseThemePropertiesChanged()
    {
        RaisePropertyChanged(nameof(SelectedTheme));
        RaisePropertyChanged(nameof(IsDarkTheme));
        RaisePropertyChanged(nameof(IsSystemTheme));
        RaisePropertyChanged(nameof(LightIconColor));
        RaisePropertyChanged(nameof(DarkIconColor));
        RaisePropertyChanged(nameof(SystemThemeButtonBg));
        RaisePropertyChanged(nameof(SystemThemeButtonBorder));
        RaisePropertyChanged(nameof(SystemThemeButtonFg));
        RaisePropertyChanged(nameof(ThemeSwitchToolTip));
    }

    private static bool DetectSystemIsDark()
    {
        Application? app = Application.Current;
        if (app?.PlatformSettings is { } platform)
        {
            return platform.GetColorValues().ThemeVariant == PlatformThemeVariant.Dark;
        }

        if (app is not null)
        {
            return app.ActualThemeVariant == ThemeVariant.Dark;
        }

        return true;
    }

    private async Task PersistThemeSafelyAsync()
    {
        try
        {
            await _themeController.PersistThemeAsync(_settingsStore);
        }
        catch
        {
            // Não interrompe a interface se settings.json estiver temporariamente inacessível.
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
            ThemePreferenceNames.Light => ThemeVariant.Light,
            ThemePreferenceNames.System => ThemeVariant.Default,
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
            BibleLog.Insert(0, BibleStatusMessage);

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

    private void SetHolyricsConnectedState(bool connected, string statusLabel)
    {
        _isHolyricsConnected = connected;
        ConnectionStatus = statusLabel;
        RaisePropertyChanged(nameof(IsHolyricsConnected));
        RaisePropertyChanged(nameof(EmptyWorshipStateText));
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
            _holyrics.Configure(HolyricsUrl, HolyricsToken);
            HolyricsConnectionResult result = await _holyrics.TestConnectionDetailedAsync();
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
                    await Task.Delay(TimeSpan.FromMilliseconds(2500), cts.Token).ConfigureAwait(false);
                    bool inOfflineLabTest = IsRealServiceActive || _isSimulationActive || (IsSetupTab && IsSetupLabSection && _isDemoSongLoaded);
                    if (!inOfflineLabTest && !string.IsNullOrWhiteSpace(HolyricsUrl) && !string.IsNullOrWhiteSpace(HolyricsToken))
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
                SetHolyricsConnectedState(true, "Conectado ✓");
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
                    _isDemoSongLoaded = false;
                    _activeRawLyrics = string.Join("\n\n", song.Items.Where(s => !string.IsNullOrWhiteSpace(s.Text)).Select(s => s.Text));
                    _runner.LoadSong(song, startIndex: idx);
                    _modeRouter.RetainLoadedHolyricsSong(info.Id, song, info.HasSlideNumberGaps);
                    AddSessionSong(new HolyricsSongSummary(info.Id ?? song.Id, song.Title, song.Artist));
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
        catch (Exception ex)
        {
            string safe = HolyricsClient.SanitizeMessage(ex.Message);
            Dispatcher.UIThread.Post(() =>
            {
                SetHolyricsConnectedState(false, "Não conectado");
                if (showFeedback)
                {
                    DecisionReason = $"Não foi possível sincronizar do Holyrics: {safe}";
                }
            });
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
            _themeController.LoadFromSettings(settings.Theme, DetectSystemIsDark());
            ApplyTheme(_themeController.SelectedTheme);
            RaiseThemePropertiesChanged();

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
        if (!string.IsNullOrWhiteSpace(settings.HolyricsBaseUrl) && !string.IsNullOrWhiteSpace(settings.HolyricsToken))
        {
            StartHolyricsPolling();
            _ = SyncFromHolyricsAsync(showFeedback: false);
        }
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

        if (string.IsNullOrWhiteSpace(HolyricsUrl) || string.IsNullOrWhiteSpace(HolyricsToken))
        {
            WorshipSearchStatus = "Conecte o Holyrics em Setup → Conexões & Áudio para pesquisar músicas.";
            RaisePropertyChanged(nameof(HasWorshipSearchStatus));
            return;
        }

        WorshipSearchStatus = $"Pesquisando “{query}” no Holyrics...";
        RaisePropertyChanged(nameof(HasWorshipSearchStatus));

        try
        {
            _holyrics.Configure(HolyricsUrl, HolyricsToken);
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
            WorshipSearchStatus = $"Falha ao buscar no Holyrics: {HolyricsClient.SanitizeMessage(ex.Message)}";
            RaisePropertyChanged(nameof(HasWorshipSearchStatus));
        }
    }

    private async Task OpenHolyricsSongAsync(HolyricsSongSummary summary)
    {
        try
        {
            _holyrics.Configure(HolyricsUrl, HolyricsToken);
            Song? song = await _holyrics.GetSongAsync(summary.Id);
            if (song is null || song.Items.Count == 0)
            {
                WorshipSearchStatus = $"Não foi possível carregar os slides de “{summary.Title}” (verifique permissão GetSong).";
                RaisePropertyChanged(nameof(HasWorshipSearchStatus));
                return;
            }

            _isDemoSongLoaded = false;
            _activeRawLyrics = string.Join("\n\n", song.Items.Where(s => !string.IsNullOrWhiteSpace(s.Text)).Select(s => s.Text));
            _runner.LoadSong(song, startIndex: 0);
            _modeRouter.RetainLoadedHolyricsSong(summary.Id, song, false);
            SongTitle = $"{song.Title} (Holyrics)";
            Slides.Clear();
            foreach (Slide s in song.Items)
            {
                Slides.Add(new SlideItemViewModel(s) { ShadowMode = ShadowMode });
            }

            UpdateCurrentSlide(0);
            AddSessionSong(summary);
            HolyricsSearchResults.Clear();
            RaisePropertyChanged(nameof(HasWorshipSearchResults));

            if (!ShadowMode)
            {
                await _holyrics.ShowSongAsync(summary.Id);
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
            WorshipSearchStatus = $"Erro ao abrir “{summary.Title}”: {HolyricsClient.SanitizeMessage(ex.Message)}";
            RaisePropertyChanged(nameof(HasWorshipSearchStatus));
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
            BibleLog.Insert(0, BibleStatusMessage);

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
            string safe = HolyricsClient.SanitizeMessage(ex.Message);
            BibleStatusMessage = $"Erro Holyrics: {safe}";
            BibleLog.Insert(0, BibleStatusMessage);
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
