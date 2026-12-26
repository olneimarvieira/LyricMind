using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Core.Orchestration;
using AgenteMultimidia.Infrastructure.Projection;

namespace AgenteMultimidia.Core.Tests;

public sealed class HolyricsClientAndRunnerTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<RecordedRequest> Calls { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage>? CustomResponder { get; set; }
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? AsyncResponder { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            string url = request.RequestUri?.ToString() ?? string.Empty;
            long? contentLength = request.Content?.Headers.ContentLength;
            string? contentType = request.Content?.Headers.ContentType?.MediaType;
            lock (Calls)
            {
                Calls.Add(new RecordedRequest(request.Method, url, body, contentLength, contentType));
            }

            if (AsyncResponder is not null)
            {
                return await AsyncResponder(request, cancellationToken).ConfigureAwait(false);
            }

            if (CustomResponder is not null)
            {
                return CustomResponder(request);
            }

            string responseJson = url.Contains("GetSong", StringComparison.Ordinal)
                ? """{"data":{"id":"42","title":"Hino","lyrics":"[Verso]\nAbrimos o coracao\n\n[Refrao]\nBrilha Tua luz"}}"""
                : url.Contains("GetCurrentPresentation", StringComparison.Ordinal)
                    ? """{"status":"ok","data":{"type":"MUSIC","id":"42","name":"Cântico de Demonstração","slide_index":1}}"""
                    : """{"status":"ok"}""";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        string Url,
        string Body,
        long? ContentLength,
        string? ContentType);

    [Fact]
    public async Task ShadowMode_BlocksWritesButAllowsReads()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8080", "tok", shadowMode: true);

        await client.NextSlideAsync();
        await client.ShowVerseAsync(new BibleReference("Isaías", 55, 3, null, "ARA"));
        Assert.Empty(handler.Calls);

        Song? song = await client.GetSongAsync("42");
        Assert.NotNull(song);
        Assert.Equal(2, song.Items.Count);
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task Runner_PauseBlocksAdvanceUntilResumed()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8080", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client);

        Song song = new("1", "Teste", "", [
            new Slide(0, "Com fe e gratidao\nAbrimos o coracao"),
            new Slide(1, "Brilha Tua luz")
        ]);
        runner.LoadSong(song);

        runner.Pause();
        Assert.Null(await runner.OnTranscriptAsync(new TranscriptChunk("abrimos o coracao", 2.0)));
        Assert.Empty(handler.Calls);

        runner.Resume(currentIndex: 0);
        AlignmentDecision? dec = await runner.OnTranscriptAsync(new TranscriptChunk("abrimos o coracao", 5.0));
        Assert.NotNull(dec);
        Assert.Equal(AlignmentAction.Advance, dec.Action);
        Assert.Contains("ActionGoToIndex", handler.Calls[0].Url, StringComparison.Ordinal);
        Assert.Equal("""{"index":1}""", handler.Calls[0].Body);
    }

    [Fact]
    public async Task Runner_HidesTextWithF9OnInstrumentalAndRestoresOnVocal()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8080", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client) { InstrumentalHideSeconds = 5.0 };

        Song song = new("1", "Teste", "", [
            new Slide(0, "Com fe e gratidao\nAbrimos o coracao"),
            new Slide(1, "Brilha Tua luz")
        ]);
        runner.LoadSong(song);

        await runner.OnTranscriptAsync(new TranscriptChunk("com fe e gratidao", 1.0));
        await runner.OnSilenceTickAsync(7.0);

        Assert.True(runner.IsTextHidden);
        Assert.Contains(handler.Calls, c => c.Url.Contains("SetF9", StringComparison.Ordinal) && c.Body.Contains("true", StringComparison.Ordinal));

        await runner.OnTranscriptAsync(new TranscriptChunk("com fe e gratidao", 10.0));
        Assert.False(runner.IsTextHidden);
        Assert.Contains(handler.Calls, c => c.Url.Contains("SetF9", StringComparison.Ordinal) && c.Body.Contains("false", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetCurrentPresentation_ParsesActiveMusicMetadata()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8080", "tok", shadowMode: true);

        HolyricsPresentationInfo? info = await client.GetCurrentPresentationAsync();
        Assert.NotNull(info);
        Assert.Equal("MUSIC", info.Type);
        Assert.Equal("42", info.Id);
        Assert.Equal("Cântico de Demonstração", info.Title);
        Assert.Equal(1, info.SlideIndex);
    }

    [Fact]
    public async Task TestConnectionDetailed_SendsExplicitContentLengthAndApplicationJson()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "mock-token", shadowMode: true);

        HolyricsConnectionResult result = await client.TestConnectionDetailedAsync();

        Assert.True(result.Success);
        Assert.Equal(200, result.StatusCode);
        Assert.Single(handler.Calls);
        RecordedRequest req = handler.Calls[0];
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("http://127.0.0.1:8091/api/GetCurrentPresentation?token=mock-token", req.Url);
        Assert.Equal("{}", req.Body);
        Assert.Equal(2, req.ContentLength);
        Assert.Equal("application/json", req.ContentType);
    }

    [Theory]
    [InlineData(" 192.168.1.50:8091 ", " tok-123 \n", "http://192.168.1.50:8091/api/GetCurrentPresentation?token=tok-123")]
    [InlineData("http://192.168.1.50:8091/api/", "tok-123", "http://192.168.1.50:8091/api/GetCurrentPresentation?token=tok-123")]
    [InlineData("http://192.168.1.50:8091/api/GetCurrentPresentation?token=old", "tok-123", "http://192.168.1.50:8091/api/GetCurrentPresentation?token=tok-123")]
    public async Task Configure_NormalizesUrlAndTrimsToken(string rawUrl, string rawToken, string expectedUrl)
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, rawUrl, rawToken, shadowMode: true);

        HolyricsConnectionResult result = await client.TestConnectionDetailedAsync();

        Assert.True(result.Success);
        Assert.Single(handler.Calls);
        Assert.Equal(expectedUrl, handler.Calls[0].Url);
    }

    [Fact]
    public async Task TestConnectionDetailed_DetectsHttp200ApiStatusError()
    {
        RecordingHandler handler = new()
        {
            CustomResponder = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status":"error","error":"Invalid token"}""", Encoding.UTF8, "application/json")
            }
        };
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "bad-tok", shadowMode: true);

        HolyricsConnectionResult result = await client.TestConnectionDetailedAsync();

        Assert.False(result.Success);
        Assert.Equal(200, result.StatusCode);
        Assert.Contains("Invalid token", result.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("bad-tok", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TestConnectionDetailed_ReportsHttp401WithoutLeakingToken()
    {
        RecordingHandler handler = new()
        {
            CustomResponder = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"error":"Unauthorized"}""", Encoding.UTF8, "application/json")
            }
        };
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "secret-mock-token", shadowMode: true);

        HolyricsConnectionResult result = await client.TestConnectionDetailedAsync();

        Assert.False(result.Success);
        Assert.Equal(401, result.StatusCode);
        Assert.Contains("401", result.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-mock-token", result.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-mock-token", result.DiagnosticDetail ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TestConnectionDetailed_ReportsLocalNetworkSocketErrorAndSanitizesToken()
    {
        RecordingHandler handler = new()
        {
            CustomResponder = _ => throw new HttpRequestException(
                "No route to host (http://192.168.1.50:8091/api/GetCurrentPresentation?token=super-secret-value)",
                new SocketException((int)SocketError.HostUnreachable))
        };
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://192.168.1.50:8091", "super-secret-value", shadowMode: true);

        HolyricsConnectionResult result = await client.TestConnectionDetailedAsync();

        Assert.False(result.Success);
        Assert.Contains("rede local", result.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Rede Local", result.DiagnosticDetail ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-value", result.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-value", result.DiagnosticDetail ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TestConnectionDetailed_HandlesEmptyUrlGracefully()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "   ", "tok", shadowMode: true);

        HolyricsConnectionResult result = await client.TestConnectionDetailedAsync();

        Assert.False(result.Success);
        Assert.Empty(handler.Calls);
        Assert.Contains("inválida ou vazia", result.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SanitizeMessage_RedactsTokenQueryParam()
    {
        string clean = HolyricsClient.SanitizeMessage("Failed POST http://127.0.0.1:8091/api/GetCurrentPresentation?token=abc123XYZ&foo=1");
        Assert.DoesNotContain("abc123XYZ", clean, StringComparison.Ordinal);
        Assert.Contains("token=***", clean, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetCurrentPresentation_MapsOfficialSchemaWithBlankSlideDuplicateLyricsAndZeroBasedActionGoToIndex()
    {
        RecordingHandler handler = new()
        {
            CustomResponder = req =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                string payload = url.Contains("GetCurrentPresentation", StringComparison.Ordinal)
                    ? """
                      {
                        "status": "ok",
                        "data": {
                          "type": "MUSIC",
                          "id": "song-99",
                          "name": "Cântico de Demonstração",
                          "slide_number": 4,
                          "total_slides": 4,
                          "slides": [
                            { "number": 1, "text": "", "slide_description": "Capa" },
                            { "number": 2, "text": "Toda honra e gratidão<br>Cantaremos sem cessar", "slide_description": "Refrão" },
                            { "number": 3, "text": "Ao romper da nova aurora\nErgue-se nossa voz", "slide_description": "Verso 1" },
                            { "number": 4, "text": "Toda honra e gratidão<br>Cantaremos sem cessar", "slide_description": "Refrão" }
                          ]
                        }
                      }
                      """
                    : """{"status":"ok"}""";

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
            }
        };
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);

        HolyricsPresentationInfo? info = await client.GetCurrentPresentationAsync(includeSlides: true);

        Assert.Single(handler.Calls);
        Assert.Equal("""{"include_slides":true}""", handler.Calls[0].Body);
        Assert.NotNull(info);
        Assert.Equal("song-99", info.Id);
        Assert.Equal("Cântico de Demonstração", info.Title);
        Assert.Equal(3, info.SlideIndex); // slide_number 4 (1-based) -> index 3 (0-based)
        Assert.NotNull(info.InlineSong);
        Assert.Equal(4, info.InlineSong.Items.Count);

        // Posições preservadas: slide vazio na posição 0 + letras duplicadas nas posições 1 e 3
        Assert.Equal(0, info.InlineSong.Items[0].Index);
        Assert.Equal(string.Empty, info.InlineSong.Items[0].Text);
        Assert.Equal("Capa", info.InlineSong.Items[0].Section);

        Assert.Equal(1, info.InlineSong.Items[1].Index);
        Assert.Equal("Toda honra e gratidão\nCantaremos sem cessar", info.InlineSong.Items[1].Text);
        Assert.Equal("Refrão", info.InlineSong.Items[1].Section);
        Assert.True(info.InlineSong.Items[1].IsChorusLike);

        Assert.Equal(2, info.InlineSong.Items[2].Index);
        Assert.Equal("Verso 1", info.InlineSong.Items[2].Section);

        Assert.Equal(3, info.InlineSong.Items[3].Index);
        Assert.Equal(info.InlineSong.Items[1].Text, info.InlineSong.Items[3].Text);
        Assert.Equal("Refrão", info.InlineSong.Items[3].Section);

        // Valida mapeamento 0-based no envio de ActionGoToIndex via LiveProjectionRunner
        LiveProjectionRunner runner = new(client);
        runner.LoadSong(info.InlineSong, startIndex: info.SlideIndex!.Value);
        await runner.SyncManualSlideAsync(3);

        Assert.Equal(2, handler.Calls.Count);
        Assert.Contains("ActionGoToIndex", handler.Calls[1].Url, StringComparison.Ordinal);
        Assert.Equal("""{"index":3}""", handler.Calls[1].Body);
    }

    [Fact]
    public async Task GetCurrentPresentation_OrdersSlidesByNumberAndMapsSlideNumberToZeroBasedIndex()
    {
        RecordingHandler handler = new()
        {
            CustomResponder = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "status": "ok",
                      "data": {
                        "type": "MUSIC",
                        "song_id": "101",
                        "name": "Hino Fora de Ordem",
                        "slide_number": 2,
                        "slides": [
                          { "number": 3, "text": "Terceiro slide", "slide_description": "Refrão" },
                          { "number": 1, "text": "Primeiro slide", "slide_description": "Verso 1" },
                          { "number": 2, "text": "Segundo slide", "slide_description": "Verso 2" }
                        ]
                      }
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            }
        };
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: true);

        HolyricsPresentationInfo? info = await client.GetCurrentPresentationAsync();

        Assert.NotNull(info);
        Assert.Equal(1, info.SlideIndex);
        Assert.NotNull(info.InlineSong);
        Assert.Equal(["Primeiro slide", "Segundo slide", "Terceiro slide"], info.InlineSong.Items.Select(s => s.Text).ToArray());
        Assert.Equal([0, 1, 2], info.InlineSong.Items.Select(s => s.Index).ToArray());
        Assert.Equal(["Verso 1", "Verso 2", "Refrão"], info.InlineSong.Items.Select(s => s.Section ?? string.Empty).ToArray());
    }

    [Fact]
    public async Task GetCurrentPresentation_MapsSlideNumberAccuratelyWhenNumbersHaveGap()
    {
        RecordingHandler handler = new()
        {
            CustomResponder = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "status": "ok",
                      "data": {
                        "type": "MUSIC",
                        "id": "102",
                        "name": "Hino com Lacuna",
                        "slide_number": 4,
                        "slides": [
                          { "number": 1, "text": "Slide A", "slide_description": "Verso 1" },
                          { "number": 3, "text": "Slide B", "slide_description": "Verso 2" },
                          { "number": 4, "text": "Slide C", "slide_description": "Refrão" }
                        ]
                      }
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            }
        };
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: true);

        HolyricsPresentationInfo? info = await client.GetCurrentPresentationAsync();

        Assert.NotNull(info);
        Assert.NotNull(info.InlineSong);
        Assert.Equal(3, info.InlineSong.Items.Count);
        Assert.Equal([0, 1, 2], info.InlineSong.Items.Select(s => s.Index).ToArray());
        Assert.Equal(2, info.SlideIndex); // number 4 mapeado para a posição 0-based 2 sem perder índice
    }

    [Fact]
    public async Task GetCurrentPresentation_PreservesArrayOrderWhenNumberMissing()
    {
        RecordingHandler handler = new()
        {
            CustomResponder = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "status": "ok",
                      "data": {
                        "type": "MUSIC",
                        "song_id": "88",
                        "name": "Hino Sem Number",
                        "slide_number": 2,
                        "slides": [
                          { "text": "Slide 1", "slide_description": "Verso 1" },
                          { "text": "Slide 2", "slide_description": "Refrão" }
                        ]
                      }
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            }
        };
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: true);

        HolyricsPresentationInfo? info = await client.GetCurrentPresentationAsync();

        Assert.NotNull(info);
        Assert.Equal("88", info.Id);
        Assert.Equal(1, info.SlideIndex);
        Assert.NotNull(info.InlineSong);
        Assert.Equal(2, info.InlineSong.Items.Count);
        Assert.Equal("Refrão", info.InlineSong.Items[1].Section);
    }

    [Fact]
    public async Task GetCurrentPresentation_ReturnsNullWhenDataIsNull()
    {
        RecordingHandler handler = new()
        {
            CustomResponder = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status":"ok","data":null}""", Encoding.UTF8, "application/json")
            }
        };
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: true);

        HolyricsPresentationInfo? info = await client.GetCurrentPresentationAsync();

        Assert.Null(info);
    }

    [Fact]
    public async Task GetSong_SendsOfficialIdPayloadAndParsesSlideDescription()
    {
        RecordingHandler handler = new()
        {
            CustomResponder = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "status": "ok",
                      "data": {
                        "id": "77",
                        "title": "Hino de Teste",
                        "artist": "Autor Fictício",
                        "slides": [
                          { "number": 1, "text": "Primeira estrofe", "slide_description": "Verso 1" },
                          { "number": 2, "text": "Segundo trecho", "slide_description": "Refrão" }
                        ]
                      }
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            }
        };
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: true);

        Song? song = await client.GetSongAsync("77");

        Assert.Single(handler.Calls);
        Assert.Contains("GetSong", handler.Calls[0].Url, StringComparison.Ordinal);
        Assert.Equal("""{"id":"77"}""", handler.Calls[0].Body);
        Assert.NotNull(song);
        Assert.Equal("77", song.Id);
        Assert.Equal("Hino de Teste", song.Title);
        Assert.Equal("Autor Fictício", song.Artist);
        Assert.Equal(2, song.Items.Count);
        Assert.Equal("Primeira estrofe", song.Items[0].Text);
        Assert.Equal("Refrão", song.Items[1].Section);
    }

    [Fact]
    public async Task Runner_AutoProjectsBibleVerseWhenLiveAndNotPaused()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client);

        BibleProjectionResult result = await runner.OnBibleTranscriptAsync("Abra em Romanos 6:10", 2.0, "NVI");

        Assert.Equal(BibleProjectionStatus.ProjectedLive, result.Status);
        Assert.NotNull(result.Reference);
        Assert.Equal("Romanos 6:10", result.Reference.Formatted);
        Assert.Equal("NVI", result.Reference.Version);
        Assert.Single(handler.Calls);
        Assert.Contains("ShowVerse", handler.Calls[0].Url, StringComparison.Ordinal);
        Assert.Equal("""{"references":"Romanos 6:10","version":"NVI"}""", handler.Calls[0].Body);
    }

    [Fact]
    public async Task Runner_AutoProjectsTwoStepContextVerseWithSelectedVersion()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client);

        BibleProjectionResult ignored = await runner.OnBibleTranscriptAsync("A Bíblia fala de fé", 5.0, "ARA");
        Assert.Equal(BibleProjectionStatus.Ignored, ignored.Status);
        Assert.Empty(handler.Calls);

        BibleProjectionResult step1 = await runner.OnBibleTranscriptAsync("Isaías 55 diz assim", 10.0, "ARA");
        Assert.Equal(BibleProjectionStatus.ProjectedLive, step1.Status);
        Assert.NotNull(step1.Reference);
        Assert.Equal("Isaías 55:1", step1.Reference.Formatted);
        Assert.Equal("Isaías", step1.ContextBook);
        Assert.Equal(55, step1.ContextChapter);
        Assert.Single(handler.Calls);
        using (JsonDocument doc1 = JsonDocument.Parse(handler.Calls[0].Body))
        {
            Assert.Equal("Isaías 55:1", doc1.RootElement.GetProperty("references").GetString());
            Assert.Equal("ARA", doc1.RootElement.GetProperty("version").GetString());
        }

        BibleProjectionResult step2 = await runner.OnBibleTranscriptAsync("versículo 3", 23.0, "ACF");
        Assert.Equal(BibleProjectionStatus.ProjectedLive, step2.Status);
        Assert.NotNull(step2.Reference);
        Assert.True(step2.Reference.ResolvedFromContext);
        Assert.Equal("Isaías 55:3", step2.Reference.Formatted);
        Assert.Equal("ACF", step2.Reference.Version);
        Assert.Equal(2, handler.Calls.Count);
        using (JsonDocument doc2 = JsonDocument.Parse(handler.Calls[1].Body))
        {
            Assert.Equal("Isaías 55:3", doc2.RootElement.GetProperty("references").GetString());
            Assert.Equal("ACF", doc2.RootElement.GetProperty("version").GetString());
        }
    }

    [Fact]
    public async Task Runner_BibleAutoProjectionRespectsShadowModeWithoutHttpCalls()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: true);
        LiveProjectionRunner runner = new(client);

        BibleProjectionResult result = await runner.OnBibleTranscriptAsync("Romanos 6:10", 2.0, "ARA");

        Assert.Equal(BibleProjectionStatus.SimulatedShadow, result.Status);
        Assert.NotNull(result.Reference);
        Assert.Equal("Romanos 6:10", result.Reference.Formatted);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task Runner_BibleAutoProjectionRespectsPauseKillSwitchEvenWhenLive()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client);
        runner.Pause();

        BibleProjectionResult paused = await runner.OnBibleTranscriptAsync("Romanos 6:10", 2.0, "ARA");
        Assert.Equal(BibleProjectionStatus.DetectedPaused, paused.Status);
        Assert.NotNull(paused.Reference);
        Assert.Equal("Romanos", paused.ContextBook);
        Assert.Empty(handler.Calls);

        runner.Resume();
        BibleProjectionResult resumed = await runner.OnBibleTranscriptAsync("versículo 11", 5.0, "ARA");
        Assert.Equal(BibleProjectionStatus.ProjectedLive, resumed.Status);
        Assert.Single(handler.Calls);
        Assert.Equal("""{"references":"Romanos 6:11","version":"ARA"}""", handler.Calls[0].Body);
    }

    [Fact]
    public async Task Runner_BibleAutoProjectionSuppressesSlidingWindowDuplicatesAndPreservesManualStep()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client);

        BibleProjectionResult first = await runner.OnBibleTranscriptAsync("Romanos 6:10", 2.0, "ARA");
        Assert.Equal(BibleProjectionStatus.ProjectedLive, first.Status);
        Assert.Single(handler.Calls);

        // Operador avança manualmente para 6:11 enquanto a janela deslizante ainda repete 6:10
        runner.RecordManualBibleProjection(new BibleReference("Romanos", 6, 11, null, "ARA"));

        BibleProjectionResult dup = await runner.OnBibleTranscriptAsync("Romanos 6:10", 3.2, "ARA");
        Assert.Equal(BibleProjectionStatus.DuplicateSuppressed, dup.Status);
        Assert.Single(handler.Calls);

        // Novo versículo falado projeta normalmente
        BibleProjectionResult next = await runner.OnBibleTranscriptAsync("versículo 12", 5.0, "ARA");
        Assert.Equal(BibleProjectionStatus.ProjectedLive, next.Status);
        Assert.Equal(2, handler.Calls.Count);
        Assert.Equal("""{"references":"Romanos 6:12","version":"ARA"}""", handler.Calls[1].Body);
    }

    [Fact]
    public async Task Runner_ManualAnalyzeModeDoesNotAutoProject()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client);

        BibleProjectionResult result = await runner.OnBibleTranscriptAsync("João 3:16", 10.0, "NVI", autoProject: false);

        Assert.Equal(BibleProjectionStatus.DetectedOnly, result.Status);
        Assert.NotNull(result.Reference);
        Assert.Equal("João 3:16", result.Reference.Formatted);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task ShowVerse_ThrowsOnHttp200ApiStatusErrorAndRunnerAllowsRetry()
    {
        int attempt = 0;
        RecordingHandler handler = new()
        {
            CustomResponder = _ =>
            {
                attempt++;
                string json = attempt == 1
                    ? """{"status":"error","error":"Permission ShowVerse denied"}"""
                    : """{"status":"ok"}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }
        };
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client);

        // 1ª tentativa: HTTP 200 com status=error deve falhar e NÃO marcar deduplicação
        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            runner.OnBibleTranscriptAsync("Romanos 6:10", 2.0, "ARA"));
        Assert.Contains("Permission ShowVerse denied", ex.Message, StringComparison.Ordinal);

        // 2ª tentativa (retry imediato dentro da mesma janela): deve reenviar e ter sucesso
        BibleProjectionResult retry = await runner.OnBibleTranscriptAsync("Romanos 6:10", 3.0, "ARA");
        Assert.Equal(BibleProjectionStatus.ProjectedLive, retry.Status);
        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public async Task Runner_ConcurrentSameVerseCallsSerializeAndSendOnceOnSuccess()
    {
        TaskCompletionSource<HttpResponseMessage> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingHandler handler = new()
        {
            AsyncResponder = (_, _) => gate.Task
        };
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client);

        Task<BibleProjectionResult> t1 = runner.OnBibleTranscriptAsync("Romanos 6:10", 2.0, "ARA");
        Task<BibleProjectionResult> t2 = runner.OnBibleTranscriptAsync("Romanos 6:10", 2.5, "ARA");

        gate.SetResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"status":"ok"}""", Encoding.UTF8, "application/json")
        });

        BibleProjectionResult[] results = await Task.WhenAll(t1, t2);
        Assert.Single(handler.Calls);
        Assert.Contains(results, r => r.Status == BibleProjectionStatus.ProjectedLive);
        Assert.Contains(results, r => r.Status == BibleProjectionStatus.DuplicateSuppressed);
    }

    [Fact]
    public async Task Runner_ConcurrentSameVerseCallsAllowRetryWhenFirstFails()
    {
        int attempt = 0;
        TaskCompletionSource<HttpResponseMessage> firstGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingHandler handler = new()
        {
            AsyncResponder = async (_, _) =>
            {
                int current = Interlocked.Increment(ref attempt);
                if (current == 1)
                {
                    return await firstGate.Task.ConfigureAwait(false);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"status":"ok"}""", Encoding.UTF8, "application/json")
                };
            }
        };
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client);

        Task<BibleProjectionResult> t1 = runner.OnBibleTranscriptAsync("Romanos 6:10", 2.0, "ARA");
        Task<BibleProjectionResult> t2 = runner.OnBibleTranscriptAsync("Romanos 6:10", 2.5, "ARA");

        firstGate.SetResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("""{"status":"error","error":"Temporary failure"}""", Encoding.UTF8, "application/json")
        });

        await Assert.ThrowsAsync<HttpRequestException>(() => t1);
        BibleProjectionResult second = await t2;
        Assert.Equal(BibleProjectionStatus.ProjectedLive, second.Status);
        Assert.Equal(2, handler.Calls.Count(c => c.Url.Contains("ShowVerse", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ModeRouter_SwitchesWorshipToSermonOnExplicitVerseAndIgnoresAmbiguousContext()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client);
        runner.LoadSong(new Song("s1", "Cântico Demo", "", [
            new Slide(0, "Ao romper da nova aurora\nErgue-se nossa voz em paz", "Verso 1"),
            new Slide(1, "Toda honra e gratidão\nCantaremos sem cessar", "Refrão")
        ]));
        ServiceModeRouter router = new(runner);

        // Em Louvor, um "versículo 3" solto sem contexto explícito não deve alternar para Palavra
        ServiceModeRouteResult ambiguous = await router.ProcessTranscriptAsync("versículo 3 agora", "versículo 3", 5.0, "NVI");
        Assert.Equal(ServicePhase.Worship, ambiguous.TargetPhase);
        Assert.False(ambiguous.ModeChanged);
        Assert.Empty(handler.Calls);

        // Referência bíblica explícita alterna automaticamente para Palavra e projeta com a versão selecionada
        ServiceModeRouteResult switched = await router.ProcessTranscriptAsync("Abra em Romanos 6:10", "Romanos 6:10", 12.0, "NVI");
        Assert.Equal(ServicePhase.Sermon, switched.TargetPhase);
        Assert.True(switched.ModeChanged);
        Assert.NotNull(switched.BibleResult);
        Assert.Equal(BibleProjectionStatus.ProjectedLive, switched.BibleResult.Status);
        Assert.True(router.RemotePresentationIsBible);
        Assert.Single(handler.Calls);
        Assert.Contains("ShowVerse", handler.Calls[0].Url, StringComparison.Ordinal);
        Assert.Equal("""{"references":"Romanos 6:10","version":"NVI"}""", handler.Calls[0].Body);
    }

    [Fact]
    public async Task ModeRouter_SwitchesSermonToWorshipOnStrongSongMatchWithoutSendingActionGoToIndexOverBible()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client);
        runner.LoadSong(new Song("s1", "Cântico Demo", "", [
            new Slide(0, "Ao romper da nova aurora\nErgue-se nossa voz em paz", "Verso 1"),
            new Slide(1, "Toda honra e gratidão\nCantaremos sem cessar", "Refrão")
        ]));
        ServiceModeRouter router = new(runner);

        // Vai para Palavra (projeta versículo no Holyrics -> RemotePresentationIsBible = true)
        await router.ProcessTranscriptAsync("Abra em Romanos 6:10", "Romanos 6:10", 10.0, "ARA");
        Assert.Single(handler.Calls);

        // Fala comum de pregação NÃO deve alternar para Louvor
        ServiceModeRouteResult preaching = await router.ProcessTranscriptAsync("Deus renova nossa esperança todos os dias", "esperança todos os dias", 16.0, "ARA");
        Assert.Equal(ServicePhase.Sermon, preaching.TargetPhase);
        Assert.False(preaching.ModeChanged);

        // Canto forte correspondente à música carregada alterna aba para Louvor,
        // mas NÃO envia ActionGoToIndex sobre o versículo aberto no Holyrics
        ServiceModeRouteResult backToWorship = await router.ProcessTranscriptAsync(
            "Ao romper da nova aurora ergue-se nossa voz em paz",
            "nova aurora ergue-se nossa voz em paz",
            22.0,
            "ARA");
        Assert.Equal(ServicePhase.Worship, backToWorship.TargetPhase);
        Assert.True(backToWorship.ModeChanged);
        Assert.True(backToWorship.RequiresManualSongOpenInHolyrics);
        Assert.Single(handler.Calls); // Nenhuma chamada ActionGoToIndex enviada sobre o versículo

        // Quando o Holyrics reabre uma música (sincronizado via GetCurrentPresentation), retoma o avanço remoto
        router.NotifyRemotePresentationType("MUSIC");
        Assert.False(router.RemotePresentationIsBible);
        ServiceModeRouteResult nextSlide = await router.ProcessTranscriptAsync(
            "Toda honra e gratidão cantaremos sem cessar",
            "Toda honra e gratidão cantaremos sem cessar",
            28.0,
            "ARA");
        Assert.Equal(ServicePhase.Worship, nextSlide.TargetPhase);
        Assert.False(nextSlide.RequiresManualSongOpenInHolyrics);
        Assert.Equal(2, handler.Calls.Count);
        Assert.Contains("ActionGoToIndex", handler.Calls[1].Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ModeRouter_RespectsShadowAndPauseGuards()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: true);
        LiveProjectionRunner runner = new(client);
        ServiceModeRouter router = new(runner);

        // Em SHADOW, alterna aba localmente mas não envia nenhuma chamada HTTP
        ServiceModeRouteResult shadowSwitch = await router.ProcessTranscriptAsync("Romanos 6:10", "Romanos 6:10", 10.0, "ARA");
        Assert.Equal(ServicePhase.Sermon, shadowSwitch.TargetPhase);
        Assert.True(shadowSwitch.ModeChanged);
        Assert.Equal(BibleProjectionStatus.SimulatedShadow, shadowSwitch.BibleResult?.Status);
        Assert.Empty(handler.Calls);

        // Com pausa (Kill-Switch), não alterna modo nem envia HTTP mesmo se AO VIVO
        client.ShadowMode = false;
        router.SetManualPhase(ServicePhase.Worship);
        runner.Pause();
        ServiceModeRouteResult paused = await router.ProcessTranscriptAsync("João 3:16", "João 3:16", 20.0, "ARA");
        Assert.Equal(ServicePhase.Worship, paused.TargetPhase);
        Assert.False(paused.ModeChanged);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task ModeRouter_HandlesOverlappingPalavraLouvorPalavraWithoutStaleBibleBlockingOrReprojection()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client) { BibleDuplicateCooldownSeconds = 2.0 };
        Song song = new("123", "Cântico Demo", "", [
            new Slide(0, "Ao romper da nova aurora\nErgue-se nossa voz em paz", "Verso 1"),
            new Slide(1, "Toda honra e gratidão\nCantaremos sem cessar", "Refrão")
        ]);
        runner.LoadSong(song);
        ServiceModeRouter router = new(runner);
        router.RetainLoadedHolyricsSong("123", song);

        // 1. Louvor -> Palavra (Romanos 6:10)
        ServiceModeRouteResult toSermon = await router.ProcessTranscriptAsync("Romanos 6:10", "Romanos 6:10", 10.0, "ARA");
        Assert.Equal(ServicePhase.Sermon, toSermon.TargetPhase);
        Assert.Single(handler.Calls);
        Assert.Contains("ShowVerse", handler.Calls[0].Url, StringComparison.Ordinal);

        // 2. Janela sobreposta APÓS cooldown de 2s: fullText ainda contém "Romanos 6:10",
        //    mas deltaText já traz o canto da música carregada -> NÃO deve reprojetar Romanos 6:10 e DEVE voltar para Louvor + ShowLyrics
        ServiceModeRouteResult backToWorship = await router.ProcessTranscriptAsync(
            "Romanos 6:10 Toda honra e gratidão cantaremos sem cessar",
            "Toda honra e gratidão cantaremos sem cessar",
            15.0,
            "ARA");
        Assert.Equal(ServicePhase.Worship, backToWorship.TargetPhase);
        Assert.True(backToWorship.ModeChanged);
        Assert.True(backToWorship.ReopenedSongInHolyrics);
        Assert.False(router.RemotePresentationIsBible);
        Assert.Equal(2, handler.Calls.Count);
        Assert.Contains("ShowLyrics", handler.Calls[1].Url, StringComparison.Ordinal);
        Assert.Equal("""{"id":"123","initial_index":1}""", handler.Calls[1].Body);

        // 3. Louvor -> Palavra novamente com contexto em 2 passos (Isaías 55 -> versículo 3)
        ServiceModeRouteResult backToSermon = await router.ProcessTranscriptAsync(
            "cantaremos sem cessar Isaías 55",
            "Isaías 55",
            22.0,
            "NVI");
        Assert.Equal(ServicePhase.Sermon, backToSermon.TargetPhase);
        Assert.True(backToSermon.ModeChanged);
        Assert.Equal("Isaías 55:1", backToSermon.BibleResult?.Reference?.Formatted);

        ServiceModeRouteResult verse3 = await router.ProcessTranscriptAsync(
            "Isaías 55 versículo 3",
            "versículo 3",
            26.0,
            "NVI");
        Assert.Equal(ServicePhase.Sermon, verse3.TargetPhase);
        Assert.Equal("Isaías 55:3", verse3.BibleResult?.Reference?.Formatted);
        Assert.True(verse3.BibleResult?.Reference?.ResolvedFromContext);
        Assert.Equal(4, handler.Calls.Count);
    }

    [Fact]
    public async Task ModeRouter_EmptyDeltaOrRepeatedEvidenceDoesNotCountAsSecondWorshipHit()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: true);
        LiveProjectionRunner runner = new(client);
        runner.LoadSong(new Song("s1", "Demo", "", [
            new Slide(0, "Ao romper da nova aurora ergue-se nossa voz", "Verso 1")
        ]));
        ServiceModeRouter router = new(runner);
        router.SetManualPhase(ServicePhase.Sermon);

        // 4 palavras (não atinge SingleHitMinWords=5, exigiria 2 hits independentes)
        ServiceModeRouteResult hit1 = await router.ProcessTranscriptAsync("Ao romper da nova", "Ao romper da nova", 10.0, "ARA");
        Assert.Equal(ServicePhase.Sermon, hit1.TargetPhase);
        Assert.False(hit1.ModeChanged);

        // Repetição com deltaText vazio e mesmo fullText -> NÃO pode contar como 2º hit
        ServiceModeRouteResult emptyDeltaRepeat = await router.ProcessTranscriptAsync("Ao romper da nova", "", 11.5, "ARA");
        Assert.Equal(ServicePhase.Sermon, emptyDeltaRepeat.TargetPhase);
        Assert.False(emptyDeltaRepeat.ModeChanged);

        // Repetição idêntica da mesma evidência -> NÃO pode contar como 2º hit
        ServiceModeRouteResult sameEvidence = await router.ProcessTranscriptAsync("Ao romper da nova", "Ao romper da nova", 13.0, "ARA");
        Assert.Equal(ServicePhase.Sermon, sameEvidence.TargetPhase);
        Assert.False(sameEvidence.ModeChanged);
    }

    [Fact]
    public async Task ModeRouter_InFlightSermonAwaitDoesNotOverwriteManualSwitchOrNewerRemoteMusic()
    {
        TaskCompletionSource<HttpResponseMessage> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingHandler handler = new()
        {
            AsyncResponder = (_, _) => gate.Task
        };
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client);
        ServiceModeRouter router = new(runner);
        router.SetManualPhase(ServicePhase.Sermon);

        Task<ServiceModeRouteResult> inFlight = router.ProcessTranscriptAsync("Romanos 6:10", "Romanos 6:10", 10.0, "ARA");

        // Enquanto ShowVerse está em voo, Holyrics reabre uma música (evento remoto mais recente)
        bool switched = router.NotifyRemotePresentation("song", "song-77", capturedEpoch: null);
        Assert.True(switched);
        Assert.Equal(ServicePhase.Worship, router.CurrentPhase);
        Assert.False(router.RemotePresentationIsBible);

        gate.SetResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"status":"ok"}""", Encoding.UTF8, "application/json")
        });

        ServiceModeRouteResult res = await inFlight;
        // O await atrasado NÃO deve sobrescrever a observação remota mais recente de música!
        Assert.Equal(ServicePhase.Worship, router.CurrentPhase);
        Assert.False(router.RemotePresentationIsBible);
        Assert.False(res.ModeChanged);
    }

    [Fact]
    public async Task ModeRouter_RepeatedRemoteBiblePollAndStaleEpochDoNotUndoLocalWorship()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client);
        ServiceModeRouter router = new(runner);

        // Captura epoch antes de projetar versículo (simula polling que começou antes do ShowVerse)
        long stalePollEpoch = router.CaptureRemoteSyncEpoch();

        await router.ProcessTranscriptAsync("Romanos 6:10", "Romanos 6:10", 10.0, "ARA");
        Assert.Equal(ServicePhase.Sermon, router.CurrentPhase);
        Assert.True(router.RemotePresentationIsBible);

        // Resposta atrasada de polling antigo dizendo "song" deve ser descartada pela epoch
        bool staleApplied = router.NotifyRemotePresentation("song", "song-old", stalePollEpoch);
        Assert.False(staleApplied);
        Assert.Equal(ServicePhase.Sermon, router.CurrentPhase);
        Assert.True(router.RemotePresentationIsBible);

        // Operador seleciona manualmente aba Louvor enquanto Holyrics ainda mostra Romanos 6:10
        router.SetManualPhase(ServicePhase.Worship);
        Assert.Equal(ServicePhase.Worship, router.CurrentPhase);

        // Polls repetidos do mesmo estado bíblico no Holyrics NÃO devem puxar de volta para Palavra
        long currentEpoch = router.CaptureRemoteSyncEpoch();
        bool repeatedBible = router.NotifyRemotePresentation("BIBLE", "Romanos 6:10|ARA", currentEpoch);
        Assert.False(repeatedBible);
        Assert.Equal(ServicePhase.Worship, router.CurrentPhase);

        // Quando o operador reabre manualmente uma música no Holyrics (novo poll com epoch atual), limpa RemotePresentationIsBible
        bool reopened = router.NotifyRemotePresentation("song", "song-new", router.CaptureRemoteSyncEpoch());
        Assert.False(reopened); // já está em Worship
        Assert.False(router.RemotePresentationIsBible);
    }

    [Fact]
    public async Task ShowSongAsync_OmitsInitialIndexWhenZero_AcceptsEmptyBody_AndFailsOnHttp200ApiError()
    {
        int call = 0;
        RecordingHandler handler = new()
        {
            CustomResponder = _ =>
            {
                call++;
                return call switch
                {
                    // 1: Método sem retorno (HTTP 200 corpo vazio)
                    1 => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(string.Empty) },
                    // 2: HTTP 200 com status=ok e initial_index > 0
                    2 => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"ok"}""", Encoding.UTF8, "application/json") },
                    // 3: HTTP 200 com status=error -> deve falhar!
                    _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"error","error":"ShowLyrics permission missing"}""", Encoding.UTF8, "application/json") }
                };
            }
        };
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);

        await client.ShowSongAsync("123", initialIndex: 0);
        Assert.Contains("ShowLyrics", handler.Calls[0].Url, StringComparison.Ordinal);
        Assert.Equal("""{"id":"123"}""", handler.Calls[0].Body);

        await client.ShowSongAsync("123", initialIndex: 2);
        Assert.Equal("""{"id":"123","initial_index":2}""", handler.Calls[1].Body);

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.ShowSongAsync("123"));
        Assert.Contains("ShowLyrics permission missing", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ModeRouter_ShowLyricsFailureKeepsRemoteBibleFlag_AndGapOmitsInitialIndex_AndLocalSongDoesNotInventId()
    {
        int showCalls = 0;
        RecordingHandler handler = new()
        {
            CustomResponder = req =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                if (url.Contains("ShowLyrics", StringComparison.Ordinal))
                {
                    showCalls++;
                    if (showCalls == 1)
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("""{"status":"error","error":"Permission missing"}""", Encoding.UTF8, "application/json")
                        };
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(string.Empty) };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"status":"ok"}""", Encoding.UTF8, "application/json")
                };
            }
        };
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client);
        Song songWithGap = new("555", "Hino com Lacuna", "", [
            new Slide(0, "Ao romper da nova aurora ergue-se nossa voz", "Verso 1"),
            new Slide(1, "Toda honra e gratidão cantaremos sem cessar", "Refrão")
        ]);
        runner.LoadSong(songWithGap);
        ServiceModeRouter router = new(runner);
        router.RetainLoadedHolyricsSong("555", songWithGap, hasNumberGaps: true);

        await router.ProcessTranscriptAsync("Romanos 6:10", "Romanos 6:10", 10.0, "ARA");
        Assert.True(router.RemotePresentationIsBible);

        // 1ª tentativa de reabrir via ShowLyrics falha com status=error -> NÃO limpa RemotePresentationIsBible
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            router.ProcessTranscriptAsync(
                "Toda honra e gratidão cantaremos sem cessar",
                "Toda honra e gratidão cantaremos sem cessar",
                16.0,
                "ARA"));
        Assert.True(router.RemotePresentationIsBible);
        Assert.Equal(ServicePhase.Sermon, router.CurrentPhase);

        // 2ª tentativa (retry): como hasNumberGaps=true, omite initial_index e envia apenas {"id":"555"}
        ServiceModeRouteResult retry = await router.ProcessTranscriptAsync(
            "Toda honra e gratidão cantaremos sem cessar",
            "Toda honra e gratidão cantaremos sem cessar",
            22.0,
            "ARA");
        Assert.Equal(ServicePhase.Worship, retry.TargetPhase);
        Assert.True(retry.ReopenedSongInHolyrics);
        Assert.False(router.RemotePresentationIsBible);
        Assert.Equal("""{"id":"555"}""", handler.Calls[^1].Body);

        // Se o usuário carrega letra local (sem ID real no Holyrics), ClearRetainedHolyricsSong impede inventar ID
        router.ClearRetainedHolyricsSong();
        Assert.Null(router.RetainedHolyricsSongId);
        await router.ProcessTranscriptAsync("João 3:16", "João 3:16", 30.0, "ARA");
        int callsBeforeLocalWorship = handler.Calls.Count;
        ServiceModeRouteResult localOnly = await router.ProcessTranscriptAsync(
            "Ao romper da nova aurora ergue-se nossa voz",
            "Ao romper da nova aurora ergue-se nossa voz",
            36.0,
            "ARA");
        Assert.Equal(ServicePhase.Worship, localOnly.TargetPhase);
        Assert.True(localOnly.RequiresManualSongOpenInHolyrics);
        Assert.False(localOnly.ReopenedSongInHolyrics);
        Assert.Equal(callsBeforeLocalWorship, handler.Calls.Count); // Zero ShowLyrics com ID inventado
    }

    [Fact]
    public async Task ModeRouter_ShadowReopenSimulatesWithoutHttp_AndPauseDuringInFlightWorshipToSermonPreventsSwitch()
    {
        TaskCompletionSource<HttpResponseMessage> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingHandler handler = new()
        {
            AsyncResponder = (_, _) => gate.Task
        };
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client);
        Song song = new("777", "Cântico Demo", "", [
            new Slide(0, "Ao romper da nova aurora ergue-se nossa voz", "Verso 1"),
            new Slide(1, "Toda honra e gratidão cantaremos sem cessar", "Refrão")
        ]);
        runner.LoadSong(song);
        ServiceModeRouter router = new(runner);
        router.RetainLoadedHolyricsSong("777", song);

        // 1. Pausa (Kill-Switch) durante ShowVerse em voo -> não deve alternar fase após o await
        Task<ServiceModeRouteResult> inFlight = router.ProcessTranscriptAsync("Romanos 6:10", "Romanos 6:10", 10.0, "ARA");
        runner.Pause();
        router.NotifyPauseStateChanged();

        gate.SetResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"status":"ok"}""", Encoding.UTF8, "application/json")
        });

        ServiceModeRouteResult pausedResult = await inFlight;
        Assert.Equal(ServicePhase.Worship, router.CurrentPhase);
        Assert.False(pausedResult.ModeChanged);

        // 2. Retoma em SHADOW MODE com apresentação remota bíblica -> simula ShowLyrics sem HTTP e preserva flag remota
        runner.Resume();
        router.NotifyPauseStateChanged();
        client.ShadowMode = true;
        router.NotifyRemotePresentation("BIBLE", "Romanos 6:10|ARA", router.CaptureRemoteSyncEpoch());
        Assert.Equal(ServicePhase.Sermon, router.CurrentPhase);
        Assert.True(router.RemotePresentationIsBible);

        int callsBeforeShadow = handler.Calls.Count;
        ServiceModeRouteResult shadowReopen = await router.ProcessTranscriptAsync(
            "Toda honra e gratidão cantaremos sem cessar",
            "Toda honra e gratidão cantaremos sem cessar",
            20.0,
            "ARA");
        Assert.Equal(ServicePhase.Worship, shadowReopen.TargetPhase);
        Assert.True(shadowReopen.ModeChanged);
        Assert.True(shadowReopen.ReopenSimulatedInShadow);
        Assert.False(shadowReopen.ReopenedSongInHolyrics);
        Assert.True(router.RemotePresentationIsBible); // Nada foi enviado ao Holyrics em SHADOW
        Assert.Equal(callsBeforeShadow, handler.Calls.Count);
    }

    [Fact]
    public async Task Runner_ManualSelectionClearsStaleWindowUsesSameClockAndDoesNotCauseProlongedHold()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: true);
        LiveProjectionRunner runner = new(client);
        Song song = new("m1", "Demo Manual", "", [
            new Slide(0, "Na calma desta manhã ergamos nossa canção", "Verso 1"),
            new Slide(1, "Com fé e gratidão abrimos o coração", "Verso 1"),
            new Slide(2, "Brilha Tua luz aqui guia os passos até o fim", "Refrão"),
            new Slide(3, "Tua graça me sustenta e renova o meu viver", "Refrão 2")
        ]);
        runner.LoadSong(song);

        // Acumula palavras do slide 0 em t = 10.0
        await runner.OnTranscriptAsync(new TranscriptChunk("na calma desta manha ergamos nossa", 10.0));
        Assert.Equal(0, runner.Tracker!.CurrentIndex);

        // Operador seleciona manualmente o slide 2 (sem passar timestamp explícito -> herda relógio da sessão = 10.0 e limpa janela!)
        await runner.SyncManualSlideAsync(2);
        Assert.Equal(2, runner.Tracker.CurrentIndex);
        Assert.Empty(handler.Calls); // SHADOW MODE: zero HTTP

        // Após cooldown curto (1.6s), o cantor canta o fim do slide 2 em t = 12.0 -> avança imediatamente para o slide 3 (sem HOLD prolongado!)
        AlignmentDecision? dec = await runner.OnTranscriptAsync(new TranscriptChunk("guia os passos ate o fim", 12.0));
        Assert.NotNull(dec);
        Assert.Equal(AlignmentAction.Advance, dec.Action);
        Assert.Equal(3, runner.Tracker.CurrentIndex);

        // Mesmo se a sessão de áudio reiniciar o relógio em t = 1.0 após seleção manual anterior, não trava em cooldown
        await runner.SyncManualSlideAsync(0, timestampSeconds: 85.0);
        AlignmentDecision? afterRestart = await runner.OnTranscriptAsync(new TranscriptChunk("na calma desta manha ergamos nossa cancao", 1.0));
        Assert.NotNull(afterRestart);
        Assert.Equal(AlignmentAction.Advance, afterRestart.Action);
        Assert.Equal(1, runner.Tracker.CurrentIndex);
    }

    [Fact]
    public async Task Runner_F9IgnoresShortPauseBetweenLinesAndImpreciseSinging_HidesOnLongInstrumental_AndRestoresCleanly()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client)
        {
            InstrumentalHideSeconds = 10.0,
            VocalPresenceConfidence = 0.48
        };
        Song song = new("f9-1", "Demo F9", "", [
            new Slide(0, "Ao romper da nova aurora\nErgue-se a nossa voz em paz", "Verso 1"),
            new Slide(1, "Toda honra e gratidão cantaremos sem cessar", "Refrão")
        ]);
        runner.LoadSong(song);

        // 1. Canto normal em t = 1.0
        await runner.OnTranscriptAsync(new TranscriptChunk("ao romper da nova aurora", 1.0));
        Assert.False(runner.IsTextHidden);

        // 2. Pausa curta entre linhas (4.5s de silêncio) -> NÃO deve acionar F9
        await runner.OnSilenceTickAsync(3.0);
        await runner.OnSilenceTickAsync(5.5);
        Assert.False(runner.IsTextHidden);

        // 3. Canto parcialmente mal reconhecido (confiança moderada entre 0.48 e 0.64) em t = 7.0 e t = 12.0 -> NÃO deve ser tratado como instrumental!
        AlignmentDecision? imperfect1 = await runner.OnTranscriptAsync(new TranscriptChunk("ergue se nossa voz", 7.0));
        Assert.NotNull(imperfect1);
        Assert.False(runner.IsTextHidden);
        AlignmentDecision? imperfect2 = await runner.OnTranscriptAsync(new TranscriptChunk("romper da nova", 12.0));
        Assert.NotNull(imperfect2);
        Assert.False(runner.IsTextHidden);

        // 4. Instrumental longo de verdade (>= 10s desde t = 12.0) -> aciona F9 em t = 22.5
        await runner.OnSilenceTickAsync(18.0);
        Assert.False(runner.IsTextHidden);
        await runner.OnSilenceTickAsync(22.5);
        Assert.True(runner.IsTextHidden);
        Assert.Contains(handler.Calls, c => c.Url.Contains("SetF9", StringComparison.Ordinal) && c.Body.Contains("true", StringComparison.Ordinal));

        // 5. Fala aleatória (ruído/espontâneo de baixa confiança) NÃO deve reexibir o texto indevidamente
        await runner.OnTranscriptAsync(new TranscriptChunk("igreja vamos orar agora", 24.0));
        Assert.True(runner.IsTextHidden);

        // 6. Retomada vocal da música restaura o texto (SetF9 false)
        await runner.OnTranscriptAsync(new TranscriptChunk("ao romper da nova aurora", 26.0));
        Assert.False(runner.IsTextHidden);
        Assert.Contains(handler.Calls, c => c.Url.Contains("SetF9", StringComparison.Ordinal) && c.Body.Contains("false", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Runner_RollsBackTrackerIndexAndHiddenStateOnSendFailure_PreservingLocalRemoteSyncAndRetry()
    {
        // Falham: 1ª troca de slide (HTTP 500), 1º SetF9 (HTTP 200 status=error) e 2ª troca, manual (HTTP 500).
        int slideCalls = 0;
        int f9Calls = 0;
        RecordingHandler handler = new()
        {
            CustomResponder = request =>
            {
                string url = request.RequestUri!.AbsoluteUri;
                if (url.Contains("ActionGoToIndex", StringComparison.Ordinal) && ++slideCalls <= 2)
                {
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    {
                        Content = new StringContent("""{"status":"error","error":"Server busy"}""", Encoding.UTF8, "application/json")
                    };
                }

                bool failF9 = url.Contains("SetF9", StringComparison.Ordinal) && ++f9Calls == 1;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        failF9 ? """{"status":"error","error":"F9 denied"}""" : """{"status":"ok"}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }
        };
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client) { InstrumentalHideSeconds = 5.0 };
        runner.LoadSong(new Song("err-1", "Demo Falha", "", [
            new Slide(0, "Com fé e gratidão abrimos o coração", "Verso 1"),
            new Slide(1, "Brilha Tua luz aqui guia os passos até o fim", "Refrão")
        ]));

        // 1. Falha na troca de slide -> lança exceção E restaura CurrentIndex para 0 (não diverge do Holyrics!)
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            runner.OnTranscriptAsync(new TranscriptChunk("com fe e gratidao abrimos o coracao", 2.0)));
        Assert.Equal(0, runner.Tracker!.CurrentIndex);

        // 2. Falha no SetF9 -> lança exceção E mantém IsTextHidden == false
        await Assert.ThrowsAsync<HttpRequestException>(() => runner.SetTextHiddenAsync(true));
        Assert.False(runner.IsTextHidden);

        // 3. Falha na seleção manual -> lança exceção E mantém CurrentIndex == 0
        await Assert.ThrowsAsync<HttpRequestException>(() => runner.SyncManualSlideAsync(1, timestampSeconds: 4.0));
        Assert.Equal(0, runner.Tracker.CurrentIndex);

        // 4. Retry no próximo trecho funciona imediatamente (sem ficar travado em cooldown da tentativa que falhou!)
        AlignmentDecision? retry = await runner.OnTranscriptAsync(new TranscriptChunk("abrimos o coracao", 5.0));
        Assert.NotNull(retry);
        Assert.Equal(AlignmentAction.Advance, retry.Action);
        Assert.Equal(1, runner.Tracker.CurrentIndex);
        Assert.Equal(3, slideCalls);
        Assert.Contains("ActionGoToIndex", handler.Calls[^1].Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetCurrentPresentation_DoesNotTreatVersePresentationAsInlineSongSlides()
    {
        RecordingHandler handler = new()
        {
            CustomResponder = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"status":"ok","data":{"type":"verse","id":"45006010","name":"Romanos 6:10","slide_number":1,"slides":[{"number":1,"text":"Qualquer payload"}]}}""",
                    Encoding.UTF8,
                    "application/json")
            }
        };
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: true);

        HolyricsPresentationInfo? info = await client.GetCurrentPresentationAsync(includeSlides: true);
        Assert.NotNull(info);
        Assert.Equal("verse", info.Type);
        Assert.Null(info.InlineSong);
    }

    [Fact]
    public async Task Runner_ImpreciseSingingRespectsShadowPauseManualAndRollsBackOnHttpFailureWithRecovery()
    {
        int calls = 0;
        RecordingHandler handler = new()
        {
            CustomResponder = _ =>
            {
                calls++;
                if (calls == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    {
                        Content = new StringContent("""{"status":"error","error":"Transient error"}""", Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"status":"ok"}""", Encoding.UTF8, "application/json")
                };
            }
        };

        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: true);
        LiveProjectionRunner runner = new(client);
        runner.LoadSong(new Song("sim-run", "Demo Similaridade", "", [
            new Slide(0, "Com fé e gratidão\nAbrimos o coração", "Verso 1"),
            new Slide(1, "Brilha Tua luz aqui\nGuia os passos até o fim", "Refrão"),
            new Slide(2, "Mesmo em meio à tempestade\nTua voz traz calmaria", "Verso 2")
        ]));

        // 1. Em SHADOW MODE: 1 palavra omitida ("abrimos coração") avança localmente para 1 com ZERO HTTP
        await runner.OnTranscriptAsync(new TranscriptChunk("com fe e gratidao", 1.0));
        AlignmentDecision? shadowAdv = await runner.OnTranscriptAsync(new TranscriptChunk("abrimos coracao", 3.0));
        Assert.NotNull(shadowAdv);
        Assert.Equal(AlignmentAction.Advance, shadowAdv.Action);
        Assert.Equal(1, runner.Tracker!.CurrentIndex);
        Assert.Empty(handler.Calls);

        // 2. Pausa (Kill-Switch) bloqueia avanço mesmo com início do slide 2
        runner.Pause();
        Assert.Null(await runner.OnTranscriptAsync(new TranscriptChunk("mesmo em meio a realidade", 6.0)));
        Assert.Equal(1, runner.Tracker.CurrentIndex);
        Assert.Empty(handler.Calls);

        // 3. Seleção manual + Retomada em AO VIVO com falha HTTP -> faz rollback do índice e recupera no próximo trecho!
        runner.Resume(currentIndex: 0);
        client.ShadowMode = false;
        await runner.OnTranscriptAsync(new TranscriptChunk("com fe e gratidao", 10.0));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            runner.OnTranscriptAsync(new TranscriptChunk("abrimos o salao", 12.0)));
        Assert.Equal(0, runner.Tracker.CurrentIndex); // Rollback preservou sincronia local/remota!

        // Recuperação no próximo trecho (1 palavra confundida no início do próximo slide) -> avança para o índice 1!
        AlignmentDecision? recovered = await runner.OnTranscriptAsync(new TranscriptChunk("brilha sua luz aqui", 14.0));
        Assert.NotNull(recovered);
        Assert.Equal(AlignmentAction.Advance, recovered.Action);
        Assert.Equal(1, runner.Tracker.CurrentIndex);
        Assert.Equal(2, handler.Calls.Count(c => c.Url.Contains("ActionGoToIndex", StringComparison.Ordinal)));
    }
}
