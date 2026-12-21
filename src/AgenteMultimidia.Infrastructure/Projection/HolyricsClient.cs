using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Discovery;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Infrastructure.Projection;

public sealed record HolyricsPresentationInfo(
    string? Type,
    string? Id,
    string? Title,
    int? SlideIndex,
    Song? InlineSong,
    bool HasSlideNumberGaps = false);

public sealed record HolyricsConnectionResult(
    bool Success,
    int? StatusCode,
    string Summary,
    string? DiagnosticDetail = null);

public sealed record HolyricsSongSummary(
    string Id,
    string Title,
    string Artist = "")
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(Artist) ? Title : $"{Title} · {Artist}";
    public override string ToString() => DisplayLabel;
}

/// <summary>
/// Cliente HTTP para o Holyrics API Server local (Arquivo > Configurações > API Server).
/// Referência: https://github.com/holyrics/API-Server
/// </summary>
public sealed partial class HolyricsClient : IProjectionController
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;
    private string _baseUrl = string.Empty;
    private string _token = string.Empty;

    [GeneratedRegex(@"([?&]token=)[^&\s""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex TokenQueryRegex();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex HtmlBreakRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Compiled)]
    private static partial Regex HtmlTagRegex();

    public HolyricsClient(HttpClient httpClient, string baseUrl, string token, bool shadowMode = true)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        Configure(baseUrl, token);
        ShadowMode = shadowMode;
    }

    public string Name => "Holyrics (HTTP API)";
    public bool ShadowMode { get; set; }
    public string NormalizedBaseUrl => _baseUrl;

    public void Configure(string? baseUrl, string? token)
    {
        _baseUrl = NormalizeBaseUrl(baseUrl);
        _token = (token ?? string.Empty).Trim();
    }

    /// <summary>
    /// Normaliza a URL base do Holyrics: remove espaços, garante esquema http:// se ausente
    /// e remove sufixos acidentais como /api ou /api/GetCurrentPresentation e query strings.
    /// </summary>
    public static string NormalizeBaseUrl(string? rawBaseUrl)
    {
        string trimmed = (rawBaseUrl ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return string.Empty;
        }

        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            trimmed = "http://" + trimmed;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            return trimmed.TrimEnd('/');
        }

        string path = uri.AbsolutePath.TrimEnd('/');
        int apiIdx = path.IndexOf("/api", StringComparison.OrdinalIgnoreCase);
        if (apiIdx >= 0 && (apiIdx + 4 == path.Length || path[apiIdx + 4] == '/'))
        {
            path = path[..apiIdx].TrimEnd('/');
        }

        string authority = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        return $"{uri.Scheme}://{authority}{path}";
    }

    /// <summary>
    /// Remove qualquer valor de token em query strings antes de exibir mensagens de diagnóstico na UI.
    /// </summary>
    public static string SanitizeMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return string.Empty;
        }

        return TokenQueryRegex().Replace(message, "$1***");
    }

    public async Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        HolyricsConnectionResult result = await TestConnectionDetailedAsync(cancellationToken).ConfigureAwait(false);
        return result.Success;
    }

    public async Task<HolyricsConnectionResult> TestConnectionDetailedAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_baseUrl)
            || !Uri.TryCreate(_baseUrl, UriKind.Absolute, out Uri? baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            return new HolyricsConnectionResult(
                false,
                null,
                "URL do Holyrics inválida ou vazia. Exemplo: http://192.168.1.50:8091");
        }

        string url = BuildActionUrl("GetCurrentPresentation");

        try
        {
            using HttpRequestMessage request = CreateJsonPostRequest(url, new { });
            using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            int code = (int)response.StatusCode;
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                string summary = response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                        $"Holyrics recusou a autenticação (HTTP {code}). Confira o token e a permissão GetCurrentPresentation.",
                    HttpStatusCode.NotFound =>
                        $"Endpoint /api/GetCurrentPresentation não encontrado (HTTP 404). Confira a porta e se o API Server está ativo.",
                    _ =>
                        $"Holyrics respondeu HTTP {code} ({response.ReasonPhrase ?? response.StatusCode.ToString()})."
                };

                string? detail = ExtractErrorMessage(body);
                return new HolyricsConnectionResult(false, code, summary, detail);
            }

            if (TryDetectApiError(body, out string? apiError))
            {
                return new HolyricsConnectionResult(
                    false,
                    code,
                    $"Holyrics respondeu HTTP {code}, mas com erro da API: {apiError}",
                    "Verifique o token e se a ação GetCurrentPresentation está liberada no Holyrics.");
            }

            return new HolyricsConnectionResult(
                true,
                code,
                $"Conexão com o Holyrics API Server confirmada (HTTP {code})!");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new HolyricsConnectionResult(
                false,
                null,
                "Tempo esgotado ao conectar ao Holyrics (timeout).",
                "Confira se o IP/porta estão corretos, se ambos estão na mesma rede e se o Firewall do Windows libera a porta.");
        }
        catch (HttpRequestException ex)
        {
            SocketException? socketEx = FindSocketException(ex);
            string summary = socketEx?.SocketErrorCode switch
            {
                SocketError.ConnectionRefused =>
                    "Conexão recusada pelo host (ConnectionRefused). Confira a porta e se o API Server do Holyrics está ativo.",
                SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.AccessDenied =>
                    "Sem rota/acesso à rede local para o IP do Holyrics.",
                SocketError.HostNotFound =>
                    "Host não encontrado. Confira o endereço IPv4 informado.",
                _ =>
                    $"Erro de rede ao conectar ao Holyrics: {SanitizeMessage(ex.Message)}"
            };

            string? detail = socketEx?.SocketErrorCode is SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.AccessDenied
                ? "No macOS, verifique Ajustes do Sistema > Privacidade e Segurança > Rede Local para o LyricMind, além do Firewall do Windows."
                : socketEx is not null
                    ? $"SocketError: {socketEx.SocketErrorCode}"
                    : null;

            return new HolyricsConnectionResult(false, (int?)ex.StatusCode, summary, detail);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UriFormatException)
        {
            return new HolyricsConnectionResult(
                false,
                null,
                $"URL inválida para o Holyrics: {SanitizeMessage(ex.Message)}");
        }
    }

    public Task<string?> GetCurrentPresentationJsonAsync(CancellationToken cancellationToken = default) =>
        GetCurrentPresentationJsonAsync(includeSlides: true, cancellationToken);

    public Task<string?> GetCurrentPresentationJsonAsync(bool includeSlides, CancellationToken cancellationToken = default) =>
        SendAsync(
            "GetCurrentPresentation",
            includeSlides ? new { include_slides = true } : new { },
            mutating: false,
            cancellationToken);

    public async Task<HolyricsPresentationInfo?> GetCurrentPresentationAsync(
        bool includeSlides = true,
        CancellationToken cancellationToken = default)
    {
        string? raw = await GetCurrentPresentationJsonAsync(includeSlides, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw) || TryDetectApiError(raw, out _))
        {
            return null;
        }

        using JsonDocument doc = JsonDocument.Parse(raw);
        JsonElement root;
        if (doc.RootElement.TryGetProperty("data", out JsonElement data))
        {
            if (data.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                return null;
            }

            if (data.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            root = data;
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            root = doc.RootElement;
        }
        else
        {
            return null;
        }

        string? type = TryGetString(root, "type");
        string? id = TryGetString(root, "song_id")
            ?? TryGetString(root, "id")
            ?? TryGetString(root, "music_id")
            ?? TryGetString(root, "item_id");
        string? title = TryGetString(root, "name") ?? TryGetString(root, "title");
        string artist = TryGetString(root, "artist") ?? string.Empty;

        // Documentação oficial (GetCurrentPresentation): `include_slides` é indisponível para
        // apresentações de versículos (`type == "verse"` / `"bible"`). Nunca tratar slides de música como texto bíblico.
        bool isVersePresentation = string.Equals(type, "verse", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "bible", StringComparison.OrdinalIgnoreCase);

        (IReadOnlyList<Slide> inlineSlides, Dictionary<int, int> numberToIndex, bool hasNumberGaps) = isVersePresentation
            ? ([], [], false)
            : ExtractSlides(root);

        int? slideIndex = ResolveZeroBasedSlideIndex(root, numberToIndex);

        Song? inlineSong = !isVersePresentation && inlineSlides.Count > 0
            ? new Song(id ?? $"holyrics:{title ?? type ?? "live"}", title ?? "Apresentação Holyrics", artist, inlineSlides)
            : null;

        return new HolyricsPresentationInfo(type, id, title, slideIndex, inlineSong, hasNumberGaps);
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
        // API oficial do Holyrics (GetSong): POST /api/GetSong espera {"id": "..."}
        string? raw = await SendAsync("GetSong", new { id = songId }, mutating: false, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw) || TryDetectApiError(raw, out _))
        {
            return null;
        }

        using JsonDocument doc = JsonDocument.Parse(raw);
        JsonElement root;
        if (doc.RootElement.TryGetProperty("data", out JsonElement data))
        {
            if (data.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            root = data;
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            root = doc.RootElement;
        }
        else
        {
            return null;
        }

        string id = TryGetString(root, "song_id") ?? TryGetString(root, "id") ?? songId;
        string title = TryGetString(root, "title") ?? TryGetString(root, "name") ?? songId;
        string artist = TryGetString(root, "artist") ?? string.Empty;

        (IReadOnlyList<Slide> slides, _, _) = ExtractSlides(root);
        return new Song(id, title, artist, slides);
    }

    /// <summary>
    /// Pesquisa músicas na base do Holyrics por título e/ou trecho da letra.
    /// Documentação oficial (README #searchlyrics): POST /api/SearchLyrics (v2.19.0+)
    /// com payload {"text": "...", "lyrics": true|false}.
    /// </summary>
    public async Task<IReadOnlyList<HolyricsSongSummary>> SearchSongsAsync(
        string query,
        bool searchInLyrics = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        string? raw = await SendAsync(
            "SearchLyrics",
            new { text = query.Trim(), lyrics = searchInLyrics },
            mutating: false,
            cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(raw) || TryDetectApiError(raw, out _))
        {
            return [];
        }

        using JsonDocument doc = JsonDocument.Parse(raw);
        JsonElement listElement;
        if (doc.RootElement.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.Array)
        {
            listElement = data;
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            listElement = doc.RootElement;
        }
        else
        {
            return [];
        }

        List<HolyricsSongSummary> results = [];
        HashSet<string> seenIds = new(StringComparer.Ordinal);
        foreach (JsonElement item in listElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? id = TryGetString(item, "id") ?? TryGetString(item, "song_id");
            string? title = TryGetString(item, "title") ?? TryGetString(item, "name");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title) || !seenIds.Add(id))
            {
                continue;
            }

            string artist = TryGetString(item, "artist") ?? string.Empty;
            results.Add(new HolyricsSongSummary(id, title.Trim(), artist.Trim()));
            if (results.Count >= 20)
            {
                break;
            }
        }

        return results;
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

    /// <summary>
    /// Inicia/reabre uma apresentação de letra de música no Holyrics pelo ID real do item.
    /// Documentação oficial (README #showlyrics): ação ShowLyrics (alias ShowSong, v2.19.0+).
    /// `initial_index` (0-based, v2.23.0+) só é enviado quando &gt; 0 para manter compatibilidade com v2.19.0+.
    /// Método documentado sem retorno (aceita HTTP 200 com corpo vazio ou status=ok; falha em status=error ou HTTP != 2xx).
    /// </summary>
    public Task ShowSongAsync(string songId, int? initialIndex = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(songId))
        {
            throw new ArgumentException("ID real da música no Holyrics é obrigatório para ShowLyrics.", nameof(songId));
        }

        string cleanId = songId.Trim();
        object payload = initialIndex is int idx && idx > 0
            ? new { id = cleanId, initial_index = idx }
            : new { id = cleanId };

        return SendAsync("ShowLyrics", payload, mutating: true, cancellationToken);
    }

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

    private string BuildActionUrl(string action) =>
        $"{_baseUrl}/api/{action}?token={Uri.EscapeDataString(_token)}";

    private static HttpRequestMessage CreateJsonPostRequest(string url, object payload)
    {
        // Usa ByteArrayContent com Content-Length explícito (evita Transfer-Encoding: chunked do JsonContent,
        // que servidores HTTP embarcados em Java podem rejeitar ou travar) e Content-Type application/json puro.
        byte[] bodyBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        ByteArrayContent content = new(bodyBytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Headers.ContentLength = bodyBytes.Length;

        HttpRequestMessage request = new(HttpMethod.Post, url)
        {
            Content = content
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private async Task<string?> SendAsync(string action, object payload, bool mutating, CancellationToken cancellationToken)
    {
        if (mutating && ShadowMode)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(_baseUrl))
        {
            throw new InvalidOperationException("URL base do Holyrics não configurada.");
        }

        string url = BuildActionUrl(action);
        using HttpRequestMessage request = CreateJsonPostRequest(url, payload);
        using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string? detail = ExtractErrorMessage(body);
            string suffix = string.IsNullOrWhiteSpace(detail) ? string.Empty : $" — {detail}";
            throw new HttpRequestException(
                $"Holyrics retornou HTTP {(int)response.StatusCode} ({response.ReasonPhrase ?? response.StatusCode.ToString()}) na ação {action}{suffix}.",
                inner: null,
                statusCode: response.StatusCode);
        }

        if (TryDetectApiError(body, out string? apiError))
        {
            throw new HttpRequestException(
                $"Holyrics retornou erro da API na ação {action} (HTTP {(int)response.StatusCode}): {apiError}",
                inner: null,
                statusCode: response.StatusCode);
        }

        return body;
    }

    private static SocketException? FindSocketException(Exception ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is SocketException se)
            {
                return se;
            }
        }

        return null;
    }

    private static bool TryDetectApiError(string body, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (doc.RootElement.TryGetProperty("status", out JsonElement statusEl)
                && statusEl.ValueKind == JsonValueKind.String)
            {
                string status = statusEl.GetString() ?? string.Empty;
                if (!status.Equals("ok", StringComparison.OrdinalIgnoreCase)
                    && !status.Equals("success", StringComparison.OrdinalIgnoreCase))
                {
                    errorMessage = ExtractErrorMessage(body) ?? $"status={status}";
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            // Resposta não-JSON em HTTP 200: aceita como conectividade básica.
        }

        return false;
    }

    private static string? ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (string prop in new[] { "error", "message", "msg", "status" })
                {
                    if (doc.RootElement.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String)
                    {
                        string? val = el.GetString();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            return SanitizeMessage(val);
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Ignora corpo não-JSON.
        }

        return null;
    }

    private static int? ResolveZeroBasedSlideIndex(JsonElement root, Dictionary<int, int> numberToIndex)
    {
        // Campo oficial de GetCurrentPresentation: slide_number (1-based) -> index (0-based para ActionGoToIndex)
        if (TryGetInt(root, "slide_number") is int oneBased && oneBased > 0)
        {
            return numberToIndex.TryGetValue(oneBased, out int mapped) ? mapped : oneBased - 1;
        }

        // Fallbacks 0-based caso alguma versão/integração envie slide_index ou index
        return TryGetInt(root, "slide_index")
            ?? TryGetInt(root, "current_slide_index")
            ?? TryGetInt(root, "index");
    }

    private sealed record RawSlideEntry(int ArrayOrder, int? Number, string Text, string? Section);

    private static (IReadOnlyList<Slide> Slides, Dictionary<int, int> NumberToIndex, bool HasNumberGaps) ExtractSlides(JsonElement root)
    {
        Dictionary<int, int> numberToIndex = [];
        bool hasNumberGaps = false;

        // 1. Schema oficial de PresentationSlideInfo (GetCurrentPresentation com include_slides=true):
        //    data.slides[] com number (1-based), text e slide_description
        if (root.TryGetProperty("slides", out JsonElement slidesEl) && slidesEl.ValueKind == JsonValueKind.Array)
        {
            List<RawSlideEntry> rawEntries = [];
            bool hasAnyText = false;
            int order = 0;

            foreach (JsonElement item in slidesEl.EnumerateArray())
            {
                int? number = null;
                string rawText = string.Empty;
                string? section = null;

                if (item.ValueKind == JsonValueKind.Object)
                {
                    number = TryGetInt(item, "number");
                    rawText = TryGetString(item, "text")
                        ?? TryGetString(item, "text_plain")
                        ?? TryGetString(item, "content")
                        ?? string.Empty;
                    section = TryGetString(item, "slide_description")
                        ?? TryGetString(item, "description")
                        ?? TryGetString(item, "section");
                }
                else if (item.ValueKind == JsonValueKind.String)
                {
                    rawText = item.GetString() ?? string.Empty;
                }

                string cleaned = CleanSlideText(rawText);
                if (!string.IsNullOrWhiteSpace(cleaned))
                {
                    hasAnyText = true;
                }

                rawEntries.Add(new RawSlideEntry(order++, number, cleaned, section));
            }

            if (hasAnyText)
            {
                // Ordena por `number` (1-based) somente quando todos possuem `number` positivo e único;
                // caso contrário preserva exatamente a ordem recebida no array sem descartar slides vazios ou duplicados.
                bool canSortByNumber = rawEntries.All(e => e.Number is > 0)
                    && rawEntries.Select(e => e.Number!.Value).Distinct().Count() == rawEntries.Count;

                IEnumerable<RawSlideEntry> ordered = canSortByNumber
                    ? rawEntries.OrderBy(e => e.Number!.Value)
                    : rawEntries;

                List<Slide> slides = new(rawEntries.Count);
                int zeroBasedIdx = 0;
                foreach (RawSlideEntry entry in ordered)
                {
                    slides.Add(new Slide(zeroBasedIdx, entry.Text, entry.Section));
                    if (entry.Number is int n && n > 0 && !numberToIndex.ContainsKey(n))
                    {
                        numberToIndex[n] = zeroBasedIdx;
                        if (n != zeroBasedIdx + 1)
                        {
                            hasNumberGaps = true;
                        }
                    }

                    zeroBasedIdx++;
                }

                return (slides, numberToIndex, hasNumberGaps);
            }
        }

        // 2. Formato alternativo (ex.: GetSong / paragraphs): data.paragraphs[]
        if (root.TryGetProperty("paragraphs", out JsonElement paragraphs) && paragraphs.ValueKind == JsonValueKind.Array)
        {
            List<Slide> slides = [];
            int idx = 0;
            foreach (JsonElement item in paragraphs.EnumerateArray())
            {
                string? text = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("text", out JsonElement t)
                    ? t.GetString()
                    : item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                string? section = item.ValueKind == JsonValueKind.Object
                    ? TryGetString(item, "slide_description") ?? TryGetString(item, "description")
                    : null;
                string cleaned = CleanSlideText(text);
                if (!string.IsNullOrWhiteSpace(cleaned))
                {
                    slides.Add(new Slide(idx++, cleaned, section));
                }
            }

            if (slides.Count > 0)
            {
                return (slides, numberToIndex, false);
            }
        }

        // 3. Fallback: texto corrido em data.lyrics
        if (root.TryGetProperty("lyrics", out JsonElement lyricsEl) && lyricsEl.ValueKind == JsonValueKind.String)
        {
            return (LyricsFormatter.Format(CleanSlideText(lyricsEl.GetString())), numberToIndex, false);
        }

        return ([], numberToIndex, false);
    }

    private static string CleanSlideText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string normalized = HtmlBreakRegex().Replace(raw, "\n");
        normalized = HtmlTagRegex().Replace(normalized, string.Empty);
        normalized = normalized.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return normalized.Trim();
    }
}
