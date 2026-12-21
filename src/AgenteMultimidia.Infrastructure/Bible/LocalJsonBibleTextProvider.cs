using System.Collections.Concurrent;
using System.Text.Json;
using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Alignment;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Infrastructure.Bible;

/// <summary>
/// Provedor offline de texto bíblico a partir de arquivos JSON locais verificáveis por versão
/// (ex.: `data/bibles/ARA.json` ou `%AppData%/LyricMind/bibles/ARA.json`).
/// Regras estritas:
/// - Nunca inventa texto e nunca substitui uma versão ausente por outra tradução.
/// - Exige que o campo `version` do arquivo JSON corresponda exatamente à versão solicitada.
/// - Quando não há base local para a versão, retorna `VersionUnavailable` com estado claro.
/// </summary>
public sealed class LocalJsonBibleTextProvider : IBibleTextProvider
{
    private readonly IReadOnlyList<string> _searchDirectories;
    private readonly ConcurrentDictionary<string, LoadedBibleVersion?> _cache = new(StringComparer.OrdinalIgnoreCase);

    public LocalJsonBibleTextProvider(IEnumerable<string>? searchDirectories = null)
    {
        _searchDirectories = searchDirectories is not null
            ? [.. searchDirectories.Where(d => !string.IsNullOrWhiteSpace(d))]
            : ResolveDefaultDirectories();
    }

    public string Name => "Catálogo Bíblico Local (JSON)";

    public Task<BibleTextLookupResult> GetVerseTextAsync(
        BibleReference reference,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        cancellationToken.ThrowIfCancellationRequested();

        string version = (reference.Version ?? string.Empty).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(version))
        {
            return Task.FromResult(new BibleTextLookupResult(
                BibleTextLookupStatus.VersionUnavailable,
                SourceName: Name,
                Message: "Nenhuma versão bíblica selecionada."));
        }

        LoadedBibleVersion? catalog = LoadVersion(version, out string? loadError);
        if (loadError is not null)
        {
            return Task.FromResult(new BibleTextLookupResult(
                BibleTextLookupStatus.Error,
                SourceName: Name,
                Message: loadError));
        }

        if (catalog is null)
        {
            return Task.FromResult(new BibleTextLookupResult(
                BibleTextLookupStatus.VersionUnavailable,
                SourceName: Name,
                Message: $"Texto indisponível localmente para {version}. A API do Holyrics não retorna texto de versículos (include_slides é indisponível para versículos); forneça uma base local licenciada em data/bibles/{version}.json."));
        }

        string normBook = TextNormalizer.Normalize(reference.Book);
        if (!catalog.Books.TryGetValue(normBook, out Dictionary<int, Dictionary<int, string>>? chapters)
            || !chapters.TryGetValue(reference.Chapter, out Dictionary<int, string>? verses)
            || verses.Count == 0)
        {
            return Task.FromResult(new BibleTextLookupResult(
                BibleTextLookupStatus.OutOfChapterBounds,
                SourceName: catalog.SourceLabel,
                Message: $"{reference.Book} {reference.Chapter} não encontrado na base local {version}."));
        }

        int maxVerse = verses.Keys.Max();
        int endVerse = reference.VerseEnd is int ve && ve > reference.VerseStart ? ve : reference.VerseStart;

        if (reference.VerseStart < 1 || reference.VerseStart > maxVerse)
        {
            return Task.FromResult(new BibleTextLookupResult(
                BibleTextLookupStatus.OutOfChapterBounds,
                SourceName: catalog.SourceLabel,
                ChapterVerseCount: maxVerse,
                Message: $"{reference.Book} {reference.Chapter} possui {maxVerse} versículo(s) em {version} (solicitado v.{reference.VerseStart})."));
        }

        int clampedEnd = Math.Min(endVerse, maxVerse);
        List<string> lines = [];
        for (int v = reference.VerseStart; v <= clampedEnd; v++)
        {
            if (verses.TryGetValue(v, out string? verseText) && !string.IsNullOrWhiteSpace(verseText))
            {
                lines.Add(clampedEnd > reference.VerseStart ? $"{v}. {verseText.Trim()}" : verseText.Trim());
            }
        }

        if (lines.Count == 0)
        {
            return Task.FromResult(new BibleTextLookupResult(
                BibleTextLookupStatus.PassageNotFound,
                SourceName: catalog.SourceLabel,
                ChapterVerseCount: maxVerse,
                Message: $"Versículo {reference.Formatted} ausente na base local {version}."));
        }

        return Task.FromResult(new BibleTextLookupResult(
            BibleTextLookupStatus.Found,
            Text: string.Join("\n", lines),
            SourceName: catalog.SourceLabel,
            ChapterVerseCount: maxVerse));
    }

    public Task<int?> GetChapterVerseCountAsync(
        string book,
        int chapter,
        string version,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(version))
        {
            return Task.FromResult<int?>(null);
        }

        LoadedBibleVersion? catalog = LoadVersion(version.Trim().ToUpperInvariant(), out _);
        if (catalog is null)
        {
            return Task.FromResult<int?>(null);
        }

        string normBook = TextNormalizer.Normalize(book);
        if (catalog.Books.TryGetValue(normBook, out Dictionary<int, Dictionary<int, string>>? chapters)
            && chapters.TryGetValue(chapter, out Dictionary<int, string>? verses)
            && verses.Count > 0)
        {
            return Task.FromResult<int?>(verses.Keys.Max());
        }

        return Task.FromResult<int?>(null);
    }

    private LoadedBibleVersion? LoadVersion(string version, out string? error)
    {
        error = null;
        if (_cache.TryGetValue(version, out LoadedBibleVersion? cached))
        {
            return cached;
        }

        string? filePath = FindVersionFile(version);
        if (filePath is null)
        {
            return null;
        }

        try
        {
            using FileStream stream = File.OpenRead(filePath);
            using JsonDocument doc = JsonDocument.Parse(stream);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = $"Arquivo {Path.GetFileName(filePath)} inválido para a versão {version}.";
                return null;
            }

            string? declaredVersion = root.TryGetProperty("version", out JsonElement verEl) && verEl.ValueKind == JsonValueKind.String
                ? verEl.GetString()?.Trim().ToUpperInvariant()
                : null;

            if (!string.Equals(declaredVersion, version, StringComparison.OrdinalIgnoreCase))
            {
                error = $"Versão declarada em {Path.GetFileName(filePath)} ({declaredVersion ?? "ausente"}) não corresponde a {version}.";
                return null;
            }

            if (!root.TryGetProperty("books", out JsonElement booksEl) || booksEl.ValueKind != JsonValueKind.Object)
            {
                error = $"Estrutura 'books' ausente em {Path.GetFileName(filePath)}.";
                return null;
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

            LoadedBibleVersion loaded = new(version, $"Base local ({Path.GetFileName(filePath)})", books);
            _cache[version] = loaded;
            return loaded;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            error = $"Erro ao ler catálogo bíblico local {Path.GetFileName(filePath)}: {ex.Message}";
            return null;
        }
    }

    private string? FindVersionFile(string version)
    {
        foreach (string dir in _searchDirectories)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (string name in new[] { $"{version}.json", $"{version.ToLowerInvariant()}.json" })
            {
                string candidate = Path.Combine(dir, name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static IReadOnlyList<string> ResolveDefaultDirectories()
    {
        List<string> dirs = [];
        foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "AgenteMultimidia.sln")))
                {
                    dirs.Add(Path.Combine(dir.FullName, "data", "bibles"));
                    break;
                }

                dir = dir.Parent;
            }
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            dirs.Add(Path.Combine(appData, "LyricMind", "bibles"));
        }

        return dirs.Distinct(StringComparer.Ordinal).ToList();
    }

    private sealed record LoadedBibleVersion(
        string Version,
        string SourceLabel,
        Dictionary<string, Dictionary<int, Dictionary<int, string>>> Books);
}
