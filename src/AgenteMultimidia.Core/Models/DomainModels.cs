namespace AgenteMultimidia.Core.Models;

public enum AudioProfile
{
    FullMix,
    VocalAux
}

public enum AudioSourceKind
{
    SystemDevice,
    NdiVirtualInput,
    DanteVirtualSoundcard,
    Microphone
}

public enum SttProviderKind
{
    WhisperLocal,
    Groq,
    Deepgram
}

public enum ProjectionKind
{
    Holyrics,
    SpresenterMidi,
    ProPresenter
}

public enum AlignmentAction
{
    Hold,
    Advance,
    Jump
}

public enum ServicePhase
{
    Waiting,
    Worship,
    Sermon
}

public sealed record Slide(int Index, string Text, string? Section = null)
{
    public bool IsChorusLike
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Section))
            {
                return false;
            }

            string label = Section.ToLowerInvariant();
            return label.Contains("refrao", StringComparison.Ordinal)
                || label.Contains("refrão", StringComparison.Ordinal)
                || label.Contains("chorus", StringComparison.Ordinal)
                || label.Contains("ponte", StringComparison.Ordinal)
                || label.Contains("bridge", StringComparison.Ordinal)
                || label.Contains("coro", StringComparison.Ordinal);
        }
    }
}

public sealed record Song(string Id, string Title, string Artist = "", IReadOnlyList<Slide>? Slides = null)
{
    public IReadOnlyList<Slide> Items { get; } = Slides ?? [];
}

public sealed record TranscriptChunk(string Text, double TimestampSeconds, bool IsFinal = false, double Confidence = 1.0, WindowTrace? Trace = null);

public sealed record AlignmentDecision(
    AlignmentAction Action,
    int CurrentIndex,
    int TargetIndex,
    double Confidence,
    string Reason,
    IReadOnlyDictionary<int, double>? Scores = null)
{
    /// <summary>A troca foi segurada por estar logo após outra.</summary>
    public bool IsCooldownHold { get; init; }
}

public sealed record MatchCandidate(Song Song, double Score, int MatchedSlideIndex);

public sealed record BibleReference(
    string Book,
    int Chapter,
    int VerseStart,
    int? VerseEnd = null,
    string? Version = null,
    bool ResolvedFromContext = false,
    bool IsImplicitVerseOne = false)
{
    public string Formatted => VerseEnd is int end && end > VerseStart
        ? $"{Book} {Chapter}:{VerseStart}-{end}"
        : $"{Book} {Chapter}:{VerseStart}";
}

public enum BibleNavigationDirection
{
    Next,
    Previous
}

public sealed record BibleVoiceCommand(
    BibleNavigationDirection Direction,
    int Steps,
    string MatchedPhrase);

public enum BibleTextLookupStatus
{
    Found,
    VersionUnavailable,
    PassageNotFound,
    OutOfChapterBounds,
    Error
}

public sealed record BibleTextLookupResult(
    BibleTextLookupStatus Status,
    string? Text = null,
    string? SourceName = null,
    int? ChapterVerseCount = null,
    string? Message = null);

public sealed record BibleConsultationMetadata(
    string TranslationName,
    string License,
    string Attribution,
    string SourceUrl);

public sealed record BibleConsultationResult(
    BibleTextLookupStatus Status,
    string? Text = null,
    BibleConsultationMetadata? Metadata = null,
    int? ConsultationChapterVerseCount = null,
    string? Message = null);

public sealed class AppSettings
{
    public AudioSourceKind AudioSource { get; set; } = AudioSourceKind.NdiVirtualInput;
    public string AudioDeviceName { get; set; } = "vMix (NDI Virtual Input)";
    public AudioProfile AudioProfile { get; set; } = AudioProfile.FullMix;

    public SttProviderKind WorshipStt { get; set; } = SttProviderKind.WhisperLocal;
    public SttProviderKind SermonStt { get; set; } = SttProviderKind.WhisperLocal;
    public string WhisperModelPath { get; set; } = "models/ggml-large-v3-turbo-q5_0.bin";
    public string DeepgramApiKey { get; set; } = string.Empty;
    public string GroqApiKey { get; set; } = string.Empty;

    public ProjectionKind Projection { get; set; } = ProjectionKind.Holyrics;
    public string HolyricsBaseUrl { get; set; } = "http://127.0.0.1:8080";
    public string HolyricsToken { get; set; } = string.Empty;

    public string DefaultBibleVersion { get; set; } = "ARA";
    public bool StartInShadowMode { get; set; } = true;
    public string Theme { get; set; } = "Sistema";

    // Registro local de auditoria por culto/evento (opt-in por padrão; somente texto, sem áudio nem segredos)
    public bool EnableAuditLogging { get; set; }
    public int AuditLogRetentionDays { get; set; } = 30;
    public string AuditLogDirectory { get; set; } = string.Empty;
    public string ActiveEventId { get; set; } = string.Empty;
    public string ActiveEventName { get; set; } = string.Empty;
}
