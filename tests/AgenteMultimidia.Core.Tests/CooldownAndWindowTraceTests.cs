using System.Diagnostics;
using System.Net;
using System.Text;
using AgenteMultimidia.Core.Alignment;
using AgenteMultimidia.Core.Audit;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Core.Orchestration;
using AgenteMultimidia.Infrastructure.Persistence;
using AgenteMultimidia.Infrastructure.Projection;

namespace AgenteMultimidia.Core.Tests;

/// <summary>
/// O cooldown evita eco e oscilação, mas não pode atrasar quem já entrou no próximo slide.
/// </summary>
public sealed class CooldownAndWindowTraceTests
{
    private static readonly SlideTrackerOptions Options = new() { EnableAnticipation = true, CooldownSeconds = 1.25 };

    private static Song CreateSong() => new("s1", "Demo", "", [
        new Slide(0, "Rios correm pelo vale\nOnde a sede terminou"),
        new Slide(1, "Sobre as águas mais profundas\nTeu abraço me encontrou"),
        new Slide(2, "Nenhuma sombra resiste\nQuando brilha teu olhar"),
        new Slide(3, "Minha casa se alegra\nPorque vieste morar")
    ]);

    private static SlideTracker TrackerThatJustEnteredSlide1(Song? song = null)
    {
        SlideTracker tracker = new(song ?? CreateSong(), Options);
        AlignmentDecision late = tracker.Update(new TranscriptChunk("sobre as aguas mais profundas", 10.0));
        Assert.Equal(1, late.TargetIndex);
        return tracker;
    }

    [Fact]
    public void Cooldown_AllowsNextSlide_WhenPreviousChangeWasLate()
    {
        SlideTracker tracker = TrackerThatJustEnteredSlide1();

        AlignmentDecision next = tracker.Update(new TranscriptChunk("nenhuma sombra resiste", 11.0));

        Assert.Equal(AlignmentAction.Advance, next.Action);
        Assert.Equal(2, next.TargetIndex);
    }

    [Fact]
    public void Cooldown_StillBlocksReturnsAndJumps()
    {
        SlideTracker tracker = TrackerThatJustEnteredSlide1();

        AlignmentDecision back = tracker.Update(new TranscriptChunk("rios correm pelo vale onde a sede terminou", 10.5));
        AlignmentDecision far = tracker.Update(new TranscriptChunk("minha casa se alegra porque vieste morar", 11.0));

        Assert.True(back.IsCooldownHold);
        Assert.True(far.IsCooldownHold);
        Assert.Equal(1, tracker.CurrentIndex);
    }

    [Fact]
    public void Cooldown_DoesNotMistakeEchoForRepeatedChorus()
    {
        // O slide 2 é igual ao 0: o eco do slide recém-deixado não pode pular o slide 1.
        Song song = new("r", "Repetida", "", [
            new Slide(0, "Rios correm pelo vale\nOnde a sede terminou"),
            new Slide(1, "Sobre as águas mais profundas\nTeu abraço me encontrou"),
            new Slide(2, "Rios correm pelo vale\nOnde a sede terminou")
        ]);
        SlideTracker tracker = TrackerThatJustEnteredSlide1(song);

        AlignmentDecision echo = tracker.Update(new TranscriptChunk("rios correm pelo vale", 11.0));

        Assert.True(echo.IsCooldownHold);
        Assert.Equal(1, tracker.CurrentIndex);
    }

    [Fact]
    public void Cooldown_NeverOverridesManualChoice()
    {
        SlideTracker tracker = new(CreateSong(), Options);
        tracker.SetCurrentIndex(1, 10.0);

        AlignmentDecision next = tracker.Update(new TranscriptChunk("nenhuma sombra resiste", 11.0));

        Assert.True(next.IsCooldownHold);
        Assert.Equal(1, tracker.CurrentIndex);
    }

    [Fact]
    public void Cooldown_ShortSlideCanFinishBeforeItEnds()
    {
        Song song = new("c", "Curta", "", [
            new Slide(0, "Rios correm pelo vale"),
            new Slide(1, "Sobre águas profundas"),
            new Slide(2, "Nenhuma sombra resiste")
        ]);
        SlideTracker tracker = new(song, Options);
        Assert.Equal(1, tracker.Update(new TranscriptChunk("rios correm pelo vale", 10.0)).TargetIndex);

        AlignmentDecision next = tracker.Update(new TranscriptChunk("sobre aguas profundas", 11.0));

        Assert.Equal(AlignmentAction.Advance, next.Action);
        Assert.Equal(2, next.TargetIndex);
    }

    [Theory]
    [InlineData("nenhuma sombra", true)]
    [InlineData("nenhuma obra", false)]
    [InlineData("igreja levanta as maos vamos orar agora", false)]
    [InlineData("teu abraco", false)]
    public void Cooldown_AcceptsTwoWordsOnlyWhenTheyClearlyBelongToNextSlide(string heard, bool advances)
    {
        SlideTracker tracker = TrackerThatJustEnteredSlide1();

        AlignmentDecision decision = tracker.Update(new TranscriptChunk(heard, 11.0));

        Assert.Equal(advances ? 2 : 1, decision.TargetIndex);
        Assert.Equal(!advances, decision.IsCooldownHold);
    }

    [Fact]
    public void HeldWords_AreReevaluatedOnceAfterCooldown_AndExpire()
    {
        SlideTracker tracker = TrackerThatJustEnteredSlide1();
        Assert.True(tracker.Update(new TranscriptChunk("minha casa se alegra porque vieste morar", 11.0)).IsCooldownHold);

        Assert.Null(tracker.ReevaluateHeldWords(11.1));
        Assert.Equal(3, tracker.ReevaluateHeldWords(11.5)!.TargetIndex);
        Assert.Null(tracker.ReevaluateHeldWords(13.0));

        SlideTracker stale = TrackerThatJustEnteredSlide1();
        stale.Update(new TranscriptChunk("minha casa se alegra porque vieste morar", 11.0));
        Assert.Null(stale.ReevaluateHeldWords(20.0));
        Assert.Equal(1, stale.CurrentIndex);
    }

    [Theory]
    [InlineData(true, 3)]
    [InlineData(false, 1)]
    public async Task SilenceWindow_AppliesHeldWords_UnlessBibleIsOnScreen(bool songOnScreen, int expectedSlide)
    {
        (LiveProjectionRunner runner, List<string> calls) = CreateLiveRunner();
        ServiceModeRouter router = new(runner) { AutoSwitchEnabled = false };
        await runner.OnTranscriptAsync(new TranscriptChunk("sobre as aguas mais profundas", 10.0));
        await runner.OnTranscriptAsync(new TranscriptChunk("minha casa se alegra porque vieste morar", 11.0));
        if (!songOnScreen)
        {
            router.NotifyRemotePresentation("BIBLE", "jo-3-16");
        }

        calls.Clear();
        WindowTrace trace = new(Stopwatch.GetTimestamp());
        await router.ProcessWorshipSilenceAsync(12.0, trace);

        Assert.Equal(expectedSlide, runner.Tracker!.CurrentIndex);
        Assert.Equal(songOnScreen ? 1 : 0, calls.Count);
        Assert.Equal(songOnScreen, trace.SendFinishedAt is not null);
    }

    [Fact]
    public async Task SilenceWindow_RestoresSlide_WhenHolyricsRefuses()
    {
        (LiveProjectionRunner runner, _) = CreateLiveRunner(failAfter: 1);
        await runner.OnTranscriptAsync(new TranscriptChunk("sobre as aguas mais profundas", 10.0));
        await runner.OnTranscriptAsync(new TranscriptChunk("minha casa se alegra porque vieste morar", 11.0));
        WindowTrace trace = new(Stopwatch.GetTimestamp());

        await Assert.ThrowsAsync<HttpRequestException>(() => runner.OnSilenceTickAsync(12.0, trace));

        Assert.True(trace.SendFailed);
        Assert.Equal(1, runner.Tracker!.CurrentIndex);
    }

    [Fact]
    public async Task Trace_FollowsWindowFromCaptureToHolyricsReply_AndStaysOutOfReport()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"lyricmind-trace-{Guid.NewGuid():N}");
        try
        {
            (LiveProjectionRunner runner, _) = CreateLiveRunner(replyDelayMs: 40);
            JsonlEventAuditStore store = new(dir);
            EventAuditRecorder recorder = new(store) { IsEnabled = true };
            long captured = Stopwatch.GetTimestamp();
            WindowTrace sent = new(captured, Stopwatch.GetTimestamp());
            WindowTrace held = new(captured, Stopwatch.GetTimestamp());
            await runner.OnTranscriptAsync(new TranscriptChunk("sobre as aguas mais profundas", 10.0, Trace: sent));
            await runner.OnTranscriptAsync(new TranscriptChunk("minha casa se alegra", 11.0, Trace: held));
            await recorder.RecordWindowTraceAsync("c1", sent, "texto", "Worship", 10.0, 4.0, 900, null, "Demo", shadowMode: false);
            await recorder.RecordWindowTraceAsync("c2", held, "texto", "Worship", 11.0, 4.0, 900, null, "Demo", shadowMode: false);

            string[] lines = await File.ReadAllLinesAsync(Directory.GetFiles(dir, "*.jsonl").Single());
            using System.Text.Json.JsonDocument first = System.Text.Json.JsonDocument.Parse(lines[0]);
            System.Text.Json.JsonElement timing = first.RootElement.GetProperty("timing");
            double decided = timing.GetProperty("decidedMs").GetDouble();
            double started = timing.GetProperty("sendStartedMs").GetDouble();
            Assert.True(timing.GetProperty("asrReturnedMs").GetDouble() <= decided);
            Assert.True(decided <= started);
            Assert.True(timing.GetProperty("sendFinishedMs").GetDouble() - started >= 30);
            Assert.Contains("\"blockedByCooldown\":true", lines[1]);

            EventAuditReport report = await store.LoadReportAsync(recorder.ActiveEventId);
            Assert.Empty(report.Entries);
            Assert.Equal(0, report.Metrics.TotalEntries);
            Assert.Equal(0, (await store.ListEventsAsync()).Single().EntryCount);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private static (LiveProjectionRunner Runner, List<string> Calls) CreateLiveRunner(int failAfter = int.MaxValue, int replyDelayMs = 0)
    {
        List<string> calls = [];
        HolyricsClient client = new(new HttpClient(new Handler(calls, failAfter, replyDelayMs)), "http://127.0.0.1:8091", "tok", shadowMode: false);
        LiveProjectionRunner runner = new(client, Options);
        runner.LoadSong(CreateSong());
        return (runner, calls);
    }

    private sealed class Handler(List<string> calls, int failAfter, int delayMs) : HttpMessageHandler
    {
        private int _count;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            calls.Add(request.RequestUri!.Segments[^1]);
            await Task.Delay(delayMs, cancellationToken);
            return ++_count > failAfter
                ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"ok"}""", Encoding.UTF8, "application/json") };
        }
    }
}
