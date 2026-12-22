using System.IO.Compression;
using System.Text.Json;
using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Alignment;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Infrastructure.Bible;

/// <summary>
/// Carrega exclusivamente a base local de texto bíblico de consulta (`BLIVRE_porbr2018.json.gz`,
/// Bíblia Livre · CC BY 3.0 BR) de forma offline e somente-leitura.
/// Esta classe implementa <see cref="IBibleConsultationProvider"/> (e NÃO <see cref="IBibleTextProvider"/>)
/// para garantir separação estrutural em tempo de compilação em relação à versão projetada no Holyrics.
/// </summary>
public sealed class LocalConsultationBibleProvider : IBibleConsultationProvider
{
    private const string DefaultFileName = "BLIVRE_porbr2018.json.gz";

    private readonly IReadOnlyList<string> _candidatePaths;
    private readonly object _loadGate = new();
    private LoadedConsultationCatalog? _catalog;
    private bool _loadAttempted;
    private string? _loadError;

    public LocalConsultationBibleProvider(IEnumerable<string>? candidateFilePaths = null)
    {
        _candidatePaths = candidateFilePaths is not null
            ? [.. candidateFilePaths.Where(p => !string.IsNullOrWhiteSpace(p))]
            : ResolveDefaultPaths();
    }

    public BibleConsultationMetadata? Metadata
    {
        get
        {
            EnsureLoaded();
            return _catalog?.Metadata;
        }
    }

    /// <summary>
    /// Pré-aquece a descompactação do catálogo GZip em thread de background para eliminar qualquer latência na 1ª leitura bíblica.
    /// </summary>
    public void WarmupInBackground()
    {
        if (!_loadAttempted)
        {
            _ = Task.Run(EnsureLoaded);
        }
    }

    public Task<BibleConsultationResult> GetConsultationTextAsync(
        BibleReference reference,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        cancellationToken.ThrowIfCancellationRequested();

        EnsureLoaded();

        if (_loadError is not null)
        {
            return Task.FromResult(new BibleConsultationResult(
                BibleTextLookupStatus.Error,
                Message: _loadError));
        }

        if (_catalog is null)
        {
            return Task.FromResult(new BibleConsultationResult(
                BibleTextLookupStatus.VersionUnavailable,
                Message: $"Base de consulta ({DefaultFileName}) não encontrada em data/bibles/consultation/."));
        }

        string normBook = TextNormalizer.Normalize(reference.Book);
        if (!_catalog.Books.TryGetValue(normBook, out Dictionary<int, Dictionary<int, string>>? chapters)
            || !chapters.TryGetValue(reference.Chapter, out Dictionary<int, string>? verses)
            || verses.Count == 0)
        {
            return Task.FromResult(new BibleConsultationResult(
                BibleTextLookupStatus.OutOfChapterBounds,
                Metadata: _catalog.Metadata,
                Message: $"{reference.Book} {reference.Chapter} não encontrado na base de consulta ({_catalog.Metadata.TranslationName})."));
        }

        int maxVerse = verses.Keys.Max();
        if (reference.VerseStart < 1 || reference.VerseStart > maxVerse)
        {
            return Task.FromResult(new BibleConsultationResult(
                BibleTextLookupStatus.OutOfChapterBounds,
                Metadata: _catalog.Metadata,
                ConsultationChapterVerseCount: maxVerse,
                Message: $"{reference.Book} {reference.Chapter} possui {maxVerse} versículo(s) na {_catalog.Metadata.TranslationName}."));
        }

        int endVerse = reference.VerseEnd is int ve && ve > reference.VerseStart ? Math.Min(ve, maxVerse) : reference.VerseStart;
        List<string> lines = [];
        for (int v = reference.VerseStart; v <= endVerse; v++)
        {
            if (verses.TryGetValue(v, out string? txt) && !string.IsNullOrWhiteSpace(txt))
            {
                lines.Add(endVerse > reference.VerseStart ? $"{v}. {txt.Trim()}" : txt.Trim());
            }
        }

        if (lines.Count == 0)
        {
            return Task.FromResult(new BibleConsultationResult(
                BibleTextLookupStatus.PassageNotFound,
                Metadata: _catalog.Metadata,
                ConsultationChapterVerseCount: maxVerse,
                Message: $"{reference.Formatted} ausente na {_catalog.Metadata.TranslationName}."));
        }

        return Task.FromResult(new BibleConsultationResult(
            BibleTextLookupStatus.Found,
            Text: string.Join("\n", lines),
            Metadata: _catalog.Metadata,
            ConsultationChapterVerseCount: maxVerse));
    }

    private void EnsureLoaded()
    {
        if (_loadAttempted)
        {
            return;
        }

        lock (_loadGate)
        {
            if (_loadAttempted)
            {
                return;
            }

            _loadAttempted = true;
            string? path = _candidatePaths.FirstOrDefault(File.Exists);
            if (path is null)
            {
                return;
            }

            try
            {
                using FileStream fs = File.OpenRead(path);
                using Stream stream = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                    ? new GZipStream(fs, CompressionMode.Decompress)
                    : fs;
                using JsonDocument doc = JsonDocument.Parse(stream);
                JsonElement root = doc.RootElement;

                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("is_consultation_only", out JsonElement consultEl)
                    || consultEl.ValueKind != JsonValueKind.True)
                {
                    _loadError = $"Arquivo de consulta {Path.GetFileName(path)} não possui marcação 'is_consultation_only: true'.";
                    return;
                }

                string translationName = GetRequiredString(root, "translation_name") ?? "Tradução de consulta";
                string license = GetRequiredString(root, "license") ?? string.Empty;
                string attribution = GetRequiredString(root, "attribution") ?? string.Empty;
                string sourceUrl = GetRequiredString(root, "source_url") ?? string.Empty;

                if (string.IsNullOrWhiteSpace(license) || string.IsNullOrWhiteSpace(attribution))
                {
                    _loadError = $"Arquivo de consulta {Path.GetFileName(path)} sem metadados verificáveis de licença/atribuição.";
                    return;
                }

                if (!root.TryGetProperty("books", out JsonElement booksEl) || booksEl.ValueKind != JsonValueKind.Object)
                {
                    _loadError = $"Estrutura 'books' ausente em {Path.GetFileName(path)}.";
                    return;
                }

                Dictionary<string, Dictionary<int, Dictionary<int, string>>> books = new(StringComparer.Ordinal);
                foreach (JsonProperty bookProp in booksEl.EnumerateObject())
                {
                    if (bookProp.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    string normBook = TextNormalizer.Normalize(bookProp.Name);
                    Dictionary<int, Dictionary<int, string>> chapters = [];
                    foreach (JsonProperty chapProp in bookProp.Value.EnumerateObject())
                    {
                        if (!int.TryParse(chapProp.Name, out int chapNum) || chapNum <= 0 || chapProp.Value.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        Dictionary<int, string> verses = [];
                        foreach (JsonProperty verseProp in chapProp.Value.EnumerateObject())
                        {
                            if (int.TryParse(verseProp.Name, out int verseNum)
                                && verseNum > 0
                                && verseProp.Value.ValueKind == JsonValueKind.String)
                            {
                                string? txt = verseProp.Value.GetString();
                                if (!string.IsNullOrWhiteSpace(txt))
                                {
                                    verses[verseNum] = txt.Trim();
                                }
                            }
                        }

                        if (verses.Count > 0)
                        {
                            chapters[chapNum] = verses;
                        }
                    }

                    if (chapters.Count > 0)
                    {
                        books[normBook] = chapters;
                    }
                }

                BibleConsultationMetadata meta = new(translationName, license, attribution, sourceUrl);
                _catalog = new LoadedConsultationCatalog(meta, books);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                _loadError = $"Erro ao carregar base de consulta {Path.GetFileName(path)}: {ex.Message}";
            }
        }
    }

    private static string? GetRequiredString(JsonElement root, string prop) =>
        root.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()?.Trim()
            : null;

    private static IReadOnlyList<string> ResolveDefaultPaths()
    {
        List<string> paths = [];
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                string direct = Path.Combine(dir.FullName, "data", "bibles", "consultation", DefaultFileName);
                if (!paths.Contains(direct, StringComparer.Ordinal))
                {
                    paths.Add(direct);
                }

                if (File.Exists(Path.Combine(dir.FullName, "AgenteMultimidia.sln")))
                {
                    break;
                }

                dir = dir.Parent;
            }
        }

        return paths;
    }

    private sealed record LoadedConsultationCatalog(
        BibleConsultationMetadata Metadata,
        Dictionary<string, Dictionary<int, Dictionary<int, string>>> Books);
}
