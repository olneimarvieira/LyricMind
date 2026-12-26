using System.Net;
using System.Text;
using System.Text.Json;
using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Core.Orchestration;
using AgenteMultimidia.Infrastructure.Projection;

namespace AgenteMultimidia.Core.Tests;

/// <summary>
/// Sincronia entre o LyricMind e o Holyrics quando comandos falham, concorrem ou saem do SHADOW MODE.
/// </summary>
public sealed class LiveSyncTests
{
    [Fact]
    public async Task F9Failure_DoesNotUndoSlideAlreadyConfirmed()
    {
        FakeHolyrics holyrics = new();
        LiveProjectionRunner runner = CreateRunner(holyrics);
        await runner.SetTextHiddenAsync(true);
        holyrics.BeforeAction = action => action == "SetF9" ? HttpStatusCode.InternalServerError : null;

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            runner.OnTranscriptAsync(new TranscriptChunk("mesmo em meio a tempestade tua voz traz calmaria", 10.0)));

        Assert.Equal(2, holyrics.SlideIndex);
        Assert.Equal(2, runner.Tracker!.CurrentIndex);
        Assert.True(runner.IsTextHidden);
    }

    [Fact]
    public async Task ManualClickDuringFailingAutomaticSend_Prevails()
    {
        FakeHolyrics holyrics = new();
        LiveProjectionRunner runner = CreateRunner(holyrics);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int slideCalls = 0;
        holyrics.BeforeActionAsync = async action =>
        {
            if (action == "ActionGoToIndex" && ++slideCalls == 1)
            {
                started.SetResult();
                await release.Task;
                return HttpStatusCode.InternalServerError;
            }

            return null;
        };

        Task automatic = runner.OnTranscriptAsync(new TranscriptChunk("com fe e gratidao abrimos o coracao", 2.0));
        await started.Task;
        Task manual = runner.SyncManualSlideAsync(2, 3.0);
        release.SetResult();

        await Assert.ThrowsAsync<HttpRequestException>(() => automatic);
        await manual;
        Assert.Equal(2, holyrics.SlideIndex);
        Assert.Equal(2, runner.Tracker!.CurrentIndex);
    }

    [Fact]
    public async Task TimeoutAfterCommandWasExecuted_RereadsRealPosition()
    {
        FakeHolyrics holyrics = new();
        LiveProjectionRunner runner = CreateRunner(holyrics);
        holyrics.TimeoutAfterExecuting = "ActionGoToIndex";

        await Assert.ThrowsAsync<HolyricsCommunicationException>(() =>
            runner.OnTranscriptAsync(new TranscriptChunk("com fe e gratidao abrimos o coracao", 2.0)));
        Assert.Equal(1, holyrics.SlideIndex);
        Assert.Equal(0, runner.Tracker!.CurrentIndex);

        holyrics.TimeoutAfterExecuting = null;
        await runner.OnTranscriptAsync(new TranscriptChunk("palavra solta qualquer", 3.0));
        Assert.Equal(1, runner.Tracker.CurrentIndex);
    }

    [Fact]
    public async Task EnterLive_DiscardsSimulatedStateAndAdoptsHolyricsState()
    {
        FakeHolyrics holyrics = new() { SlideIndex = 1 };
        LiveProjectionRunner runner = CreateRunner(holyrics, shadow: true);
        await runner.SyncManualSlideAsync(2, 1.0);
        await runner.OnBibleTranscriptAsync("Romanos 6:10", 2.0, "ARA");
        await runner.SetTextHiddenAsync(true);
        Assert.True(runner.IsTextHidden);

        await runner.EnterLiveModeAsync();

        Assert.False(runner.ShadowMode);
        Assert.False(runner.IsTextHidden);
        Assert.True(runner.IsTextHiddenKnown);
        Assert.Equal(1, runner.Tracker!.CurrentIndex);
        Assert.Null(runner.CurrentBibleReference);

        // O F9 simulado não pode mais engolir o pedido real.
        await runner.SetTextHiddenAsync(true);
        Assert.True(holyrics.TextHidden);
    }

    [Fact]
    public async Task EnterLive_AdoptsRealF9()
    {
        FakeHolyrics holyrics = new() { TextHidden = true };
        LiveProjectionRunner runner = CreateRunner(holyrics, shadow: true);

        await runner.EnterLiveModeAsync();

        Assert.True(runner.IsTextHidden);
    }

    [Fact]
    public async Task EnterLive_StaysInShadowWhenHolyricsDoesNotAnswer()
    {
        FakeHolyrics holyrics = new() { TimeoutAfterExecuting = "GetCurrentPresentation" };
        LiveProjectionRunner runner = CreateRunner(holyrics, shadow: true);

        await Assert.ThrowsAsync<HolyricsCommunicationException>(() => runner.EnterLiveModeAsync());

        Assert.True(runner.ShadowMode);
    }

    [Fact]
    public async Task EnterLive_WithoutGetF9Permission_SendsNextF9CommandAnyway()
    {
        FakeHolyrics holyrics = new()
        {
            TextHidden = true,
            BeforeAction = action => action == "GetF9" ? HttpStatusCode.Forbidden : null
        };
        LiveProjectionRunner runner = CreateRunner(holyrics, shadow: true);

        await runner.EnterLiveModeAsync();
        Assert.False(runner.IsTextHiddenKnown);

        await runner.SetTextHiddenAsync(false);
        Assert.False(holyrics.TextHidden);
        Assert.True(runner.IsTextHiddenKnown);
    }

    [Fact]
    public async Task UnreliableIndexes_KeepRelativeAdvance()
    {
        FakeHolyrics holyrics = new();
        LiveProjectionRunner runner = CreateRunner(holyrics, reliableIndexes: false);

        await runner.OnTranscriptAsync(new TranscriptChunk("com fe e gratidao abrimos o coracao", 2.0));

        Assert.Contains("ActionNext", holyrics.Actions);
        Assert.DoesNotContain("ActionGoToIndex", holyrics.Actions);
    }

    [Theory]
    [InlineData("<html>login</html>")]
    [InlineData("nao e json")]
    public async Task NonJsonResponse_IsReportedAsCommunicationError(string body)
    {
        HolyricsClient client = CreateClient(body);
        await Assert.ThrowsAsync<HolyricsCommunicationException>(() => client.GetCurrentPresentationAsync());
        await Assert.ThrowsAsync<HolyricsCommunicationException>(() => client.SearchSongsAsync("graça"));
        await Assert.ThrowsAsync<HolyricsCommunicationException>(() => client.GetSongAsync("1"));
    }

    [Fact]
    public async Task ArrayRootResponse_IsHandled()
    {
        HolyricsClient client = CreateClient("""[{"id":"7","title":"Graça"}]""");
        Assert.Equal("7", Assert.Single(await client.SearchSongsAsync("graça")).Id);
        Assert.Null(await client.GetCurrentPresentationAsync());
        Assert.Null(await client.GetSongAsync("7"));
    }

    [Fact]
    public async Task CallerCancellation_IsNotReportedAsTimeout()
    {
        HolyricsClient client = CreateClient("{}");
        using CancellationTokenSource cts = new();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetSongAsync("7", cts.Token));
    }

    private static LiveProjectionRunner CreateRunner(FakeHolyrics holyrics, bool shadow = false, bool reliableIndexes = true)
    {
        HolyricsClient client = new(new HttpClient(holyrics), "http://127.0.0.1:8091", "tok", shadow);
        LiveProjectionRunner runner = new(client);
        runner.LoadSong(
            new Song("s1", "Demo", "", [
                new Slide(0, "Com fé e gratidão\nAbrimos o coração", "Verso 1"),
                new Slide(1, "Brilha Tua luz aqui\nGuia os passos até o fim", "Refrão"),
                new Slide(2, "Mesmo em meio à tempestade\nTua voz traz calmaria", "Verso 2")
            ]),
            remoteIndexesReliable: reliableIndexes);
        return runner;
    }

    private static HolyricsClient CreateClient(string body) =>
        new(new HttpClient(new FixedHandler(body)), "http://127.0.0.1:8091", "tok");

    private sealed class FixedHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) });
        }
    }

    /// <summary>
    /// Holyrics mínimo com estado próprio, para comparar o que ele exibe com o que o LyricMind acredita.
    /// </summary>
    private sealed class FakeHolyrics : HttpMessageHandler
    {
        public int SlideIndex { get; set; }
        public bool TextHidden { get; set; }
        public string? TimeoutAfterExecuting { get; set; }
        public Func<string, HttpStatusCode?>? BeforeAction { get; set; }
        public Func<string, Task<HttpStatusCode?>>? BeforeActionAsync { get; set; }
        public List<string> Actions { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string action = request.RequestUri!.Segments[^1];
            Actions.Add(action);
            HttpStatusCode? failure = BeforeAction?.Invoke(action);
            if (BeforeActionAsync is not null)
            {
                failure ??= await BeforeActionAsync(action);
            }

            if (failure is { } code)
            {
                return new HttpResponseMessage(code) { Content = new StringContent("""{"status":"error","error":"falha"}""") };
            }

            using JsonDocument body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            string data = "null";
            switch (action)
            {
                case "ActionGoToIndex":
                    SlideIndex = body.RootElement.GetProperty("index").GetInt32();
                    break;
                case "ActionNext":
                    SlideIndex++;
                    break;
                case "SetF9":
                    TextHidden = body.RootElement.GetProperty("enable").GetBoolean();
                    break;
                case "GetF9":
                    data = TextHidden ? "true" : "false";
                    break;
                case "GetCurrentPresentation":
                    data = $$"""{"id":"s1","type":"song","name":"Demo","slide_number":{{SlideIndex + 1}},"slides":[{"number":1,"text":"a"},{"number":2,"text":"b"},{"number":3,"text":"c"}]}""";
                    break;
            }

            if (action == TimeoutAfterExecuting)
            {
                throw new TaskCanceledException("timeout simulado");
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"status":"ok","data":{{data}}}""", Encoding.UTF8, "application/json")
            };
        }
    }
}
