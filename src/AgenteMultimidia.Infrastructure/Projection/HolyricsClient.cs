using System.Net.Http.Json;
using System.Text.Json;
using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Discovery;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Infrastructure.Projection;

public sealed record HolyricsPresentationInfo(
    string? Type,
    string? Id,
    string? Title,
    int? SlideIndex,
    Song? InlineSong);

/// <summary>
/// Cliente HTTP para o Holyrics API Server local (Arquivo > Configurações > API Server).
/// Referência: https://github.com/holyrics/API-Server
/// </summary>
public sealed class HolyricsClient : IProjectionController
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;
    private string _baseUrl;
    private string _token;

    public HolyricsClient(HttpClient httpClient, string baseUrl, string token, bool shadowMode = true)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _baseUrl = baseUrl.TrimEnd('/');
        _token = token;
        ShadowMode = shadowMode;
    }

    public string Name => "Holyrics (HTTP API)";
    public bool ShadowMode { get; set; }

    public void Configure(string baseUrl, string token)
    {
        _baseUrl = baseUrl.TrimEnd('/');
        _token = token;
    }

    public async Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            string? json = await GetCurrentPresentationJsonAsync(cancellationToken).ConfigureAwait(false);
            return json is not null;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (TaskCanceledException)
        {
            return false;
        }
    }

    public async Task<string?> GetCurrentPresentationJsonAsync(CancellationToken cancellationToken = default)
    {
        return await SendAsync("GetCurrentPresentation", new { }, mutating: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<HolyricsPresentationInfo?> GetCurrentPresentationAsync(CancellationToken cancellationToken = default)
    {
        string? raw = await GetCurrentPresentationJsonAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        using JsonDocument doc = JsonDocument.Parse(raw);
        JsonElement root = doc.RootElement.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.Object
            ? data
            : doc.RootElement;

        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? type = TryGetString(root, "type");
        string? id = TryGetString(root, "id") ?? TryGetString(root, "music_id") ?? TryGetString(root, "song_id");
        string? title = TryGetString(root, "name") ?? TryGetString(root, "title");
        int? slideIndex = TryGetInt(root, "slide_index") ?? TryGetInt(root, "index");

        IReadOnlyList<Slide> inlineSlides = ExtractSlides(root);
        Song? inlineSong = inlineSlides.Count > 0
            ? new Song(id ?? "holyrics-live", title ?? "Apresentação Holyrics", TryGetString(root, "artist") ?? string.Empty, inlineSlides)
            : null;

        return new HolyricsPresentationInfo(type, id, title, slideIndex, inlineSong);
    }

    private static string? TryGetString(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out JsonElement el))
        {
            return null;
        }

        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.ToString(),
            _ => null
        };
    }

    private static int? TryGetInt(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out JsonElement el))
        {
            return null;
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int n))
        {
            return n;
        }

        return el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out int parsed) ? parsed : null;
    }

    public async Task<Song?> GetSongAsync(string songId, CancellationToken cancellationToken = default)
    {
        string? raw = await SendAsync("GetSong", new { id = songId }, mutating: false, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        using JsonDocument doc = JsonDocument.Parse(raw);
        JsonElement root = doc.RootElement.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.Object
            ? data
            : doc.RootElement;

        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string id = root.TryGetProperty("id", out JsonElement idEl) ? idEl.ToString() : songId;
        string title = root.TryGetProperty("title", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String
            ? tEl.GetString() ?? songId
            : songId;
        string artist = root.TryGetProperty("artist", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String
            ? aEl.GetString() ?? string.Empty
            : string.Empty;

        IReadOnlyList<Slide> slides = ExtractSlides(root);
        return new Song(id, title, artist, slides);
    }

    public Task NextSlideAsync(CancellationToken cancellationToken = default) =>
        SendAsync("ActionNext", new { }, mutating: true, cancellationToken);

    public Task PreviousSlideAsync(CancellationToken cancellationToken = default) =>
        SendAsync("ActionPrevious", new { }, mutating: true, cancellationToken);

    public Task GoToIndexAsync(int index, CancellationToken cancellationToken = default) =>
        // Nota: validar o nome exato do campo `index` conforme a versão instalada do Holyrics.
        SendAsync("ActionGoToIndex", new { index }, mutating: true, cancellationToken);

    /// <summary>
    /// Ativa/desativa o F9 (ocultar texto / tela limpa) no Holyrics sem sair do slide atual.
    /// </summary>
    public Task SetTextHiddenAsync(bool hidden, CancellationToken cancellationToken = default) =>
        SendAsync("SetF9", new { enable = hidden }, mutating: true, cancellationToken);

    public Task ShowVerseAsync(BibleReference reference, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return SendAsync(
            "ShowVerse",
            new
            {
                references = reference.Formatted,
                version = reference.Version
            },
            mutating: true,
            cancellationToken);
    }

    /// <summary>
    /// Cria uma nova música no Holyrics (requer Holyrics Plan e permissão avançada de script).
    /// </summary>
    public Task CreateSongAsync(Song song, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(song);
        string lyrics = string.Join("\n\n", song.Items.Select(s => s.Text));
        return SendAsync(
            "CreateItem",
            new
            {
                type = "CreateSong",
                data = new { title = song.Title, artist = song.Artist, lyrics }
            },
            mutating: true,
            cancellationToken);
    }

    private async Task<string?> SendAsync(string action, object payload, bool mutating, CancellationToken cancellationToken)
    {
        if (mutating && ShadowMode)
        {
            return null;
        }

        string url = $"{_baseUrl}/api/{action}?token={Uri.EscapeDataString(_token)}";
        using HttpResponseMessage response = await _http.PostAsJsonAsync(url, payload, JsonOptions, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static IReadOnlyList<Slide> ExtractSlides(JsonElement root)
    {
        if (root.TryGetProperty("paragraphs", out JsonElement paragraphs) && paragraphs.ValueKind == JsonValueKind.Array)
        {
            List<Slide> slides = [];
            int idx = 0;
            foreach (JsonElement item in paragraphs.EnumerateArray())
            {
                string? text = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("text", out JsonElement t)
                    ? t.GetString()
                    : item.GetString();
                string? section = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("description", out JsonElement d)
                    ? d.GetString()
                    : null;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    slides.Add(new Slide(idx++, text.Trim(), section));
                }
            }

            if (slides.Count > 0)
            {
                return slides;
            }
        }

        if (root.TryGetProperty("lyrics", out JsonElement lyricsEl) && lyricsEl.ValueKind == JsonValueKind.String)
        {
            return LyricsFormatter.Format(lyricsEl.GetString() ?? string.Empty);
        }

        return [];
    }
}
