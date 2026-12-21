using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Bible;

public enum BiblePreviewSlotStatus
{
    Empty,
    Loading,
    Available,
    Unavailable,
    EndOfChapter,
    OutOfBounds,
    Error
}

public sealed record BiblePreviewSlot(
    BiblePreviewSlotStatus Status,
    BibleReference? Reference,
    string Header,
    string BodyText,
    string? SourceName = null);

public sealed record BibleConsultationSnapshot(
    BiblePreviewSlotStatus Status,
    string TranslationName,
    string Disclaimer,
    string Attribution,
    string? CurrentText,
    string? NextHeader,
    string? NextText,
    bool IsEndOfChapterInConsultation);

public sealed record BiblePreviewSnapshot(
    long Sequence,
    bool IsStale,
    BiblePreviewSlot Current,
    BiblePreviewSlot Next,
    int? ChapterVerseCount,
    BibleConsultationSnapshot? Consultation = null);

/// <summary>
/// Carrega de forma assíncrona o preview do versículo atual e do próximo versículo
/// a partir de um <see cref="IBibleTextProvider"/> verificável, descartando respostas obsoletas
/// quando o usuário troca referência ou versão rapidamente e respeitando limites de capítulo.
/// Opcionalmente consulta um <see cref="IBibleConsultationProvider"/> separado (ex.: Bíblia Livre CC BY 3.0 BR),
/// mantendo o preview fiel da projeção explicitamente indisponível quando a versão projetada não tem base exata.
/// </summary>
public sealed class BiblePreviewService : IDisposable
{
    private readonly IBibleTextProvider _provider;
    private readonly IBibleConsultationProvider? _consultationProvider;
    private readonly object _gate = new();
    private CancellationTokenSource? _activeCts;
    private long _sequence;

    public BiblePreviewService(
        IBibleTextProvider provider,
        IBibleConsultationProvider? consultationProvider = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _consultationProvider = consultationProvider;
    }

    public Task<BiblePreviewSnapshot> LoadPreviewAsync(
        BibleReference reference,
        CancellationToken cancellationToken = default) =>
        LoadPreviewAsync(reference, includeConsultationText: false, cancellationToken);

    public async Task<BiblePreviewSnapshot> LoadPreviewAsync(
        BibleReference reference,
        bool includeConsultationText,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);

        CancellationTokenSource linkedCts;
        long seq;
        lock (_gate)
        {
            _activeCts?.Cancel();
            _activeCts?.Dispose();
            _activeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts = _activeCts;
            seq = Interlocked.Increment(ref _sequence);
        }

        CancellationToken ct = linkedCts.Token;
        string version = string.IsNullOrWhiteSpace(reference.Version) ? "ARA" : reference.Version.Trim().ToUpperInvariant();
        BibleReference normalizedRef = reference with { Version = version };
        string currentHeader = $"{normalizedRef.Formatted} · {version}";

        if (BibleCanon.TryGetChapterCount(normalizedRef.Book, out int maxChapters) && normalizedRef.Chapter > maxChapters)
        {
            return new BiblePreviewSnapshot(
                seq,
                IsStale: seq != Volatile.Read(ref _sequence),
                Current: new BiblePreviewSlot(
                    BiblePreviewSlotStatus.OutOfBounds,
                    normalizedRef,
                    currentHeader,
                    $"{normalizedRef.Book} possui apenas {maxChapters} capítulo(s)."),
                Next: new BiblePreviewSlot(
                    BiblePreviewSlotStatus.Empty,
                    null,
                    "Sem próximo versículo",
                    string.Empty),
                ChapterVerseCount: null);
        }

        BibleTextLookupResult currentLookup;
        try
        {
            currentLookup = await _provider.GetVerseTextAsync(normalizedRef, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested || seq != Volatile.Read(ref _sequence))
        {
            return BuildStaleSnapshot(seq, normalizedRef, currentHeader);
        }
        catch (Exception ex)
        {
            return new BiblePreviewSnapshot(
                seq,
                IsStale: seq != Volatile.Read(ref _sequence),
                Current: new BiblePreviewSlot(
                    BiblePreviewSlotStatus.Error,
                    normalizedRef,
                    currentHeader,
                    $"Falha ao carregar texto ({version}): {ex.Message}"),
                Next: new BiblePreviewSlot(
                    BiblePreviewSlotStatus.Error,
                    null,
                    "Próximo versículo indisponível",
                    "Aguardando nova tentativa ou verificação da fonte bíblica."),
                ChapterVerseCount: null);
        }

        if (seq != Volatile.Read(ref _sequence))
        {
            return BuildStaleSnapshot(seq, normalizedRef, currentHeader);
        }

        int? chapterVerseCount = currentLookup.ChapterVerseCount;
        if (!chapterVerseCount.HasValue && currentLookup.Status != BibleTextLookupStatus.VersionUnavailable)
        {
            try
            {
                chapterVerseCount = await _provider
                    .GetChapterVerseCountAsync(normalizedRef.Book, normalizedRef.Chapter, version, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested || seq != Volatile.Read(ref _sequence))
            {
                return BuildStaleSnapshot(seq, normalizedRef, currentHeader);
            }
            catch
            {
                // Mantém chapterVerseCount nulo se o provedor não informar.
            }
        }

        if (seq != Volatile.Read(ref _sequence))
        {
            return BuildStaleSnapshot(seq, normalizedRef, currentHeader);
        }

        BiblePreviewSlot currentSlot = MapSlot(normalizedRef, currentHeader, currentLookup, version);

        // Calcula próximo versículo respeitando o fim do capítulo quando conhecido
        int nextVerseNumber = (normalizedRef.VerseEnd ?? normalizedRef.VerseStart) + 1;
        BiblePreviewSlot nextSlot;

        if (currentLookup.Status == BibleTextLookupStatus.OutOfChapterBounds)
        {
            nextSlot = new BiblePreviewSlot(
                BiblePreviewSlotStatus.OutOfBounds,
                null,
                "Fora dos limites do capítulo",
                chapterVerseCount is int maxV
                    ? $"{normalizedRef.Book} {normalizedRef.Chapter} possui {maxV} versículo(s)."
                    : "Referência fora dos limites do capítulo.");
        }
        else if (chapterVerseCount is int maxVerses && nextVerseNumber > maxVerses)
        {
            nextSlot = new BiblePreviewSlot(
                BiblePreviewSlotStatus.EndOfChapter,
                null,
                $"Fim de {normalizedRef.Book} {normalizedRef.Chapter} · {version}",
                $"Último versículo do capítulo ({maxVerses} versículos).");
        }
        else if (currentLookup.Status == BibleTextLookupStatus.VersionUnavailable || !chapterVerseCount.HasValue)
        {
            // Sem contagem de versículos conhecida para o capítulo/versão, não inventa referência `v+1`
            // (pois o versículo atual pode já ser o último do capítulo).
            nextSlot = new BiblePreviewSlot(
                BiblePreviewSlotStatus.Unavailable,
                null,
                $"Próximo versículo indisponível ({normalizedRef.Book} {normalizedRef.Chapter} · {version})",
                currentLookup.Status == BibleTextLookupStatus.VersionUnavailable
                    ? (currentLookup.Message ?? $"Limite de capítulo e texto indisponíveis para {version}.")
                    : $"Limite de versículos de {normalizedRef.Book} {normalizedRef.Chapter} desconhecido para {version}.",
                currentLookup.SourceName);
        }
        else
        {
            BibleReference nextRef = new(normalizedRef.Book, normalizedRef.Chapter, nextVerseNumber, null, version);
            string nextHeader = $"{nextRef.Formatted} · {version}";

            try
            {
                BibleTextLookupResult nextLookup = await _provider.GetVerseTextAsync(nextRef, ct).ConfigureAwait(false);
                if (seq != Volatile.Read(ref _sequence))
                {
                    return BuildStaleSnapshot(seq, normalizedRef, currentHeader);
                }

                nextSlot = nextLookup.Status == BibleTextLookupStatus.OutOfChapterBounds
                    ? new BiblePreviewSlot(
                        BiblePreviewSlotStatus.EndOfChapter,
                        null,
                        $"Fim de {normalizedRef.Book} {normalizedRef.Chapter} · {version}",
                        nextLookup.Message ?? "Último versículo do capítulo.")
                    : MapSlot(nextRef, nextHeader, nextLookup, version);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested || seq != Volatile.Read(ref _sequence))
            {
                return BuildStaleSnapshot(seq, normalizedRef, currentHeader);
            }
            catch (Exception ex)
            {
                nextSlot = new BiblePreviewSlot(
                    BiblePreviewSlotStatus.Error,
                    null,
                    $"Próximo versículo indisponível ({version})",
                    $"Falha ao carregar próximo versículo ({version}): {ex.Message}");
            }
        }

        BibleConsultationSnapshot? consultation = null;
        if (includeConsultationText
            && _consultationProvider is not null
            && currentSlot.Status is BiblePreviewSlotStatus.Unavailable or BiblePreviewSlotStatus.Error)
        {
            consultation = await LoadConsultationAsync(normalizedRef, version, seq, cancellationToken, ct).ConfigureAwait(false);
            if (seq != Volatile.Read(ref _sequence))
            {
                return BuildStaleSnapshot(seq, normalizedRef, currentHeader);
            }
        }

        return new BiblePreviewSnapshot(
            seq,
            IsStale: seq != Volatile.Read(ref _sequence),
            Current: currentSlot,
            Next: nextSlot,
            ChapterVerseCount: chapterVerseCount,
            Consultation: consultation);
    }

    private async Task<BibleConsultationSnapshot?> LoadConsultationAsync(
        BibleReference reference,
        string projectedVersion,
        long seq,
        CancellationToken callerCt,
        CancellationToken linkedCt)
    {
        try
        {
            BibleConsultationResult curRes = await _consultationProvider!
                .GetConsultationTextAsync(reference, linkedCt)
                .ConfigureAwait(false);

            if (seq != Volatile.Read(ref _sequence))
            {
                return null;
            }

            string translationName = curRes.Metadata?.TranslationName ?? "Texto de consulta";
            string license = curRes.Metadata?.License ?? string.Empty;
            string attribution = curRes.Metadata?.Attribution ?? string.Empty;
            string disclaimer = string.IsNullOrWhiteSpace(license)
                ? $"CONSULTA ({translationName}) — pode divergir da versão projetada ({projectedVersion}) no Holyrics."
                : $"CONSULTA · {translationName} ({license}) — pode divergir da versão projetada ({projectedVersion}) no Holyrics.";

            if (curRes.Status != BibleTextLookupStatus.Found)
            {
                BiblePreviewSlotStatus status = curRes.Status switch
                {
                    BibleTextLookupStatus.OutOfChapterBounds => BiblePreviewSlotStatus.OutOfBounds,
                    BibleTextLookupStatus.Error => BiblePreviewSlotStatus.Error,
                    _ => BiblePreviewSlotStatus.Unavailable
                };

                return new BibleConsultationSnapshot(
                    status,
                    translationName,
                    disclaimer,
                    attribution,
                    curRes.Message ?? $"Texto de consulta indisponível para {reference.Formatted}.",
                    NextHeader: null,
                    NextText: null,
                    IsEndOfChapterInConsultation: false);
            }

            int nextVerse = (reference.VerseEnd ?? reference.VerseStart) + 1;
            string? nextHeader;
            string? nextText;
            bool isEndInConsultation = false;

            if (curRes.ConsultationChapterVerseCount is int maxC && nextVerse > maxC)
            {
                isEndInConsultation = true;
                nextHeader = $"Fim de {reference.Book} {reference.Chapter} na {translationName} ({maxC} versículos)";
                nextText = $"Último versículo do capítulo na base de consulta (pode diferir da versificação de {projectedVersion}).";
            }
            else
            {
                BibleReference nextRef = new(reference.Book, reference.Chapter, nextVerse, null, reference.Version);
                BibleConsultationResult nextRes = await _consultationProvider
                    .GetConsultationTextAsync(nextRef, linkedCt)
                    .ConfigureAwait(false);

                if (seq != Volatile.Read(ref _sequence))
                {
                    return null;
                }

                if (nextRes.Status == BibleTextLookupStatus.Found)
                {
                    nextHeader = $"{nextRef.Formatted} · Consulta ({translationName})";
                    nextText = nextRes.Text;
                }
                else if (nextRes.Status == BibleTextLookupStatus.OutOfChapterBounds)
                {
                    isEndInConsultation = true;
                    nextHeader = $"Fim de {reference.Book} {reference.Chapter} na {translationName}";
                    nextText = nextRes.Message;
                }
                else
                {
                    nextHeader = $"Próximo versículo indisponível na {translationName}";
                    nextText = nextRes.Message;
                }
            }

            return new BibleConsultationSnapshot(
                BiblePreviewSlotStatus.Available,
                translationName,
                disclaimer,
                attribution,
                curRes.Text,
                nextHeader,
                nextText,
                isEndInConsultation);
        }
        catch (OperationCanceledException) when (!callerCt.IsCancellationRequested || seq != Volatile.Read(ref _sequence))
        {
            return null;
        }
        catch (Exception ex)
        {
            return new BibleConsultationSnapshot(
                BiblePreviewSlotStatus.Error,
                "Texto de consulta",
                $"Erro na base de consulta (versão projetada continua {projectedVersion}).",
                string.Empty,
                $"Falha ao carregar texto de consulta: {ex.Message}",
                NextHeader: null,
                NextText: null,
                IsEndOfChapterInConsultation: false);
        }
    }

    private static BiblePreviewSlot MapSlot(
        BibleReference reference,
        string header,
        BibleTextLookupResult result,
        string version) =>
        result.Status switch
        {
            BibleTextLookupStatus.Found => new BiblePreviewSlot(
                BiblePreviewSlotStatus.Available,
                reference,
                header,
                result.Text ?? string.Empty,
                result.SourceName),
            BibleTextLookupStatus.VersionUnavailable => new BiblePreviewSlot(
                BiblePreviewSlotStatus.Unavailable,
                reference,
                header,
                result.Message ?? $"Texto indisponível localmente para {version}.",
                result.SourceName),
            BibleTextLookupStatus.OutOfChapterBounds => new BiblePreviewSlot(
                BiblePreviewSlotStatus.OutOfBounds,
                reference,
                header,
                result.Message ?? $"Versículo fora dos limites de {reference.Book} {reference.Chapter}.",
                result.SourceName),
            BibleTextLookupStatus.PassageNotFound => new BiblePreviewSlot(
                BiblePreviewSlotStatus.Unavailable,
                reference,
                header,
                result.Message ?? $"Versículo {reference.Formatted} não encontrado na fonte {version}.",
                result.SourceName),
            _ => new BiblePreviewSlot(
                BiblePreviewSlotStatus.Error,
                reference,
                header,
                result.Message ?? $"Erro ao consultar texto para {reference.Formatted} ({version}).",
                result.SourceName)
        };

    private static BiblePreviewSnapshot BuildStaleSnapshot(long seq, BibleReference reference, string header) =>
        new(
            seq,
            IsStale: true,
            Current: new BiblePreviewSlot(BiblePreviewSlotStatus.Loading, reference, header, string.Empty),
            Next: new BiblePreviewSlot(BiblePreviewSlotStatus.Loading, null, string.Empty, string.Empty),
            ChapterVerseCount: null);

    public void Dispose()
    {
        lock (_gate)
        {
            _activeCts?.Cancel();
            _activeCts?.Dispose();
            _activeCts = null;
        }
    }
}
