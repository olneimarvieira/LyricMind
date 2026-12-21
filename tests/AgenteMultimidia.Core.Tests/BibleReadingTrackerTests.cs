using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Bible;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Core.Orchestration;
using AgenteMultimidia.Infrastructure.Bible;
using AgenteMultimidia.Infrastructure.Stt;
using Xunit;

namespace AgenteMultimidia.Core.Tests;

public sealed class BibleReadingTrackerTests
{
    private const string Joao316 =
        "Porque Deus amou o mundo de tal maneira, que deu o seu Filho unigênito, para que todo aquele que nele crê não pereça, mas tenha a vida eterna.";
    private const string Joao317 =
        "Porque Deus não enviou o seu Filho ao mundo para julgar o mundo, mas para que o mundo seja salvo por meio dele.";
    private const string Joao318 =
        "Quem nele crê não é julgado; mas quem não crê já está julgado, porquanto não crê no nome do unigênito Filho de Deus.";
    private const string Salmos236 =
        "Certamente que a bondade e a misericórdia me seguirão todos os dias da minha vida; e habitarei na casa do Senhor por longos dias.";

    private sealed class RecordingProjectionController : IProjectionController
    {
        public string Name => "MockHolyrics";
        public bool ShadowMode { get; set; }
        public List<string> Calls { get; } = [];
        public bool FailNextShowVerse { get; set; }
        public bool FailNextSetTextHidden { get; set; }

        public Task<bool> TestConnectionAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<string?> GetCurrentPresentationJsonAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<Song?> GetSongAsync(string songId, CancellationToken ct = default) => Task.FromResult<Song?>(null);
        public Task NextSlideAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task PreviousSlideAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task GoToIndexAsync(int index, CancellationToken ct = default) => Task.CompletedTask;
        public Task ShowSongAsync(string songId, int? initialIndex = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task CreateSongAsync(Song song, CancellationToken ct = default) => Task.CompletedTask;

        public Task SetTextHiddenAsync(bool hidden, CancellationToken ct = default)
        {
            if (ShadowMode)
            {
                return Task.CompletedTask;
            }

            if (FailNextSetTextHidden)
            {
                FailNextSetTextHidden = false;
                throw new HttpRequestException("Simulated F9 error");
            }

            Calls.Add($"SetF9:{hidden}");
            return Task.CompletedTask;
        }

        public Task ShowVerseAsync(BibleReference reference, CancellationToken ct = default)
        {
            if (ShadowMode)
            {
                return Task.CompletedTask;
            }

            if (FailNextShowVerse)
            {
                FailNextShowVerse = false;
                throw new HttpRequestException("Simulated ShowVerse error");
            }

            Calls.Add($"ShowVerse:{reference.Formatted}|{reference.Version}");
            return Task.CompletedTask;
        }
    }

    private sealed class FakeVerifiedBibleProvider : IBibleTextProvider
    {
        private readonly Dictionary<(string Book, int Chapter, int Verse), string> _verses;
        private readonly Dictionary<(string Book, int Chapter), int> _chapterCounts;

        public FakeVerifiedBibleProvider(
            Dictionary<(string Book, int Chapter, int Verse), string> verses,
            Dictionary<(string Book, int Chapter), int> chapterCounts)
        {
            _verses = verses;
            _chapterCounts = chapterCounts;
        }

        public string Name => "MockVerified";

        public Task<BibleTextLookupResult> GetVerseTextAsync(BibleReference reference, CancellationToken ct = default)
        {
            if (_verses.TryGetValue((reference.Book, reference.Chapter, reference.VerseStart), out string? text))
            {
                int? count = _chapterCounts.TryGetValue((reference.Book, reference.Chapter), out int c) ? c : null;
                return Task.FromResult(new BibleTextLookupResult(
                    BibleTextLookupStatus.Found,
                    Text: text,
                    SourceName: Name,
                    ChapterVerseCount: count));
            }

            return Task.FromResult(new BibleTextLookupResult(BibleTextLookupStatus.PassageNotFound));
        }

        public Task<int?> GetChapterVerseCountAsync(string book, int chapter, string version, CancellationToken ct = default)
        {
            return Task.FromResult(_chapterCounts.TryGetValue((book, chapter), out int c) ? (int?)c : null);
        }
    }

    private sealed class FakeConsultationProvider : IBibleConsultationProvider
    {
        private readonly Dictionary<(string Book, int Chapter, int Verse), string> _verses;
        private readonly Dictionary<(string Book, int Chapter), int> _chapterCounts;

        public FakeConsultationProvider(
            Dictionary<(string Book, int Chapter, int Verse), string> verses,
            Dictionary<(string Book, int Chapter), int> chapterCounts)
        {
            _verses = verses;
            _chapterCounts = chapterCounts;
        }

        public BibleConsultationMetadata Metadata { get; } = new(
            "Bíblia Livre",
            "CC BY 3.0 BR",
            "Bíblia Livre (CC BY 3.0 BR)",
            "https://sites.google.com/site/biblialivre/");

        public Task<BibleConsultationResult> GetConsultationTextAsync(BibleReference reference, CancellationToken ct = default)
        {
            if (_verses.TryGetValue((reference.Book, reference.Chapter, reference.VerseStart), out string? text))
            {
                int? count = _chapterCounts.TryGetValue((reference.Book, reference.Chapter), out int c) ? c : null;
                return Task.FromResult(new BibleConsultationResult(
                    BibleTextLookupStatus.Found,
                    text,
                    Metadata,
                    count));
            }

            return Task.FromResult(new BibleConsultationResult(BibleTextLookupStatus.OutOfChapterBounds, Metadata: Metadata));
        }
    }

    private static FakeVerifiedBibleProvider CreateSampleVerifiedProvider() =>
        new(
            new Dictionary<(string, int, int), string>
            {
                [("João", 3, 16)] = Joao316,
                [("João", 3, 17)] = Joao317,
                [("João", 3, 18)] = Joao318,
                [("Salmos", 23, 6)] = Salmos236
            },
            new Dictionary<(string, int), int>
            {
                [("João", 3)] = 36,
                [("Salmos", 23)] = 6
            });

    private static FakeConsultationProvider CreateSampleConsultationProvider() =>
        new(
            new Dictionary<(string, int, int), string>
            {
                [("João", 3, 16)] = Joao316,
                [("João", 3, 17)] = Joao317,
                [("João", 3, 18)] = Joao318,
                [("Salmos", 23, 6)] = Salmos236
            },
            new Dictionary<(string, int), int>
            {
                [("João", 3)] = 36,
                [("Salmos", 23)] = 6
            });

    [Fact]
    public async Task ContinuousReading_AdvancesVisiblyWithoutBlinkingF9_AcrossMultipleVerses()
    {
        RecordingProjectionController controller = new() { ShadowMode = false };
        LiveProjectionRunner runner = new(controller, bibleTextProvider: CreateSampleVerifiedProvider());
        ServiceModeRouter router = new(runner);
        router.SetManualPhase(ServicePhase.Sermon);

        // 1. Pastor anuncia João 3:16 -> projeta visível
        await router.ProcessTranscriptAsync("João 3:16", "João 3:16", 10.0, "ARA");
        await router.ProcessTranscriptAsync(
            "Porque Deus amou o mundo de tal maneira que deu o seu Filho unigênito",
            "Porque Deus amou o mundo de tal maneira que deu o seu Filho unigênito",
            12.5,
            "ARA");

        // 2. Fim de João 3:16 -> avança VISÍVEL para João 3:17 (sem piscar F9!)
        ServiceModeRouteResult end16 = await router.ProcessTranscriptAsync(
            "para que todo aquele que nele crê não pereça mas tenha a vida eterna",
            "para que todo aquele que nele crê não pereça mas tenha a vida eterna",
            15.0,
            "ARA");

        Assert.Equal(BibleProjectionStatus.ProjectedLive, end16.BibleResult?.Status);
        Assert.Equal(BibleReadingAction.AdvanceGraceVisible, end16.BibleResult?.ReadingAction);
        Assert.Equal("João 3:17", runner.CurrentBibleReference?.Formatted);
        Assert.False(runner.IsTextHidden);
        Assert.Equal(BibleReadingStage.GraceNextVisible, runner.ReadingTracker.Stage);

        // 3. Pastor respira 1,5s (< 2,5s) e continua lendo João 3:17 -> confirma leitura contínua SEM NENHUM F9!
        ServiceModeRouteResult cont17 = await router.ProcessTranscriptAsync(
            "Pois Deus não enviou o seu Filho ao mundo para condenar o mundo",
            "Pois Deus não enviou o seu Filho ao mundo para condenar o mundo",
            16.5,
            "ARA");

        Assert.Null(cont17.BibleResult);
        Assert.Equal("João 3:17", runner.CurrentBibleReference?.Formatted);
        Assert.False(runner.IsTextHidden);
        Assert.Equal(BibleReadingStage.ReadingCurrent, runner.ReadingTracker.Stage);

        // 4. Pastor conclui João 3:17 -> avança VISÍVEL para João 3:18, zero chamadas SetF9 em toda a leitura contínua!
        ServiceModeRouteResult end17 = await router.ProcessTranscriptAsync(
            "mas para que o mundo seja salvo por meio dele",
            "mas para que o mundo seja salvo por meio dele",
            19.0,
            "ARA");

        Assert.Equal(BibleProjectionStatus.ProjectedLive, end17.BibleResult?.Status);
        Assert.Equal("João 3:18", runner.CurrentBibleReference?.Formatted);
        Assert.False(runner.IsTextHidden);
        Assert.Equal(
            ["ShowVerse:João 3:16|ARA", "ShowVerse:João 3:17|ARA", "ShowVerse:João 3:18|ARA"],
            controller.Calls);
    }

    [Fact]
    public async Task EndOfVerse_AdvancesVisibly_HidesWithF9OnCommentaryOrPause_AndRevealsIfReadingResumes()
    {
        RecordingProjectionController controller = new() { ShadowMode = false };
        LiveProjectionRunner runner = new(controller, bibleTextProvider: CreateSampleVerifiedProvider());
        ServiceModeRouter router = new(runner);
        router.SetManualPhase(ServicePhase.Sermon);

        // 1. Pastor anuncia João 3:16 -> projeta visível e NÃO oculta
        ServiceModeRouteResult openRes = await router.ProcessTranscriptAsync(
            "Vamos ler em João capítulo 3 versículo 16",
            "Vamos ler em João capítulo 3 versículo 16",
            timestampSeconds: 10.0,
            bibleVersion: "ARA");

        Assert.Equal(BibleProjectionStatus.ProjectedLive, openRes.BibleResult?.Status);
        Assert.Equal("João 3:16", runner.CurrentBibleReference?.Formatted);
        Assert.False(runner.IsTextHidden);
        Assert.False(runner.IsBibleStagedHidden);

        // 2. Pastor lê apenas a primeira metade -> continua visível
        ServiceModeRouteResult midRes = await router.ProcessTranscriptAsync(
            "Porque Deus amou o mundo de tal maneira que deu o seu Filho unigênito",
            "Porque Deus amou o mundo de tal maneira que deu o seu Filho unigênito",
            timestampSeconds: 13.0,
            bibleVersion: "ARA");

        Assert.Null(midRes.BibleResult);
        Assert.Equal("João 3:16", runner.CurrentBibleReference?.Formatted);
        Assert.False(runner.IsTextHidden);

        // 3. Pastor conclui a leitura (com erro de STT "eterno" vs "eterna")
        // -> Avança visível para João 3:17 e abre a janela de 2,5s (ainda sem F9!)
        ServiceModeRouteResult endRes = await router.ProcessTranscriptAsync(
            "para que todo aquele que nele crê não pereça mas tenha a vida eterno",
            "para que todo aquele que nele crê não pereça mas tenha a vida eterno",
            timestampSeconds: 16.0,
            bibleVersion: "ARA");

        Assert.Equal(BibleProjectionStatus.ProjectedLive, endRes.BibleResult?.Status);
        Assert.Equal(BibleReadingAction.AdvanceGraceVisible, endRes.BibleResult?.ReadingAction);
        Assert.Equal("João 3:17", runner.CurrentBibleReference?.Formatted);
        Assert.False(runner.IsTextHidden);
        Assert.Equal(BibleReadingStage.GraceNextVisible, runner.ReadingTracker.Stage);

        // 4. Pastor explica o versículo 16 em vez de ler o 17 (+1,5s, >= 4 palavras fora de v.17)
        // -> Oculta com F9 (SetF9:True) mantendo João 3:17 no backstage!
        ServiceModeRouteResult explainRes = await router.ProcessTranscriptAsync(
            "Irmãos, olha que amor maravilhoso, Deus amou o mundo e entregou o seu Filho por nós",
            "Irmãos, olha que amor maravilhoso, Deus amou o mundo e entregou o seu Filho por nós",
            timestampSeconds: 17.5,
            bibleVersion: "ARA");

        Assert.Equal(BibleProjectionStatus.StagedHiddenNext, explainRes.BibleResult?.Status);
        Assert.Equal(BibleReadingAction.HideGraceToBackstage, explainRes.BibleResult?.ReadingAction);
        Assert.True(runner.IsTextHidden);
        Assert.True(runner.IsBibleStagedHidden);
        Assert.Equal(
            ["ShowVerse:João 3:16|ARA", "ShowVerse:João 3:17|ARA", "SetF9:True"],
            controller.Calls);

        // 5. Fala fora do texto continua mantendo F9 oculto
        ServiceModeRouteResult offTopicRes = await router.ProcessTranscriptAsync(
            "Na semana que vem teremos encontro de casais aqui na igreja",
            "Na semana que vem teremos encontro de casais aqui na igreja",
            timestampSeconds: 24.0,
            bibleVersion: "ARA");

        Assert.Null(offTopicRes.BibleResult);
        Assert.True(runner.IsTextHidden);
        Assert.Equal(3, controller.Calls.Count);

        // 6. Mais tarde o pastor retoma a leitura de João 3:17 -> revela imediatamente (F9 OFF)!
        ServiceModeRouteResult revealRes = await router.ProcessTranscriptAsync(
            "Pois Deus não enviou o seu Filho ao mundo para condenar o mundo",
            "Pois Deus não enviou o seu Filho ao mundo para condenar o mundo",
            timestampSeconds: 28.0,
            bibleVersion: "ARA");

        Assert.Equal(BibleProjectionStatus.RevealedStaged, revealRes.BibleResult?.Status);
        Assert.Equal("João 3:17", runner.CurrentBibleReference?.Formatted);
        Assert.False(runner.IsTextHidden);
        Assert.False(runner.IsBibleStagedHidden);
        Assert.Equal("SetF9:False", controller.Calls[^1]);

        // 7. Pastor termina de ler João 3:17 e fica em silêncio por >= 2,5s -> oculta com F9 pelo timeout!
        ServiceModeRouteResult end17Res = await router.ProcessTranscriptAsync(
            "mas para que o mundo seja salvo por meio dele",
            "mas para que o mundo seja salvo por meio dele",
            timestampSeconds: 31.0,
            bibleVersion: "ARA");

        Assert.Equal(BibleProjectionStatus.ProjectedLive, end17Res.BibleResult?.Status);
        Assert.Equal("João 3:18", runner.CurrentBibleReference?.Formatted);
        Assert.False(runner.IsTextHidden);

        // Silêncio curto (+1,0s) ainda segura visível; silêncio >= 2,5s oculta com F9!
        BibleProjectionResult shortSilence = await runner.OnBibleSilenceTickAsync(32.0, "ARA");
        Assert.Equal(BibleProjectionStatus.Ignored, shortSilence.Status);
        Assert.False(runner.IsTextHidden);

        BibleProjectionResult longSilence = await runner.OnBibleSilenceTickAsync(33.6, "ARA");
        Assert.Equal(BibleProjectionStatus.StagedHiddenNext, longSilence.Status);
        Assert.Equal(BibleReadingAction.HideGraceToBackstage, longSilence.ReadingAction);
        Assert.True(runner.IsTextHidden);
        Assert.True(runner.IsBibleStagedHidden);
    }

    [Fact]
    public async Task ConsultationFallback_TracksReadingWithFuzzyTolerance_WithoutChangingProjectedVersion()
    {
        RecordingProjectionController controller = new() { ShadowMode = false };
        // Sem provedor verificado (como ocorre quando data/bibles/ARA.json não foi fornecido),
        // usa apenas Bíblia Livre como referência aproximada de leitura, mantendo NVI na projeção.
        LiveProjectionRunner runner = new(
            controller,
            bibleTextProvider: null,
            bibleReadingFallbackProvider: CreateSampleConsultationProvider());

        await runner.OnBibleTranscriptAsync("João 3:16", 10.0, "NVI");

        // Leitura com texto NVI ("tanto amou", "todo o que nele crê")
        await runner.OnBibleReadingTranscriptAsync(
            "Porque Deus tanto amou o mundo que deu o seu Filho Unigênito",
            12.0,
            "NVI");
        BibleProjectionResult advanceRes = await runner.OnBibleReadingTranscriptAsync(
            "para que todo o que nele crê não pereça mas tenha a vida eterna",
            14.5,
            "NVI");

        Assert.Equal(BibleProjectionStatus.ProjectedLive, advanceRes.Status);
        Assert.Equal(BibleReadingAction.AdvanceGraceVisible, advanceRes.ReadingAction);
        Assert.Equal("João 3:17", advanceRes.Reference?.Formatted);
        Assert.Equal("NVI", advanceRes.Reference?.Version);
        Assert.False(runner.IsTextHidden);
        Assert.Contains("ShowVerse:João 3:17|NVI", controller.Calls);

        // Após 2,5s sem continuar lendo v.17, oculta com F9
        BibleProjectionResult hideRes = await runner.OnBibleSilenceTickAsync(17.1, "NVI");
        Assert.Equal(BibleProjectionStatus.StagedHiddenNext, hideRes.Status);
        Assert.True(runner.IsTextHidden);
    }

    [Fact]
    public async Task ContinuousReadingWithoutPause_AdvancesVisibleDirectly()
    {
        RecordingProjectionController controller = new() { ShadowMode = false };
        LiveProjectionRunner runner = new(controller, bibleTextProvider: CreateSampleVerifiedProvider());

        await runner.OnBibleTranscriptAsync("João 3:16", 10.0, "ARA");
        await runner.OnBibleReadingTranscriptAsync(
            "Porque Deus amou o mundo de tal maneira que deu o seu Filho unigênito",
            12.0,
            "ARA");

        // Mesmo trecho termina o v.16 e já emenda o início do v.17
        BibleProjectionResult res = await runner.OnBibleReadingTranscriptAsync(
            "para que todo aquele que nele crê não pereça mas tenha a vida eterna porque Deus não enviou o seu Filho ao mundo",
            15.0,
            "ARA");

        Assert.Equal(BibleProjectionStatus.ProjectedLive, res.Status);
        Assert.Equal(BibleReadingAction.AdvanceVisible, res.ReadingAction);
        Assert.Equal("João 3:17", runner.CurrentBibleReference?.Formatted);
        Assert.False(runner.IsTextHidden);
        Assert.DoesNotContain("SetF9:True", controller.Calls);
    }

    [Fact]
    public async Task EndOfChapter_HidesWithF9_WithoutFabricatingNonexistentVerse()
    {
        RecordingProjectionController controller = new() { ShadowMode = false };
        LiveProjectionRunner runner = new(controller, bibleTextProvider: CreateSampleVerifiedProvider());

        await runner.OnBibleTranscriptAsync("Salmos 23:6", 10.0, "ARA");
        await runner.OnBibleReadingTranscriptAsync(
            "Certamente que a bondade e a misericórdia me seguirão todos os dias da minha vida",
            12.5,
            "ARA");
        BibleProjectionResult res = await runner.OnBibleReadingTranscriptAsync(
            "e habitarei na casa do Senhor por longos dias",
            15.0,
            "ARA");

        Assert.Equal(BibleProjectionStatus.HiddenEndOfChapter, res.Status);
        Assert.Equal("Salmos 23:6", runner.CurrentBibleReference?.Formatted);
        Assert.True(runner.IsTextHidden);
        Assert.False(runner.IsBibleStagedHidden);
        Assert.Equal(["ShowVerse:Salmos 23:6|ARA", "SetF9:True"], controller.Calls);
    }

    [Fact]
    public async Task ExplicitReferenceOrVoiceCommand_WhileStagedHidden_TakesPrecedenceAndUnhidesF9()
    {
        RecordingProjectionController controller = new() { ShadowMode = false };
        LiveProjectionRunner runner = new(controller, bibleTextProvider: CreateSampleVerifiedProvider());
        ServiceModeRouter router = new(runner);
        router.SetManualPhase(ServicePhase.Sermon);

        await router.ProcessTranscriptAsync("João 3:16", "João 3:16", 10.0, "ARA");
        await router.ProcessTranscriptAsync(Joao316, Joao316, 14.0, "ARA");
        // Expiração do delay coloca João 3:17 em backstage oculto com F9
        await runner.OnBibleSilenceTickAsync(17.0, "ARA");
        Assert.True(runner.IsBibleStagedHidden);
        Assert.Equal("João 3:17", runner.CurrentBibleReference?.Formatted);

        // Comando de voz explícito ("volta um versículo") deve voltar para João 3:16 e desocultar F9!
        ServiceModeRouteResult backRes = await router.ProcessTranscriptAsync(
            "volta um versículo",
            "volta um versículo",
            18.0,
            "ARA");

        Assert.Equal(BibleProjectionStatus.ProjectedLive, backRes.BibleResult?.Status);
        Assert.Equal("João 3:16", runner.CurrentBibleReference?.Formatted);
        Assert.False(runner.IsTextHidden);
        Assert.False(runner.IsBibleStagedHidden);
    }

    [Fact]
    public async Task ShadowMode_Pause_ToggleOff_AndHttpFailureRollback_AreRespected()
    {
        // 1. SHADOW MODE: 0 chamadas HTTP, estado local simulado corretamente (delay + F9)
        RecordingProjectionController shadowCtrl = new() { ShadowMode = true };
        LiveProjectionRunner shadowRunner = new(shadowCtrl, bibleTextProvider: CreateSampleVerifiedProvider());
        await shadowRunner.OnBibleTranscriptAsync("João 3:16", 10.0, "ARA");
        BibleProjectionResult shadowAdv = await shadowRunner.OnBibleReadingTranscriptAsync(Joao316, 14.0, "ARA");
        Assert.Equal(BibleProjectionStatus.SimulatedShadow, shadowAdv.Status);
        Assert.False(shadowRunner.IsTextHidden);
        BibleProjectionResult shadowStage = await shadowRunner.OnBibleSilenceTickAsync(16.6, "ARA");
        Assert.Equal(BibleProjectionStatus.StagedHiddenNext, shadowStage.Status);
        Assert.True(shadowRunner.IsBibleStagedHidden);
        Assert.Empty(shadowCtrl.Calls);

        // 2. Pausa (Kill-Switch) e AutoAdvanceBibleReading=false impedem avanço
        shadowRunner.Pause();
        BibleProjectionResult pausedRes = await shadowRunner.OnBibleReadingTranscriptAsync(Joao317, 18.0, "ARA");
        Assert.Equal(BibleProjectionStatus.Ignored, pausedRes.Status);
        Assert.True(shadowRunner.IsBibleStagedHidden);
        shadowRunner.Resume();

        shadowRunner.AutoAdvanceBibleReading = false;
        BibleProjectionResult disabledRes = await shadowRunner.OnBibleReadingTranscriptAsync(Joao317, 19.0, "ARA");
        Assert.Equal(BibleProjectionStatus.Ignored, disabledRes.Status);
        Assert.True(shadowRunner.IsBibleStagedHidden);

        // 3. Falha HTTP no ShowVerse ao avançar faz rollback do estado do ReadingTracker para permitir retry
        RecordingProjectionController liveCtrl = new() { ShadowMode = false };
        LiveProjectionRunner liveRunner = new(liveCtrl, bibleTextProvider: CreateSampleVerifiedProvider());
        await liveRunner.OnBibleTranscriptAsync("João 3:16", 10.0, "ARA");
        liveCtrl.FailNextShowVerse = true;

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            liveRunner.OnBibleReadingTranscriptAsync(Joao316, 14.0, "ARA"));

        Assert.Equal("João 3:16", liveRunner.CurrentBibleReference?.Formatted);
        Assert.Equal(BibleReadingStage.ReadingCurrent, liveRunner.ReadingTracker.Stage);

        // Retry posterior funciona normalmente
        BibleProjectionResult retryRes = await liveRunner.OnBibleReadingTranscriptAsync(
            "não pereça mas tenha a vida eterna",
            16.0,
            "ARA");
        Assert.Equal(BibleProjectionStatus.ProjectedLive, retryRes.Status);
        Assert.Equal("João 3:17", liveRunner.CurrentBibleReference?.Formatted);
    }

    [Fact]
    public async Task BriefCitationOfEndingWords_WithoutReadingVerse_DoesNotFalseTriggerHide()
    {
        RecordingProjectionController controller = new() { ShadowMode = false };
        LiveProjectionRunner runner = new(controller, bibleTextProvider: CreateSampleVerifiedProvider());

        await runner.OnBibleTranscriptAsync("João 3:16", 10.0, "ARA");

        // Pastor apenas comenta "hoje vamos falar sobre a vida eterna" sem ler o versículo
        BibleProjectionResult res = await runner.OnBibleReadingTranscriptAsync(
            "Hoje vamos falar sobre a vida eterna",
            14.0,
            "ARA");

        Assert.Equal(BibleProjectionStatus.Ignored, res.Status);
        Assert.False(runner.IsTextHidden);
        Assert.Equal("João 3:16", runner.CurrentBibleReference?.Formatted);
    }

    [Fact]
    public async Task RealConsultationDataset_WithWhisperSlidingWindowJitterAndSilence_AdvancesAndRevealsCleanly()
    {
        RecordingProjectionController controller = new() { ShadowMode = true };
        LocalConsultationBibleProvider realConsultation = new();
        LiveProjectionRunner runner = new(
            controller,
            bibleTextProvider: new LocalJsonBibleTextProvider(),
            bibleReadingFallbackProvider: realConsultation);
        ServiceModeRouter router = new(runner);
        router.SetManualPhase(ServicePhase.Sermon);

        // Simula o usuário selecionando João 3:16 antes de ativar o microfone (ResetSessionTiming deixa ReadingTracker em Idle)
        runner.RecordManualBibleProjection(new BibleReference("João", 3, 16, null, "ARA"));
        runner.ResetSessionTiming();

        // Janelas deslizantes reais do Whisper com pequenas correções no meio (como ocorre ao vivo no mic)
        string[] whisperWindows =
        [
            "Porque Deus amou o mundo de tal maneira",
            "amou o mundo de tal maneira que deu o seu Filho unigênito",
            "seu Filho unigênito para que todo aquele que nele crê não perece",
            "todo aquele que nele crê não pereça mas tenha a vida eterna"
        ];

        string prev = string.Empty;
        double ts = 1.1;
        ServiceModeRouteResult? lastRoute = null;
        foreach (string full in whisperWindows)
        {
            string delta = TranscriptDeltaExtractor.ExtractDelta(prev, full);
            prev = full;
            lastRoute = await router.ProcessTranscriptAsync(full, delta, ts, "ARA");
            ts += 1.1;
        }

        Assert.Equal(BibleProjectionStatus.SimulatedShadow, lastRoute?.BibleResult?.Status);
        Assert.Equal(BibleReadingAction.AdvanceGraceVisible, lastRoute?.BibleResult?.ReadingAction);
        Assert.Equal("João 3:17", runner.CurrentBibleReference?.Formatted);
        Assert.False(runner.IsTextHidden);

        // Pastor comenta fora do versículo após 1,5s -> oculta com F9 mantendo João 3:17 no backstage!
        ts += 1.5;
        ServiceModeRouteResult commentRes = await router.ProcessTranscriptAsync(
            "Olha que amor extraordinário de Deus por cada um de nós hoje",
            "Olha que amor extraordinário de Deus por cada um de nós hoje",
            ts,
            "ARA");
        ts += 1.5;
        Assert.Equal(BibleProjectionStatus.StagedHiddenNext, commentRes.BibleResult?.Status);
        Assert.True(runner.IsBibleStagedHidden);

        // Pastor começa a ler João 3:17 na versão NVI/ARA (diferente do texto da Bíblia Livre) -> revela F9 OFF!
        ServiceModeRouteResult revealRes = await router.ProcessTranscriptAsync(
            "Porque Deus não enviou o seu Filho ao mundo para condenar o mundo",
            "Porque Deus não enviou o seu Filho ao mundo para condenar o mundo",
            ts,
            "ARA");

        Assert.Equal(BibleProjectionStatus.RevealedStaged, revealRes.BibleResult?.Status);
        Assert.False(runner.IsTextHidden);
        Assert.False(runner.IsBibleStagedHidden);
    }

    [Fact]
    public async Task ShortVerseReadQuicklyFollowedBySilenceTick_AdvancesVisiblyAndHidesAfterGraceTimeout()
    {
        RecordingProjectionController controller = new() { ShadowMode = true };
        LocalConsultationBibleProvider realConsultation = new();
        LiveProjectionRunner runner = new(
            controller,
            bibleTextProvider: null,
            bibleReadingFallbackProvider: realConsultation);

        // Abre Salmos 23:1 por voz em t=10.0s
        await runner.OnBibleTranscriptAsync("Salmos 23:1", 10.0, "ARA");

        // Pastor lê rapidamente em t=10.3s (antes de 0.5s) e depois pausa em silêncio em t=11.4s
        BibleProjectionResult earlyRes = await runner.OnBibleReadingTranscriptAsync(
            "O Senhor é o meu pastor e nada me faltará",
            "O Senhor é o meu pastor e nada me faltará",
            10.3,
            "ARA");
        Assert.Equal(BibleProjectionStatus.Ignored, earlyRes.Status);

        BibleProjectionResult silenceAdvance = await runner.OnBibleSilenceTickAsync(11.4, "ARA");
        Assert.Equal(BibleProjectionStatus.SimulatedShadow, silenceAdvance.Status);
        Assert.Equal("Salmos 23:2", runner.CurrentBibleReference?.Formatted);
        Assert.False(runner.IsTextHidden);

        // Mais 2,6s de silêncio sem ler Salmos 23:2 -> oculta com F9!
        BibleProjectionResult silenceHide = await runner.OnBibleSilenceTickAsync(14.0, "ARA");
        Assert.Equal(BibleProjectionStatus.StagedHiddenNext, silenceHide.Status);
        Assert.True(runner.IsBibleStagedHidden);
    }
}
