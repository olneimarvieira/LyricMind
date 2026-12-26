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

public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<object?, Task> _executeAsync;
    private readonly Func<object?, bool>? _canExecute;
    private readonly Action<Exception>? _onError;
    private readonly bool _allowConcurrentExecutions;
    private int _isExecuting;

    public AsyncRelayCommand(
        Func<Task> executeAsync,
        Func<bool>? canExecute = null,
        bool allowConcurrentExecutions = false,
        Action<Exception>? onError = null)
        : this(
            _ => executeAsync(),
            canExecute is null ? null : _ => canExecute(),
            allowConcurrentExecutions,
            onError)
    {
    }

    public AsyncRelayCommand(
        Func<object?, Task> executeAsync,
        Func<object?, bool>? canExecute = null,
        bool allowConcurrentExecutions = false,
        Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(executeAsync);
        _executeAsync = executeAsync;
        _canExecute = canExecute;
        _allowConcurrentExecutions = allowConcurrentExecutions;
        _onError = onError;
    }

    public event EventHandler? CanExecuteChanged;

    public bool IsExecuting => Volatile.Read(ref _isExecuting) == 1;

    public bool CanExecute(object? parameter) =>
        (_allowConcurrentExecutions || !IsExecuting) && (_canExecute?.Invoke(parameter) ?? true);

    public async void Execute(object? parameter) => await ExecuteAsync(parameter);

    public async Task ExecuteAsync(object? parameter = null)
    {
        if (_canExecute is not null && !_canExecute(parameter))
        {
            return;
        }

        if (!_allowConcurrentExecutions)
        {
            if (Interlocked.CompareExchange(ref _isExecuting, 1, 0) != 0)
            {
                return;
            }

            NotifyCanExecuteChanged();
        }

        try
        {
            await _executeAsync(parameter);
        }
        catch (OperationCanceledException)
        {
            // Cancelamento esperado de operação assíncrona.
        }
        catch (Exception ex)
        {
            _onError?.Invoke(ex);
        }
        finally
        {
            if (!_allowConcurrentExecutions)
            {
                Interlocked.Exchange(ref _isExecuting, 0);
                NotifyCanExecuteChanged();
            }
        }
    }

    public void NotifyCanExecuteChanged()
    {
        if (CanExecuteChanged is not { } handler)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            handler.Invoke(this, EventArgs.Empty);
        }
        else
        {
            Dispatcher.UIThread.Post(() => handler.Invoke(this, EventArgs.Empty));
        }
    }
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
        Func<AuditTimelineItemViewModel, AuditVerdict, Task> onEvaluateAsync)
    {
        Entry = entry;
        _verdict = initialVerdict;

        MarkCorrectCommand = new AsyncRelayCommand(() => onEvaluateAsync(this, AuditVerdict.Correct));
        MarkIncorrectCommand = new AsyncRelayCommand(() => onEvaluateAsync(this, AuditVerdict.Incorrect));
        MarkMissedCommand = new AsyncRelayCommand(() => onEvaluateAsync(this, AuditVerdict.Missed));
        ClearVerdictCommand = new AsyncRelayCommand(() => onEvaluateAsync(this, AuditVerdict.Unreviewed));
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
        AuditEventKind.SongSearch => "BUSCA",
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
        AuditEventKind.SongSearch => $"{Entry.ActionLabel}{(string.IsNullOrWhiteSpace(Entry.SongTitle) ? string.Empty : $" · {Entry.SongTitle}")} · “{Entry.TranscriptFull}”",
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

public sealed partial class MainWindowViewModel : ObservableObject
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
    private readonly SqliteSongTransitionStore _transitionStore = new();
    private readonly EventAuditRecorder _auditRecorder;
    private readonly LiveProjectionRunner _runner;
    private readonly ServiceModeRouter _modeRouter;
    private readonly NativeWhisperSession _whisperSession = new();
    private bool _isLoadingSettings;

    private CancellationTokenSource? _simCts;
    private CancellationTokenSource? _audioCts;
    private CancellationTokenSource? _holyricsPollCts;
    private bool _isHolyricsConnected;
    private bool _isDemoSongLoaded;
    private bool _isSimulationActive;
    private string _activeRawLyrics = string.Empty;
    private string _activeBridgeMode = string.Empty;
    private double _vuPercent;

    private int _selectedTabIndex;
    private int _selectedCultoMode;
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
    private string _auditLogDirectory = string.Empty;
    private string _transitionMemorySummary = "Banco SQLite local (lyricmind.db): nenhuma transição aprendida ainda.";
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

        // Pré-aquece em background o catálogo GZip da Bíblia Livre para eliminar latência no 1º versículo do culto.
        _bibleConsultationProvider.WarmupInBackground();

        _holyrics = new HolyricsClient(_httpClient, _holyricsUrl, _holyricsToken, shadowMode: true);
        _biblePreviewService = new BiblePreviewService(_bibleTextProvider, _bibleConsultationProvider);
        // `_bibleConsultationProvider` é passado ao `_runner` como fallback opcional para:
        // (1) rastrear leitura falada (Auto-avanço F9) e (2) fornecer a contagem estrutural de versículos do capítulo
        // quando não há JSON local exato da versão — preservando sempre a versão projetada enviada ao Holyrics.
        _runner = new LiveProjectionRunner(
            _holyrics,
            options: new AgenteMultimidia.Core.Alignment.SlideTrackerOptions
            {
                EnableAnticipation = !_exactMode,
                CooldownSeconds = 1.25
            },
            bibleTextProvider: _bibleTextProvider,
            bibleReadingFallbackProvider: _bibleConsultationProvider,
            transitionMemoryStore: _transitionStore);
        _modeRouter = new ServiceModeRouter(_runner);
        _songDiscovery = new SongDiscoveryService(_holyrics);

        HardwareRecommendation hw = HardwareAdvisor.Evaluate();
        HardwareSummary = hw.Summary;

        SelectTabCommand = new RelayCommand(p =>
        {
            if (p is string s && int.TryParse(s, out int idx))
            {
                SelectedTabIndex = idx;
            }
        });
        SelectCultoModeCommand = new RelayCommand(p =>
        {
            if (p is string s && int.TryParse(s, out int mode))
            {
                SelectedCultoMode = mode;
            }
        });
        StagePrevCommand = new AsyncRelayCommand(() =>
            IsSermonMode ? StepBibleVerseAsync(-1) : GoToSlideManualAsync(_currentSlideIndex - 1), onError: ReportCommandError);
        StageNextCommand = new AsyncRelayCommand(() =>
            IsSermonMode ? StepBibleVerseAsync(1) : GoToSlideManualAsync(_currentSlideIndex + 1), onError: ReportCommandError);
        SelectSetupSectionCommand = new RelayCommand(p =>
        {
            if (p is string s && int.TryParse(s, out int idx))
            {
                SelectedSetupSection = idx;
            }
        });
        ToggleShadowCommand = new AsyncRelayCommand(ToggleShadowAsync, onError: ReportCommandError);
        TogglePauseCommand = new RelayCommand(TogglePause);
        ToggleHideTextCommand = new AsyncRelayCommand(ToggleHideTextAsync, onError: ReportCommandError);
        PrevSlideCommand = new AsyncRelayCommand(() => GoToSlideManualAsync(_currentSlideIndex - 1), onError: ReportCommandError);
        NextSlideCommand = new AsyncRelayCommand(() => GoToSlideManualAsync(_currentSlideIndex + 1), onError: ReportCommandError);
        ChorusCommand = new RelayCommand(JumpToChorus);
        SelectSlideCommand = new AsyncRelayCommand(p =>
            p is SlideItemViewModel item ? GoToSlideManualAsync(item.Slide.Index) : Task.CompletedTask, onError: ReportCommandError);

        ToggleMicCommand = new AsyncRelayCommand(() => ToggleNativeSessionAsync("mic"), allowConcurrentExecutions: true, onError: ReportCommandError);
        InitializeReplayCommands();
        RefreshAudioDevicesCommand = new RelayCommand(RefreshAudioDevices);
        RefreshWavFilesCommand = new RelayCommand(RefreshWavFiles);
        LoadSelectedDemoSongCommand = new RelayCommand(LoadSelectedPreset);
        ClearDemoSongCommand = new RelayCommand(ClearLoadedSong);
        SimulateCommand = new AsyncRelayCommand(RunSimulationAsync, allowConcurrentExecutions: true, onError: ReportCommandError);
        SearchHolyricsSongsCommand = new AsyncRelayCommand(SearchHolyricsSongsAsync, onError: ReportCommandError);
        SelectHolyricsSongCommand = new AsyncRelayCommand(p =>
            p is HolyricsSongSummary song ? OpenHolyricsSongAsync(song) : Task.CompletedTask, onError: ReportCommandError);
        JumpManualBibleCommand = new AsyncRelayCommand(JumpManualBibleAsync, onError: ReportCommandError);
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

        ParseBibleCommand = new AsyncRelayCommand(ParseBibleInputAsync, onError: ReportCommandError);
        TestBibleCommand = new AsyncRelayCommand(TestBibleInputAsync, onError: ReportCommandError);
        SelectUsedVerseCommand = new RelayCommand(p =>
        {
            if (p is UsedBibleVerseItem item)
            {
                SelectUsedVerse(item);
            }
        });
        ProjectBibleCommand = new AsyncRelayCommand(ProjectLastBibleAsync, onError: ReportCommandError);
        PrevBibleVerseCommand = new AsyncRelayCommand(() => StepBibleVerseAsync(-1), onError: ReportCommandError);
        NextBibleVerseCommand = new AsyncRelayCommand(() => StepBibleVerseAsync(1), onError: ReportCommandError);
        TestHolyricsCommand = new AsyncRelayCommand(TestHolyricsAsync, onError: ReportCommandError);
        SyncHolyricsCommand = new AsyncRelayCommand(() => SyncFromHolyricsAsync(showFeedback: true), onError: ReportCommandError);
        SaveSettingsCommand = new AsyncRelayCommand(SaveSettingsAsync, onError: ReportCommandError);
        ToggleSystemThemeCommand = new RelayCommand(ToggleSystemTheme);
        StartNewEventCommand = new AsyncRelayCommand(StartNewEventAsync, onError: ReportCommandError);
        RefreshAuditReportCommand = new AsyncRelayCommand(RefreshAuditEventsAsync, onError: ReportCommandError);
        DeleteSelectedEventCommand = new AsyncRelayCommand(DeleteSelectedEventAsync, onError: ReportCommandError);
        DeleteAllEventsCommand = new AsyncRelayCommand(DeleteAllEventsAsync, onError: ReportCommandError);
        ApplyAuditLogDirectoryCommand = new AsyncRelayCommand(ApplyAuditLogDirectoryAsync, onError: ReportCommandError);
        ClearCurrentSongLearningCommand = new AsyncRelayCommand(ClearCurrentSongLearningAsync, onError: ReportCommandError);
        ClearAllLearningCommand = new AsyncRelayCommand(ClearAllLearningAsync, onError: ReportCommandError);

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

    /// <summary>
    /// Pergunta ao operador antes de uma ação irreversível (título, mensagem, texto do botão).
    /// A janela fornece a implementação; sem ela, nada é apagado.
    /// </summary>
    public Func<string, string, string, Task<bool>>? ConfirmAsync { get; set; }

    private Task<bool> ConfirmDestructiveAsync(string title, string message, string actionLabel) =>
        ConfirmAsync?.Invoke(title, message, actionLabel) ?? Task.FromResult(false);

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            if (SetField(ref _selectedTabIndex, Math.Clamp(value, 0, 1)))
            {
                if (_selectedTabIndex == 1)
                {
                    _ = RefreshAuditEventsAsync();
                }

                RaiseTabPropertiesChanged();
            }
        }
    }

    public int SelectedCultoMode
    {
        get => _selectedCultoMode;
        set
        {
            int clamped = Math.Clamp(value, 0, 1);
            int previous = _selectedCultoMode;
            if (SetField(ref _selectedCultoMode, clamped))
            {
                if (clamped == 0)
                {
                    _modeRouter.SetManualPhase(ServicePhase.Worship);
                    if (previous == 1)
                    {
                        _ = _auditRecorder.RecordModeSwitchAsync(
                            null, "Sermon", "Worship", AuditEventOrigin.Manual, ShadowMode, AuditActionOutcome.Observed, detail: "Modo Louvor selecionado manualmente");
                    }
                }
                else
                {
                    _modeRouter.SetManualPhase(ServicePhase.Sermon);
                    if (previous == 0)
                    {
                        _ = _auditRecorder.RecordModeSwitchAsync(
                            null, "Worship", "Sermon", AuditEventOrigin.Manual, ShadowMode, AuditActionOutcome.Observed, detail: "Modo Palavra selecionado manualmente");
                    }
                }

                RaiseCultoModePropertiesChanged();
            }
        }
    }

    private void ApplyCultoModeUiOnly(int mode)
    {
        int clamped = Math.Clamp(mode, 0, 1);
        if (SetField(ref _selectedCultoMode, clamped, nameof(SelectedCultoMode)))
        {
            RaiseCultoModePropertiesChanged();
        }
    }

    private void RaiseTabPropertiesChanged()
    {
        RaisePropertyChanged(nameof(IsCultoTab));
        RaisePropertyChanged(nameof(IsSetupTab));
        RaisePropertyChanged(nameof(IsWorshipTab));
        RaisePropertyChanged(nameof(IsSermonTab));
        RaisePropertyChanged(nameof(CultoTabBg));
        RaisePropertyChanged(nameof(SetupTabBg));
        RaisePropertyChanged(nameof(CultoTabFg));
        RaisePropertyChanged(nameof(SetupTabFg));
    }

    private void RaiseCultoModePropertiesChanged()
    {
        RaisePropertyChanged(nameof(IsWorshipMode));
        RaisePropertyChanged(nameof(IsSermonMode));
        RaisePropertyChanged(nameof(IsWorshipTab));
        RaisePropertyChanged(nameof(IsSermonTab));
        RaisePropertyChanged(nameof(WorshipModeBg));
        RaisePropertyChanged(nameof(SermonModeBg));
        RaisePropertyChanged(nameof(WorshipModeFg));
        RaisePropertyChanged(nameof(SermonModeFg));
        RaisePropertyChanged(nameof(ActiveModeBadgeText));
        RaisePropertyChanged(nameof(ActiveModeBadgeColor));
        RaisePropertyChanged(nameof(StagePrevLabel));
        RaisePropertyChanged(nameof(StageNextLabel));
        RaisePropertyChanged(nameof(StageNextHeader));
        RaisePropertyChanged(nameof(StageCurrentMeta));
        RaisePropertyChanged(nameof(StageNextMeta));
        RaisePropertyChanged(nameof(StageHiddenOverlayText));
        RaisePropertyChanged(nameof(StageHiddenSubtext));
        RaisePropertyChanged(nameof(StageStatusReason));
        RaisePropertyChanged(nameof(StageBadgeLabel));
        RaiseTestMonitorPropertiesChanged();
    }

    public bool IsCultoTab => _selectedTabIndex == 0;
    public bool IsSetupTab => _selectedTabIndex == 1;
    public bool IsWorshipMode => _selectedCultoMode == 0;
    public bool IsSermonMode => _selectedCultoMode == 1;
    public bool IsWorshipTab => IsCultoTab && IsWorshipMode;
    public bool IsSermonTab => IsCultoTab && IsSermonMode;
    public string CultoTabBg => IsCultoTab ? "#2563EB" : "Transparent";
    public string SetupTabBg => IsSetupTab ? "#2563EB" : "Transparent";
    public string CultoTabFg => IsCultoTab ? "#FFFFFF" : "#64748B";
    public string SetupTabFg => IsSetupTab ? "#FFFFFF" : "#64748B";
    public string WorshipModeBg => IsWorshipMode ? "#10B981" : "Transparent";
    public string SermonModeBg => IsSermonMode ? "#8B5CF6" : "Transparent";
    public string WorshipModeFg => IsWorshipMode ? "#FFFFFF" : "#94A3B8";
    public string SermonModeFg => IsSermonMode ? "#FFFFFF" : "#94A3B8";
    public string ActiveModeBadgeText => IsSermonMode ? "PALAVRA" : "LOUVOR";
    public string ActiveModeBadgeColor => IsSermonMode ? "#A78BFA" : "#10B981";
    public string StagePrevLabel => IsSermonMode ? "← Verso ant." : "← Anterior";
    public string StageNextLabel => IsSermonMode ? "Verso próx. →" : "Próximo →";
    public string StageNextHeader => IsSermonMode ? "PRÓXIMO VERSÍCULO" : "PRÓXIMO SLIDE";
    public string StageCurrentMeta => IsSermonMode ? SelectedBibleVersion : CurrentSlideMeta;
    public string StageNextMeta => IsSermonMode ? BibleContextText : NextSlideMeta;
    public string StageHiddenOverlayText => IsSermonMode
        ? BibleHiddenOverlayText
        : (_runner.IsInLostSyncRecovery ? "F9 · BUSCANDO SLIDE" : "TEXTO OCULTO (F9)");
    public string StageHiddenSubtext => IsSermonMode
        ? BibleHiddenSubtext
        : (_runner.IsInLostSyncRecovery
            ? "Descompasso detectado — procurando o slide correto automaticamente"
            : "Instrumental · mantendo posição do slide");
    public string StageStatusReason => IsSermonMode ? BibleStatusMessage : DecisionReason;
    public string StageBadgeLabel => IsSermonMode ? BibleContextText : DecisionLabel;
    public string EmptySessionSongsText => _isHolyricsConnected
        ? "Nenhuma música aberta ainda nesta sessão."
        : "Conecte o Holyrics para listar o repertório da sessão.";
    public bool HasUsedBibleVerses => UsedBibleVerses.Count > 0;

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
        RaisePropertyChanged(nameof(StageHiddenOverlayText));
        RaisePropertyChanged(nameof(StageHiddenSubtext));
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
            if (!value && !_isLoadingSettings && !_isHolyricsConnected)
            {
                const string msg = "Conecte o Holyrics em Setup antes de ativar o modo AO VIVO.";
                DecisionReason = msg;
                BibleStatusMessage = msg;
                SetupMessage = msg;
                return;
            }

            if (SetField(ref _shadowMode, value))
            {
                _holyrics.ShadowMode = value;
                foreach (SlideItemViewModel item in Slides)
                {
                    item.ShadowMode = value;
                }

                RaisePropertyChanged(nameof(ShadowButtonText));
                RaisePropertyChanged(nameof(ShadowButtonBg));
                RaisePropertyChanged(nameof(ShadowButtonToolTip));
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
    public string ShadowButtonToolTip => !IsHolyricsConnected
        ? "Modo AO VIVO bloqueado enquanto o Holyrics estiver desconectado. Conecte em Setup → Conexões & Áudio."
        : (ShadowMode
            ? "SHADOW MODE ativo (nenhum comando é enviado). Clique ou use Cmd/Ctrl+Shift+S para entrar AO VIVO."
            : "AO VIVO (controlando Holyrics). Clique ou use Cmd/Ctrl+Shift+S para voltar ao SHADOW MODE.");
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
    public string MicButtonBg => IsMicActive ? "#2BEF4444" : "#1F3B82F6";
    public string MicButtonBorder => IsMicActive ? "#EF4444" : "#3B82F6";
    public string AudioLedColor => IsMicActive ? "#10B981" : "#64748B";

    public string SongTitle { get => _songTitle; private set => SetField(ref _songTitle, value); }
    public bool HasLoadedSong => Slides.Count > 0;
    public bool IsHolyricsConnected => _isHolyricsConnected;
    public string EmptyWorshipStateText => _isHolyricsConnected
        ? "Holyrics conectado · abra uma música no Holyrics ou ative o áudio para identificá-la pelo canto."
        : "Holyrics não conectado · configure IP e token em Setup → Conexões & Áudio.";
    public string CurrentSlideText => Slides.Count > 0 ? Slides[_currentSlideIndex].Text : string.Empty;
    public string CurrentSlideMeta => Slides.Count > 0 ? $"{Slides[_currentSlideIndex].Header} ({_currentSlideIndex + 1}/{Slides.Count})" : string.Empty;
    public string NextSlideText => Slides.Count > 1 ? Slides[(_currentSlideIndex + 1) % Slides.Count].Text : string.Empty;
    public string NextSlideMeta => Slides.Count > 1 ? $"{Slides[(_currentSlideIndex + 1) % Slides.Count].Header} ({((_currentSlideIndex + 1) % Slides.Count) + 1}/{Slides.Count})" : string.Empty;
    public string WorshipSearchQuery { get => _worshipSearchQuery; set => SetField(ref _worshipSearchQuery, value ?? string.Empty); }
    public string WorshipSearchStatus { get => _worshipSearchStatus; private set => SetField(ref _worshipSearchStatus, value); }
    public bool HasWorshipSearchResults => HolyricsSearchResults.Count > 0;
    public bool HasSessionSongs => SessionSongs.Count > 0;
    public bool HasWorshipSearchStatus => !string.IsNullOrWhiteSpace(_worshipSearchStatus);

    public string TranscriptLine { get => _transcriptLine; private set => SetField(ref _transcriptLine, value); }
    public string DecisionLabel
    {
        get => _decisionLabel;
        private set
        {
            if (SetField(ref _decisionLabel, value))
            {
                RaisePropertyChanged(nameof(StageBadgeLabel));
            }
        }
    }
    public string DecisionReason
    {
        get => _decisionReason;
        private set
        {
            if (SetField(ref _decisionReason, value))
            {
                RaisePropertyChanged(nameof(StageStatusReason));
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
                RaisePropertyChanged(nameof(StageStatusReason));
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
    public string BibleContextText
    {
        get => _bibleContextText;
        private set
        {
            if (SetField(ref _bibleContextText, value))
            {
                RaisePropertyChanged(nameof(StageNextMeta));
                RaisePropertyChanged(nameof(StageBadgeLabel));
            }
        }
    }

    public string HolyricsUrl { get => _holyricsUrl; set => SetField(ref _holyricsUrl, value ?? string.Empty); }
    public string HolyricsToken { get => _holyricsToken; set => SetField(ref _holyricsToken, value ?? string.Empty); }
    public string SelectedBibleVersion
    {
        get => _selectedBibleVersion;
        set
        {
            if (SetField(ref _selectedBibleVersion, value) && !string.IsNullOrWhiteSpace(value))
            {
                RaisePropertyChanged(nameof(StageCurrentMeta));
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
    public string AuditLogDirectory { get => _auditLogDirectory; set => SetField(ref _auditLogDirectory, value ?? string.Empty); }
    public string TransitionMemorySummary { get => _transitionMemorySummary; private set => SetField(ref _transitionMemorySummary, value); }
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
    public ICommand SelectCultoModeCommand { get; }
    public ICommand StagePrevCommand { get; }
    public ICommand StageNextCommand { get; }
    public ICommand SelectSetupSectionCommand { get; }
    public ICommand ToggleShadowCommand { get; }
    public ICommand TogglePauseCommand { get; }
    public ICommand ToggleHideTextCommand { get; }
    public ICommand PrevSlideCommand { get; }
    public ICommand NextSlideCommand { get; }
    public ICommand ChorusCommand { get; }
    public ICommand SelectSlideCommand { get; }
    public ICommand ToggleMicCommand { get; }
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
    public ICommand DeleteAllEventsCommand { get; }
    public ICommand ApplyAuditLogDirectoryCommand { get; }
    public ICommand ClearCurrentSongLearningCommand { get; }
    public ICommand ClearAllLearningCommand { get; }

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
        _holyricsSyncGate.Dispose();
        _biblePreviewService.Dispose();
        // Limite de segurança: a janela nunca fica presa se o motor não responder.
        _whisperSession.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(8));
        _httpClient.Dispose();
    }

    private string SanitizeForUi(string? message) =>
        HolyricsClient.SanitizeMessage(message ?? string.Empty, _holyricsToken);

    private void LoadSelectedPreset()
    {
        _isDemoSongLoaded = true;
        ResetHolyricsSyncCache();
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
        ResetHolyricsSyncCache();
        _modeRouter.ClearRetainedHolyricsSong();
        SongTitle = _isHolyricsConnected ? "Nenhuma música aberta no Holyrics" : "Holyrics não conectado";
        UpdateCurrentSlide(0);
        TestLabStatusMessage = "Música demo limpa. Aba Louvor pronta para conexão com o Holyrics.";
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
        _runner.IsOfflineTestSession = _isDemoSongLoaded;
        _runner.LoadSong(song, remoteIndexesReliable: false);
        if (!_isDemoSongLoaded)
        {
            _ = _runner.LoadLearnedTransitionPriorsAsync();
        }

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
        RaisePropertyChanged(nameof(StageCurrentMeta));
        RaisePropertyChanged(nameof(StageNextMeta));
        RaiseTestMonitorPropertiesChanged();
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

    /// <summary>
    /// Alterna SHADOW / AO VIVO. Ao entrar AO VIVO, troca o estado simulado pelo que o Holyrics realmente exibe.
    /// </summary>
    private async Task ToggleShadowAsync()
    {
        if (!ShadowMode)
        {
            ShadowMode = true;
            return;
        }

        if (!IsHolyricsConnected)
        {
            ShowStatusEverywhere("Conecte o Holyrics em Setup antes de ativar o modo AO VIVO.");
            return;
        }

        await DiscardShadowOnlySongAsync();
        try
        {
            await _runner.EnterLiveModeAsync();
        }
        catch (HttpRequestException ex)
        {
            ShowStatusEverywhere($"Continua em SHADOW: não foi possível ler o estado do Holyrics. {SanitizeForUi(ex.Message)}");
            return;
        }

        ShadowMode = false;
        if (ShadowMode)
        {
            // A conexão caiu durante a leitura: o controlador volta a acompanhar o que a tela mostra.
            _holyrics.ShadowMode = true;
            return;
        }

        IsTextHidden = _runner.IsTextHidden;
        RaiseBibleStagedPropertiesChanged();
        if (_runner.Tracker is { } tracker && Slides.Count > 0)
        {
            UpdateCurrentSlide(tracker.CurrentIndex);
        }

        DecisionLabel = IsTextHidden ? "F9 OCULTO" : "AO VIVO";
        DecisionReason = _runner.IsTextHiddenKnown
            ? "AO VIVO: posição e F9 lidos do Holyrics."
            : "AO VIVO, mas sem ler o F9: libere a permissão GetF9 no token e confira se o texto está visível.";
    }

    private void ShowStatusEverywhere(string message)
    {
        DecisionReason = message;
        BibleStatusMessage = message;
        SetupMessage = message;
    }

    /// <summary>
    /// Destino das falhas que nenhum comando tratou: aparecem na tela e ficam no log do evento.
    /// </summary>
    private void ReportCommandError(Exception exception) => ReportUnexpectedError(exception, AuditEventOrigin.Manual);

    private void ReportUnexpectedError(Exception exception, AuditEventOrigin origin, double? sessionSeconds = null)
    {
        string safe = SanitizeForUi(exception.Message);
        DecisionLabel = "ERRO";
        ShowStatusEverywhere($"Erro inesperado: {safe}");
        _ = _auditRecorder.RecordFailureAsync(
            null,
            AuditEventKind.ControlState,
            origin,
            _modeRouter.CurrentPhase.ToString(),
            ShadowMode,
            exception.GetType().Name,
            safe,
            sessionSeconds);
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
            string safe = SanitizeForUi(ex.Message);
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
            string safe = SanitizeForUi(ex.Message);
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
}
