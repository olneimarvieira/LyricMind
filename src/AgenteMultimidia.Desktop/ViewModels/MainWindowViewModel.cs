using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using AgenteMultimidia.Core.Bible;
using AgenteMultimidia.Core.Discovery;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Core.Orchestration;
using AgenteMultimidia.Infrastructure.Audio;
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
        "Romanos, Coríntios, Gálatas, Efésios, Filipenses, Colossenses, Timóteo, Hebreus, Tiago, Pedro, Apocalipse, " +
        "capítulo, versículo, verso, NVI, ARA, ACF.";

    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(2.5) };
    private readonly HolyricsClient _holyrics;
    private readonly JsonSettingsStore _settingsStore = new();
    private readonly LiveProjectionRunner _runner;
    private readonly BibleReferenceParser _bibleParser = new();
    private readonly NativeWhisperSession _whisperSession = new();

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
    private string _nextBibleHint = "Aguardando próxima referência ou versículo seguinte";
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

    public MainWindowViewModel()
    {
        _holyrics = new HolyricsClient(_httpClient, _holyricsUrl, _holyricsToken, shadowMode: true);
        _runner = new LiveProjectionRunner(_holyrics);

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

        ParseBibleCommand = new RelayCommand(ParseBibleInput);
        ProjectBibleCommand = new RelayCommand(() => _ = ProjectLastBibleAsync());
        PrevBibleVerseCommand = new RelayCommand(() => _ = StepBibleVerseAsync(-1));
        NextBibleVerseCommand = new RelayCommand(() => _ = StepBibleVerseAsync(1));
        TestHolyricsCommand = new RelayCommand(() => _ = TestHolyricsAsync());
        SyncHolyricsCommand = new RelayCommand(() => _ = SyncFromHolyricsAsync(showFeedback: true));
        SaveSettingsCommand = new RelayCommand(() => _ = SaveSettingsAsync());

        RefreshAudioDevices();
        LoadLyrics(SundaySongTitle, SundayLyrics);
        _ = LoadSettingsAsync();
    }

    public ObservableCollection<SlideItemViewModel> Slides { get; } = [];
    public ObservableCollection<string> BibleLog { get; } = [];
    public ObservableCollection<string> AudioSources { get; } = [];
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
            if (SetField(ref _selectedTabIndex, value))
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
        }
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
                }
            }
        }
    }

    public string BibleInput { get => _bibleInput; set => SetField(ref _bibleInput, value); }
    public string DetectedReferenceText { get => _detectedReferenceText; private set => SetField(ref _detectedReferenceText, value); }
    public string NextBibleHint { get => _nextBibleHint; private set => SetField(ref _nextBibleHint, value); }
    public string BibleContextText { get => _bibleContextText; private set => SetField(ref _bibleContextText, value); }

    public string HolyricsUrl { get => _holyricsUrl; set => SetField(ref _holyricsUrl, value); }
    public string HolyricsToken { get => _holyricsToken; set => SetField(ref _holyricsToken, value); }
    public string SelectedBibleVersion { get => _selectedBibleVersion; set => SetField(ref _selectedBibleVersion, value); }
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

    public void Shutdown()
    {
        StopAudioSession();
        StopHolyricsPolling();
        _simCts?.Cancel();
        _simCts?.Dispose();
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
                        promptProvider: () => IsSermonTab ? BiblePrompt : _activeRawLyrics,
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
                        }
                    }
                    catch (HttpRequestException ex)
                    {
                        DecisionReason = $"Erro HTTP Holyrics (F9): {ex.Message}";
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

                if (IsSermonTab && !string.IsNullOrWhiteSpace(ev.FullText ?? ev.Text))
                {
                    ProcessBibleText(ev.FullText ?? ev.Text!, ev.TimestampSeconds);
                    break;
                }

                if (IsPaused || string.IsNullOrWhiteSpace(ev.Text))
                {
                    break;
                }

                try
                {
                    AlignmentDecision? decision = await _runner.OnTranscriptAsync(
                        new TranscriptChunk(ev.Text, ev.TimestampSeconds));
                    if (decision is not null)
                    {
                        DecisionLabel = decision.Action.ToString().ToUpperInvariant();
                        ConfidencePercent = Math.Round(decision.Confidence * 100, 0);
                        DecisionReason = decision.Reason;
                        IsTextHidden = _runner.IsTextHidden;
                        if (decision.Action != AlignmentAction.Hold)
                        {
                            UpdateCurrentSlide(decision.TargetIndex);
                        }
                    }
                }
                catch (HttpRequestException ex)
                {
                    DecisionReason = $"Erro HTTP Holyrics: {ex.Message}";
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
            DecisionLabel = "HOLD";
            DecisionReason = "Automação retomada com janela limpa.";
        }
        else
        {
            _simCts?.Cancel();
            _runner.Pause();
            IsPaused = true;
            DecisionLabel = "PAUSED";
            ConfidencePercent = 0;
            DecisionReason = "Kill-switch ativo: nenhum comando é enviado ao Holyrics.";
        }
    }

    private async Task ToggleHideTextAsync()
    {
        bool next = !IsTextHidden;
        IsTextHidden = next;
        DecisionLabel = next ? "F9 OCULTO" : "VISÍVEL";
        DecisionReason = next
            ? "Texto ocultado manualmente (F9) sem sair do slide atual."
            : "Texto reexibido (F9).";
        try
        {
            await _runner.SetTextHiddenAsync(next);
        }
        catch (HttpRequestException ex)
        {
            DecisionReason = $"Erro HTTP Holyrics (F9): {ex.Message}";
        }
    }

    private async Task GoToSlideManualAsync(int index)
    {
        if (Slides.Count == 0)
        {
            return;
        }

        int clamped = Math.Clamp(index, 0, Slides.Count - 1);
        UpdateCurrentSlide(clamped);
        IsTextHidden = false;
        DecisionLabel = "MANUAL";
        ConfidencePercent = 100;
        DecisionReason = $"Slide {clamped + 1} selecionado manualmente.";
        try
        {
            await _runner.SyncManualSlideAsync(clamped);
        }
        catch (HttpRequestException ex)
        {
            DecisionReason = $"Erro ao enviar ao Holyrics: {ex.Message}";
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

    private void ParseBibleInput()
    {
        _bibleClock += 10.0;
        ProcessBibleText(BibleInput, _bibleClock);
    }

    private void ProcessBibleText(string text, double timestampSeconds)
    {
        BibleReference? reference = _bibleParser.Parse(text, timestampSeconds);
        BibleContextText = _bibleParser.LastBook is not null
            ? $"Memória ativa: {_bibleParser.LastBook} {_bibleParser.LastChapter}"
            : "Memória: vazia";

        if (reference is null)
        {
            BibleLog.Insert(0, $"Ignorado: “{text}”");
            return;
        }

        _lastReference = reference with { Version = SelectedBibleVersion };
        string tag = reference.ResolvedFromContext ? " (via memória)" : string.Empty;
        DetectedReferenceText = $"{_lastReference.Formatted} · {_lastReference.Version}{tag}";
        NextBibleHint = $"{_lastReference.Book} {_lastReference.Chapter}:{(_lastReference.VerseEnd ?? _lastReference.VerseStart) + 1} · {_lastReference.Version}";
        BibleLog.Insert(0, $"Detectado: {DetectedReferenceText}");
    }

    private async Task StepBibleVerseAsync(int delta)
    {
        if (_lastReference is null)
        {
            return;
        }

        int nextVerse = Math.Max(1, _lastReference.VerseStart + delta);
        _lastReference = _lastReference with { VerseStart = nextVerse, VerseEnd = null, Version = SelectedBibleVersion };
        DetectedReferenceText = $"{_lastReference.Formatted} · {_lastReference.Version}";
        NextBibleHint = $"{_lastReference.Book} {_lastReference.Chapter}:{nextVerse + 1} · {_lastReference.Version}";
        await ProjectLastBibleAsync();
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

        try
        {
            await _holyrics.ShowVerseAsync(_lastReference);
            BibleLog.Insert(0, ShadowMode
                ? $"[SHADOW] Projetaria {_lastReference.Formatted}"
                : $"Projetado no Holyrics: {_lastReference.Formatted}");
        }
        catch (HttpRequestException ex)
        {
            BibleLog.Insert(0, $"Erro Holyrics: {ex.Message}");
        }
    }

    private async Task TestHolyricsAsync()
    {
        _holyrics.Configure(HolyricsUrl, HolyricsToken);
        ConnectionStatus = "Testando...";
        bool ok = await _holyrics.TestConnectionAsync();
        _isHolyricsConnected = ok;
        ConnectionStatus = ok ? "Conectado ✓" : "Falha na conexão";
        if (ok)
        {
            SetupMessage = "Conexão com o Holyrics API Server confirmada! Sincronização automática ativada.";
            StartHolyricsPolling();
            await SyncFromHolyricsAsync(showFeedback: false);
        }
        else
        {
            StopHolyricsPolling();
            SetupMessage = "Não foi possível conectar. Confira IP, porta, token e firewall do PC Windows.";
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
            HolyricsPresentationInfo? info = await _holyrics.GetCurrentPresentationAsync().ConfigureAwait(false);
            if (info is null)
            {
                if (showFeedback)
                {
                    Dispatcher.UIThread.Post(() =>
                        DecisionReason = "Holyrics respondeu, mas nenhuma apresentação está aberta no momento.");
                }

                return;
            }

            Song? song = info.InlineSong;
            if (song is null && !string.IsNullOrWhiteSpace(info.Id))
            {
                song = await _holyrics.GetSongAsync(info.Id).ConfigureAwait(false);
            }

            if (song is null || song.Items.Count == 0)
            {
                if (showFeedback)
                {
                    Dispatcher.UIThread.Post(() =>
                        DecisionReason = $"Apresentação ativa no Holyrics ({info.Title ?? info.Type ?? "sem letra"}) sem slides de música.");
                }

                return;
            }

            bool isNewSong = !string.Equals(_lastSyncedHolyricsSongId, song.Id, StringComparison.Ordinal);
            _lastSyncedHolyricsSongId = song.Id;

            Dispatcher.UIThread.Post(() =>
            {
                _isHolyricsConnected = true;
                ConnectionStatus = "Conectado ✓";

                if (isNewSong || showFeedback)
                {
                    _activeRawLyrics = string.Join("\n\n", song.Items.Select(s => s.Text));
                    _runner.LoadSong(song);
                    SongTitle = $"{song.Title} (Holyrics)";
                    Slides.Clear();
                    foreach (Slide s in song.Items)
                    {
                        Slides.Add(new SlideItemViewModel(s) { ShadowMode = ShadowMode });
                    }

                    int idx = info.SlideIndex is int si ? Math.Clamp(si, 0, song.Items.Count - 1) : 0;
                    UpdateCurrentSlide(idx);
                    DecisionReason = $"Música sincronizada do Holyrics: {song.Title} ({song.Items.Count} slides).";
                }
            });
        }
        catch (Exception ex) when (showFeedback)
        {
            Dispatcher.UIThread.Post(() =>
                DecisionReason = $"Não foi possível sincronizar do Holyrics: {ex.Message}");
        }
    }

    private async Task LoadSettingsAsync()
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

        _holyrics.Configure(HolyricsUrl, HolyricsToken);
    }

    private async Task SaveSettingsAsync()
    {
        AppSettings settings = new()
        {
            HolyricsBaseUrl = HolyricsUrl.Trim(),
            HolyricsToken = HolyricsToken.Trim(),
            DefaultBibleVersion = SelectedBibleVersion,
            AudioDeviceName = SelectedAudioSource,
            StartInShadowMode = ShadowMode,
            Theme = SelectedTheme
        };
        await _settingsStore.SaveAsync(settings);
        _holyrics.Configure(settings.HolyricsBaseUrl, settings.HolyricsToken);
        SetupMessage = "Configurações salvas localmente ✓";
    }
}
