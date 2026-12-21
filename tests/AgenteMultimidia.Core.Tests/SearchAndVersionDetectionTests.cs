using System.Net;
using System.Text;
using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Bible;
using AgenteMultimidia.Core.Discovery;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Core.Orchestration;
using AgenteMultimidia.Infrastructure.Projection;
using Xunit;

namespace AgenteMultimidia.Core.Tests;

public sealed class SearchAndVersionDetectionTests
{
    [Fact]
    public async Task HolyricsSearchSongs_SendsOfficialSearchLyricsPayload_AndParsesResults()
    {
        string? capturedUrl = null;
        string? capturedBody = null;

        StubHandler handler = new(req =>
        {
            capturedUrl = req.RequestUri?.ToString();
            capturedBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            string json = """
                {
                  "status": "ok",
                  "data": [
                    { "id": "song-10", "title": "Cântico de Gratidão", "artist": "Ministério Local" },
                    { "id": "song-20", "title": "Nova Aurora", "artist": "" },
                    { "id": "song-10", "title": "Duplicado", "artist": "" }
                  ]
                }
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "TOK123", shadowMode: true);

        IReadOnlyList<HolyricsSongSummary> songs = await client.SearchSongsAsync("nova aurora", searchInLyrics: true);

        Assert.NotNull(capturedUrl);
        Assert.Contains("/api/SearchLyrics?token=TOK123", capturedUrl);
        Assert.NotNull(capturedBody);
        Assert.Contains("\"text\":\"nova aurora\"", capturedBody);
        Assert.Contains("\"lyrics\":true", capturedBody);

        Assert.Equal(2, songs.Count);
        Assert.Equal("song-10", songs[0].Id);
        Assert.Equal("Cântico de Gratidão · Ministério Local", songs[0].DisplayLabel);
        Assert.Equal("song-20", songs[1].Id);
        Assert.Equal("Nova Aurora", songs[1].DisplayLabel);
    }

    [Fact]
    public async Task HolyricsSearchSongs_ThrowsOnApiErrorStatusWithoutLeakingToken()
    {
        StubHandler handler = new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"status":"error","error":"permission_denied"}""", Encoding.UTF8, "application/json")
        });

        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "TOK123", shadowMode: true);

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.SearchSongsAsync("aurora"));
        Assert.Contains("permission_denied", ex.Message);
        Assert.DoesNotContain("TOK123", ex.Message);
    }

    [Theory]
    [InlineData("João 3:16 na Nova Versão Internacional", "NVI")]
    [InlineData("Romanos 8:28 na Almeida Revista e Atualizada", "ARA")]
    [InlineData("Salmos 23 na Nova Tradução na Linguagem de Hoje", "NTLH")]
    [InlineData("Filipenses 4:13 na Nova Versão Transformadora", "NVT")]
    [InlineData("João 14:6 na Almeida Corrigida Fiel", "ACF")]
    [InlineData("Abra em Romanos 8:28 na NVI", "NVI")]
    [InlineData("Romanos 8:28 sem mencionar tradução", null)]
    public void TryExtractExplicitVersion_RecognizesAcronymsAndFullSpokenNames(string text, string? expected)
    {
        Assert.Equal(expected, BibleReferenceParser.TryExtractExplicitVersion(text));
    }

    [Fact]
    public async Task BibleVersionDetector_SuggestsBetterVersionWhenReadingMatchesClearly_AndStaysSilentWhenCatalogsMissing()
    {
        Dictionary<(string Version, string Ref), string> catalog = new()
        {
            [("ARA", "João 3:16")] = "Porque Deus amou ao mundo de tal maneira que deu o seu Filho unigenito para que todo o que nele cre nao pereca",
            [("NVI", "João 3:16")] = "Porque Deus tanto amou o mundo que deu o seu Filho Unigenito para que todo o que nele crer nao pereca",
            [("NTLH", "João 3:16")] = "Porque Deus amou o mundo tanto que deu o seu unico Filho para que todo aquele que nele crer nao morra mas tenha a vida eterna"
        };

        FakeBibleProvider provider = new(catalog);
        BibleReference refAra = new("João", 3, 16, null, "ARA");

        // Pastor lê frase claramente no estilo da NTLH ("deu o seu unico filho ... nao morra mas tenha a vida eterna")
        BibleVersionSuggestion? suggestion = await BibleVersionDetector.DetectBetterVersionAsync(
            refAra,
            "deu o seu unico filho para que todo aquele que nele crer nao morra mas tenha a vida eterna",
            currentVersion: "ARA",
            candidateVersions: ["ARA", "NVI", "NTLH"],
            provider);

        Assert.NotNull(suggestion);
        Assert.Equal("NTLH", suggestion.SuggestedVersion);
        Assert.True(suggestion.SuggestedScore >= BibleVersionDetector.MinSuggestedScore);
        Assert.True(suggestion.SuggestedScore - suggestion.CurrentScore >= BibleVersionDetector.MinMarginOverCurrent);

        // Quando já está na versão certa (NTLH), não sugere troca
        BibleVersionSuggestion? noneNeeded = await BibleVersionDetector.DetectBetterVersionAsync(
            refAra with { Version = "NTLH" },
            "deu o seu unico filho para que todo aquele que nele crer nao morra mas tenha a vida eterna",
            currentVersion: "NTLH",
            candidateVersions: ["ARA", "NVI", "NTLH"],
            provider);
        Assert.Null(noneNeeded);

        // Sem catálogos locais verificados, retorna null honestamente (nunca inventa)
        FakeBibleProvider emptyProvider = new(new Dictionary<(string, string), string>());
        BibleVersionSuggestion? missing = await BibleVersionDetector.DetectBetterVersionAsync(
            refAra,
            "deu o seu unico filho para que todo aquele que nele crer nao morra",
            currentVersion: "ARA",
            candidateVersions: ["ARA", "NVI", "NTLH"],
            emptyProvider);
        Assert.Null(missing);
    }

    [Fact]
    public async Task DemoSongReplay_AdvancesAllSlides_SwitchesToBible_AndHandlesSplitTickBackVoiceCommand()
    {
        const string demoLyrics = """
            [Verso 1]
            Ao romper da nova aurora
            Ergue-se a nossa voz em paz
            Cada passo em Teu caminho
            Força e esperança traz

            [Verso 2]
            Mesmo quando o vento sopra
            Firme está o nosso altar
            Tua luz acende o dia
            E nos guia ao caminhar

            [Refrão]
            Toda honra e gratidão
            Cantaremos sem cessar

            [Refrão 2]
            Tua graça nos sustenta
            E renova o nosso lar
            """;

        IReadOnlyList<Slide> slides = LyricsFormatter.Format(demoLyrics);
        Song song = new("demo", "Cântico de Demonstração", "", slides);
        LiveProjectionRunner runner = new(new ShadowStubController());
        runner.LoadSong(song);
        ServiceModeRouter router = new(runner);

        ServiceModeRouteResult r1 = await router.ProcessTranscriptAsync(
            "Ao romper da nova aurora Ergue-se a nossa voz em paz",
            "Ao romper da nova aurora Ergue-se a nossa voz em paz", 2.0, "ARA");
        Assert.Equal(0, r1.WorshipDecision?.TargetIndex);

        ServiceModeRouteResult r2 = await router.ProcessTranscriptAsync(
            "Cada passo em Teu caminho Força e esperança traz",
            "Cada passo em Teu caminho Força e esperança traz", 8.0, "ARA");
        Assert.Equal(AlignmentAction.Advance, r2.WorshipDecision?.Action);
        Assert.Equal(1, r2.WorshipDecision?.TargetIndex);

        ServiceModeRouteResult r3 = await router.ProcessTranscriptAsync(
            "Mesmo quando o vento sopra Firme está o nosso altar Tua luz acende o dia E nos guia ao caminhar",
            "E nos guia ao caminhar", 16.0, "ARA");
        Assert.Equal(AlignmentAction.Advance, r3.WorshipDecision?.Action);
        Assert.Equal(2, r3.WorshipDecision?.TargetIndex);

        ServiceModeRouteResult r4 = await router.ProcessTranscriptAsync(
            "Toda honra e gratidão Cantaremos sem cessar",
            "Cantaremos sem cessar", 23.0, "ARA");
        Assert.Equal(AlignmentAction.Advance, r4.WorshipDecision?.Action);
        Assert.Equal(3, r4.WorshipDecision?.TargetIndex);

        // Transição automática Louvor -> Palavra (Romanos 8:28)
        ServiceModeRouteResult r5 = await router.ProcessTranscriptAsync(
            "Vamos abrir a palavra do Senhor em Romanos capítulo 8 versículo 28",
            "Romanos capítulo 8 versículo 28", 38.0, "ARA");
        Assert.True(r5.ModeChanged);
        Assert.Equal(ServicePhase.Sermon, r5.TargetPhase);
        Assert.Equal("Romanos 8:28", r5.BibleResult?.Reference?.Formatted);

        // Comando vocal dividido entre ticks ("Agora volta um vento" -> "Agora volta um versículo", delta="versículo")
        _ = await router.ProcessTranscriptAsync("Agora volta um vento", "Agora volta um vento", 46.0, "ARA");
        ServiceModeRouteResult r6 = await router.ProcessTranscriptAsync("Agora volta um versículo", "versículo", 47.2, "ARA");
        Assert.Equal("Romanos 8:27", r6.BibleResult?.Reference?.Formatted);
        Assert.Equal(BibleProjectionStatus.SimulatedShadow, r6.BibleResult?.Status);
    }

    private sealed class ShadowStubController : IProjectionController
    {
        public string Name => "ShadowStub";
        public bool ShadowMode { get; set; } = true;
        public Task<bool> TestConnectionAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<string?> GetCurrentPresentationJsonAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<Song?> GetSongAsync(string songId, CancellationToken ct = default) => Task.FromResult<Song?>(null);
        public Task NextSlideAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task PreviousSlideAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task GoToIndexAsync(int index, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetTextHiddenAsync(bool hidden, CancellationToken ct = default) => Task.CompletedTask;
        public Task ShowSongAsync(string songId, int? initialIndex = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ShowVerseAsync(BibleReference reference, CancellationToken ct = default) => Task.CompletedTask;
        public Task CreateSongAsync(Song song, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class FakeBibleProvider(Dictionary<(string Version, string Ref), string> data) : IBibleTextProvider
    {
        public string Name => "FakeCatalog";

        public Task<BibleTextLookupResult> GetVerseTextAsync(BibleReference reference, CancellationToken cancellationToken = default)
        {
            string keyVer = (reference.Version ?? string.Empty).ToUpperInvariant();
            if (data.TryGetValue((keyVer, reference.Formatted), out string? text))
            {
                return Task.FromResult(new BibleTextLookupResult(BibleTextLookupStatus.Found, text, $"Mock {keyVer}"));
            }

            return Task.FromResult(new BibleTextLookupResult(BibleTextLookupStatus.VersionUnavailable));
        }

        public Task<int?> GetChapterVerseCountAsync(string book, int chapter, string version, CancellationToken cancellationToken = default) =>
            Task.FromResult<int?>(null);
    }
}
