using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Abstractions;

/// <summary>
/// Contrato plugável para captura de áudio (Mic, USB, NDI Virtual Input, Dante).
/// </summary>
public interface IAudioSource : IAsyncDisposable
{
    int SampleRate { get; }
    AudioProfile Profile { get; }
    IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Contrato plugável para motores de transcrição (Whisper Local, Groq, Deepgram).
/// </summary>
public interface ISttProvider : IAsyncDisposable
{
    string Name { get; }
    SttProviderKind Kind { get; }
    bool SupportsOffline { get; }

    IAsyncEnumerable<TranscriptChunk> TranscribeAsync(
        IAudioSource audioSource,
        IReadOnlyList<string>? promptTerms = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Contrato plugável para softwares de projeção (Holyrics v1; Spresenter/ProPresenter/OpenLP futuros).
/// </summary>
public interface IProjectionController
{
    string Name { get; }
    bool ShadowMode { get; set; }

    Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default);
    Task<string?> GetCurrentPresentationJsonAsync(CancellationToken cancellationToken = default);
    Task<Song?> GetSongAsync(string songId, CancellationToken cancellationToken = default);
    Task NextSlideAsync(CancellationToken cancellationToken = default);
    Task PreviousSlideAsync(CancellationToken cancellationToken = default);
    Task GoToIndexAsync(int index, CancellationToken cancellationToken = default);
    Task SetTextHiddenAsync(bool hidden, CancellationToken cancellationToken = default);
    Task ShowVerseAsync(BibleReference reference, CancellationToken cancellationToken = default);
    Task CreateSongAsync(Song song, CancellationToken cancellationToken = default);
}

public interface ISettingsStore
{
    Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default);
}
