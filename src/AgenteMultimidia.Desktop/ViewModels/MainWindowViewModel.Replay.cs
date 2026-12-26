using System.Windows.Input;
using AgenteMultimidia.Infrastructure.Audio;
using AgenteMultimidia.Infrastructure.Stt;
using Avalonia.Threading;

namespace AgenteMultimidia.Desktop.ViewModels;

/// <summary>Player de áudios de teste do Laboratório (Setup → Testes &amp; Simulação).</summary>
public sealed partial class MainWindowViewModel
{
    private const double ReplaySkipSeconds = 10;
    private const string BundledSampleName = "sample.wav";

    private AudioReplay? _replay;
    private DispatcherTimer? _replayTimer;
    private double _replayPositionSeconds;
    private double _replayDurationSeconds;
    private bool _isRefreshingWavFiles;
    private bool _isImportingAudio;

    /// <summary>Seletor de arquivos fornecido pela janela.</summary>
    public Func<Task<IReadOnlyList<string>>>? PickAudioFilesAsync { get; set; }

    public ICommand ReplayPlayPauseCommand { get; private set; } = null!;
    public ICommand ReplayStopCommand { get; private set; } = null!;
    public ICommand ReplayBackCommand { get; private set; } = null!;
    public ICommand ReplayForwardCommand { get; private set; } = null!;
    public ICommand AddAudioFilesCommand { get; private set; } = null!;
    public ICommand RemoveAudioFileCommand { get; private set; } = null!;

    public WavFileOption? SelectedWavFile
    {
        get => _selectedWavFile;
        set
        {
            // Ao recarregar a lista, o ComboBox zera a seleção por um instante; isso não pode parar o áudio.
            if (_isRefreshingWavFiles)
            {
                return;
            }

            SelectWavFile(value);
        }
    }

    public bool IsReplayPlaying => IsRealServiceActive && _replay?.IsPlaying != false;
    public bool CanControlReplay => _selectedWavFile is not null && !(IsRealServiceActive && _replay is null);
    public bool CanRemoveAudioFile => _selectedWavFile is not null && IsRemovable(_selectedWavFile.FullPath);
    public bool CanImportAudio => !_isImportingAudio;

    public string ReplayPlayPauseText => (IsRealServiceActive, _replay) switch
    {
        (true, null) => "Preparando…",
        (true, { IsPlaying: true }) => "❚❚ Pausar",
        (true, _) => "▶ Continuar",
        _ => "▶ Tocar"
    };

    public double ReplayDurationSeconds
    {
        get => _replayDurationSeconds;
        private set
        {
            if (SetField(ref _replayDurationSeconds, value))
            {
                RaisePropertyChanged(nameof(ReplayDurationText));
                RaisePropertyChanged(nameof(ReplaySliderMaximum));
            }
        }
    }

    /// <summary>Nunca zero: com máximo zero, o controle vazio aparece no fim da linha.</summary>
    public double ReplaySliderMaximum => Math.Max(1, _replayDurationSeconds);

    /// <summary>Posição da linha do tempo. A tela só escreve aqui quando o operador move o controle.</summary>
    public double ReplayPositionSeconds
    {
        get => _replayPositionSeconds;
        set => SeekReplay(value);
    }

    public string ReplayPositionText => FormatReplayTime(_replayPositionSeconds);
    public string ReplayDurationText => FormatReplayTime(_replayDurationSeconds);

    private void InitializeReplayCommands()
    {
        ReplayPlayPauseCommand = new AsyncRelayCommand(ToggleReplayPlaybackAsync, allowConcurrentExecutions: true, onError: ReportCommandError);
        ReplayStopCommand = new AsyncRelayCommand(StopReplayAsync, onError: ReportCommandError);
        ReplayBackCommand = new RelayCommand(() => SeekReplay(_replayPositionSeconds - ReplaySkipSeconds));
        ReplayForwardCommand = new RelayCommand(() => SeekReplay(_replayPositionSeconds + ReplaySkipSeconds));
        AddAudioFilesCommand = new AsyncRelayCommand(AddAudioFilesAsync, onError: ReportCommandError);
        RemoveAudioFileCommand = new AsyncRelayCommand(RemoveSelectedAudioFileAsync, onError: ReportCommandError);
    }

    private static bool IsRemovable(string path) =>
        AudioFileLibrary.IsInLibrary(path)
        && !string.Equals(Path.GetFileName(path), BundledSampleName, StringComparison.OrdinalIgnoreCase);

    private static string FormatReplayTime(double seconds)
    {
        TimeSpan time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");
    }

    private void RefreshWavFiles()
    {
        string? previousPath = _selectedWavFile?.FullPath;
        _isRefreshingWavFiles = true;
        try
        {
            AvailableWavFiles.Clear();
            foreach (string fullPath in NativeWhisperSession.DiscoverLocalWavFiles())
            {
                double duration = AudioFileLibrary.ReadWavDurationSeconds(fullPath);
                string label = duration > 0 ? $" ({FormatReplayTime(duration)})" : string.Empty;
                AvailableWavFiles.Add(new WavFileOption(fullPath, $"{Path.GetFileName(fullPath)}{label}"));
            }
        }
        finally
        {
            _isRefreshingWavFiles = false;
        }

        SelectWavFile(AvailableWavFiles.FirstOrDefault(w => string.Equals(w.FullPath, previousPath, StringComparison.OrdinalIgnoreCase))
            ?? AvailableWavFiles.FirstOrDefault());

        TestLabStatusMessage = AvailableWavFiles.Count switch
        {
            0 => "Nenhum áudio de teste. Clique em “Adicionar áudio” para escolher um arquivo.",
            1 => "1 áudio de teste disponível.",
            int count => $"{count} áudios de teste disponíveis."
        };
    }

    private void SelectWavFile(WavFileOption? option)
    {
        bool isSameFile = string.Equals(_selectedWavFile?.FullPath, option?.FullPath, StringComparison.OrdinalIgnoreCase);
        if (!isSameFile && IsRealServiceActive)
        {
            StopAudioSession();
            EngineStatus = "Whisper.net (C#) · parado";
        }

        _selectedWavFile = option;
        RaisePropertyChanged(nameof(SelectedWavFile));
        if (!isSameFile)
        {
            ReplayDurationSeconds = option is null ? 0 : AudioFileLibrary.ReadWavDurationSeconds(option.FullPath);
            ShowReplayPosition(0);
        }

        RaiseReplayStateChanged();
    }

    private async Task ToggleReplayPlaybackAsync()
    {
        if (!IsRealServiceActive)
        {
            await ToggleNativeSessionAsync("file");
            return;
        }

        if (_replay is not { } replay)
        {
            return;
        }

        replay.IsPlaying = !replay.IsPlaying;
        TestLabStatusMessage = replay.IsPlaying
            ? "Tocando o áudio de teste."
            : $"Áudio pausado em {ReplayPositionText}.";
        RaiseReplayStateChanged();
    }

    private async Task StopReplayAsync()
    {
        if (IsRealServiceActive)
        {
            await ToggleNativeSessionAsync("file");
            TestLabStatusMessage = "Áudio parado.";
        }

        ShowReplayPosition(0);
    }

    private void SeekReplay(double seconds)
    {
        double target = Math.Clamp(double.IsFinite(seconds) ? seconds : 0, 0, _replayDurationSeconds);
        if (Math.Abs(target - _replayPositionSeconds) < 0.001)
        {
            return;
        }

        if (_replay is { } replay)
        {
            replay.Seek(target);
            _runner.Tracker?.ResetWindow();
            if (target <= 0 && _runner.Tracker is { } tracker)
            {
                tracker.SetCurrentIndex(0);
                UpdateCurrentSlide(0);
            }
        }

        ShowReplayPosition(target);
    }

    private void ShowReplayPosition(double seconds)
    {
        _replayPositionSeconds = seconds;
        RaisePropertyChanged(nameof(ReplayPositionSeconds));
        RaisePropertyChanged(nameof(ReplayPositionText));
    }

    /// <summary>Cria a reprodução na posição escolhida na linha do tempo; no fim do áudio, recomeça.</summary>
    private AudioReplay AttachReplay(float[] samples)
    {
        AudioReplay replay = new(samples, _replayPositionSeconds);
        if (replay.DurationSeconds - replay.PositionSeconds < 0.5)
        {
            replay = new AudioReplay(samples);
        }

        _replay = replay;
        ReplayDurationSeconds = replay.DurationSeconds;
        ShowReplayPosition(replay.PositionSeconds);
        _replayTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) =>
        {
            if (_replay is { IsPlaying: true } active)
            {
                ShowReplayPosition(active.PositionSeconds);
            }
        });
        _replayTimer.Start();
        TestLabStatusMessage = "Tocando o áudio de teste.";
        RaiseReplayStateChanged();
        return replay;
    }

    private void DetachReplay()
    {
        _replayTimer?.Stop();
        _replayTimer = null;
        if (_replay is null)
        {
            return;
        }

        _replay = null;
        ShowReplayPosition(0);
    }

    private void RaiseReplayStateChanged()
    {
        RaisePropertyChanged(nameof(IsReplayPlaying));
        RaisePropertyChanged(nameof(ReplayPlayPauseText));
        RaisePropertyChanged(nameof(CanControlReplay));
        RaisePropertyChanged(nameof(CanRemoveAudioFile));
    }

    private async Task AddAudioFilesAsync()
    {
        IReadOnlyList<string> paths = PickAudioFilesAsync is null ? [] : await PickAudioFilesAsync();
        if (paths.Count > 0)
        {
            await ImportAudioFilesAsync(paths);
        }
    }

    private async Task ImportAudioFilesAsync(IReadOnlyList<string> paths)
    {
        _isImportingAudio = true;
        RaisePropertyChanged(nameof(CanImportAudio));
        string? lastImported = null;
        int imported = 0;
        List<string> failures = [];
        try
        {
            foreach (string path in paths)
            {
                TestLabStatusMessage = $"Adicionando {Path.GetFileName(path)}…";
                try
                {
                    lastImported = await AudioFileLibrary.ImportAsync(path);
                    imported++;
                }
                catch (Exception ex)
                {
                    string name = Path.GetFileName(path);
                    string reason = SanitizeForUi(ex.Message);
                    failures.Add(reason.StartsWith(name, StringComparison.Ordinal) ? reason : $"{name}: {reason}");
                }
            }
        }
        finally
        {
            _isImportingAudio = false;
            RaisePropertyChanged(nameof(CanImportAudio));
        }

        RefreshWavFiles();
        // Só troca a seleção se nada estiver tocando, para não interromper um teste em andamento.
        if (lastImported is not null && !IsRealServiceActive)
        {
            SelectWavFile(AvailableWavFiles.FirstOrDefault(w => string.Equals(w.FullPath, lastImported, StringComparison.OrdinalIgnoreCase))
                ?? _selectedWavFile);
        }

        string success = imported switch
        {
            0 => string.Empty,
            1 => $"{Path.GetFileName(lastImported)} adicionado. ",
            _ => $"{imported} áudios adicionados. "
        };
        TestLabStatusMessage = failures.Count == 0
            ? success.TrimEnd()
            : $"{success}Não foi possível adicionar: {string.Join(" · ", failures)}";
    }

    private async Task RemoveSelectedAudioFileAsync()
    {
        if (_selectedWavFile is not { } option || !IsRemovable(option.FullPath))
        {
            return;
        }

        string name = Path.GetFileName(option.FullPath);
        if (!await ConfirmDestructiveAsync(
            "Remover áudio de teste?",
            $"A cópia de {name} guardada no LyricMind será apagada. O arquivo original que você adicionou não muda.",
            "Remover"))
        {
            return;
        }

        if (IsRealServiceActive && ReferenceEquals(_selectedWavFile, option))
        {
            await StopReplayAsync();
        }

        File.Delete(option.FullPath);
        RefreshWavFiles();
        TestLabStatusMessage = $"{name} removido.";
    }
}
