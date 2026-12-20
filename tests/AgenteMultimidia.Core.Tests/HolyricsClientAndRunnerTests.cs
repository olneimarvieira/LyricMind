using System.Net;
using System.Text;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Core.Orchestration;
using AgenteMultimidia.Infrastructure.Projection;

namespace AgenteMultimidia.Core.Tests;

public sealed class HolyricsClientAndRunnerTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<(string Url, string Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            string url = request.RequestUri?.ToString() ?? string.Empty;
            Calls.Add((url, body));

            string responseJson = url.Contains("GetSong", StringComparison.Ordinal)
                ? """{"data":{"id":"42","title":"Hino","lyrics":"[Verso]\nAbrimos o coracao\n\n[Refrao]\nBrilha Tua luz"}}"""
                : url.Contains("GetCurrentPresentation", StringComparison.Ordinal)
                    ? """{"data":{"type":"MUSIC","id":"42","name":"Cântico de Demonstração","slide_index":1}}"""
                    : """{"ok":true}""";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        }
    }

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
        Assert.Contains("ActionNext", handler.Calls[0].Url, StringComparison.Ordinal);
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
}
