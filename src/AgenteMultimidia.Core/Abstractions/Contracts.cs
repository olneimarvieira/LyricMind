using AgenteMultimidia.Core.Audit;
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
/// Estado realmente exibido pelo software de projeção. Campos nulos indicam informação indisponível.
/// </summary>
public sealed record RemoteProjectionState(
    string? PresentationId,
    int? SlideIndex,
    int? SlideCount,
    bool? IsTextHidden);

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
    Task ShowSongAsync(string songId, int? initialIndex = null, CancellationToken cancellationToken = default);
    Task ShowVerseAsync(BibleReference reference, CancellationToken cancellationToken = default);
    Task CreateSongAsync(Song song, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lê o estado exibido no momento. Retorna <c>null</c> quando o controlador não oferece essa leitura.
    /// </summary>
    Task<RemoteProjectionState?> GetProjectionStateAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<RemoteProjectionState?>(null);
}

/// <summary>
/// Base de letras pesquisável, usada para descobrir qual música está sendo cantada. Somente leitura.
/// </summary>
public interface ISongLibrary
{
    /// <summary>
    /// Pesquisa músicas por um trecho da letra. Os itens devolvidos podem vir sem slides.
    /// </summary>
    Task<IReadOnlyList<Song>> FindSongsByLyricsAsync(string snippet, CancellationToken cancellationToken = default);

    Task<Song?> GetSongAsync(string songId, CancellationToken cancellationToken = default);
}

public interface ISettingsStore
{
    Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lê, altera e grava sem que outra gravação aconteça no meio. Preserva os campos que <paramref name="change"/> não toca.
    /// </summary>
    Task<AppSettings> UpdateAsync(Action<AppSettings> change, CancellationToken cancellationToken = default);
}

/// <summary>
/// Contrato plugável para obtenção verificada de texto bíblico por referência e versão exata.
/// Nunca deve inventar texto nem substituir silenciosamente por outra tradução.
/// </summary>
public interface IBibleTextProvider
{
    string Name { get; }

    Task<BibleTextLookupResult> GetVerseTextAsync(
        BibleReference reference,
        CancellationToken cancellationToken = default);

    Task<int?> GetChapterVerseCountAsync(
        string book,
        int chapter,
        string version,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Provedor separado exclusivamente para texto bíblico de consulta (ex.: Bíblia Livre CC BY 3.0 BR),
/// com procedência e licença explícitas. Nunca deve ser tratado como texto fiel da projeção do Holyrics
/// nem usado para inferir limites de capítulo de outra tradução projetada.
/// </summary>
public interface IBibleConsultationProvider
{
    BibleConsultationMetadata? Metadata { get; }

    Task<BibleConsultationResult> GetConsultationTextAsync(
        BibleReference reference,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Armazenamento local somente-texto de eventos de auditoria e avaliações pós-culto,
/// agrupado por culto/evento (sem áudio, sem segredos, sem transmissão externa).
/// </summary>
public interface IEventAuditStore
{
    string StorageDirectory { get; }

    Task AppendAsync(AuditLogEntry entry, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<EventLogSummary>> ListEventsAsync(CancellationToken cancellationToken = default);
    Task<EventAuditReport> LoadReportAsync(string eventId, CancellationToken cancellationToken = default);
    Task SaveEvaluationAsync(string eventId, AuditEntryEvaluation evaluation, CancellationToken cancellationToken = default);
    Task<int> PruneExpiredEventsAsync(int retentionDays, CancellationToken cancellationToken = default);
    Task DeleteEventAsync(string eventId, CancellationToken cancellationToken = default);
    Task<int> DeleteAllEventsAsync(CancellationToken cancellationToken = default);
}

public sealed record SongTransitionMemoryStats(
    int SongCount,
    int TransitionCount,
    long TotalObservations,
    string DatabasePath);

/// <summary>
/// Memória local embarcada (ex.: SQLite) de transições aprendidas por música para acelerar retornos
/// frequentes (Refrão, Ponte, Início, Repetição de final) com 5 travas determinísticas:
/// teto de bônus (+0.06), decaimento por recência (45 dias), penalidade por correção manual,
/// vínculo com assinatura estrutural dos slides e isolamento de testes offline.
/// </summary>
public interface ISongTransitionMemoryStore
{
    string DatabasePath { get; }

    Task<IReadOnlyDictionary<(int FromIndex, int ToIndex), double>> GetTransitionPriorsAsync(
        string songSignature,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default);

    Task RecordTransitionAsync(
        string songSignature,
        string songTitle,
        int fromIndex,
        int toIndex,
        bool isManual,
        DateTimeOffset? timestampUtc = null,
        CancellationToken cancellationToken = default);

    Task RecordCorrectionPenaltyAsync(
        string songSignature,
        string songTitle,
        int wrongFromIndex,
        int wrongToIndex,
        int correctedToIndex,
        DateTimeOffset? timestampUtc = null,
        CancellationToken cancellationToken = default);

    Task<SongTransitionMemoryStats> GetStatsAsync(CancellationToken cancellationToken = default);
    Task ClearSongAsync(string songSignature, CancellationToken cancellationToken = default);
    Task ClearAllAsync(CancellationToken cancellationToken = default);
}
