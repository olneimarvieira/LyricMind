using System.Net;
using System.Text;
using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Alignment;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Core.Orchestration;
using AgenteMultimidia.Infrastructure.Persistence;
using AgenteMultimidia.Infrastructure.Projection;

namespace AgenteMultimidia.Core.Tests;

public sealed class AdaptiveReturnRecoveryAndSqliteTests
{
    private static Song BuildWorshipSong() => new(
        "demo-worship",
        "Cântico de Demonstração",
        "Equipe",
        [
            new Slide(0, "Ao romper da nova aurora\nErgue-se a nossa voz em paz\nCada passo em Teu caminho\nForça e esperança traz", "Verso 1"),
            new Slide(1, "Mesmo quando o vento sopra\nFirme está o nosso altar\nTua luz acende o dia\nE nos guia ao caminhar", "Verso 2"),
            new Slide(2, "Toda honra e gratidão\nCantaremos sem cessar", "Refrão"),
            new Slide(3, "Tua graça nos sustenta\nE renova o nosso lar", "Refrão 2")
        ]);

    [Fact]
    public void SlideTracker_TwoWordStrongUniqueOpening_ReturnsImmediatelyOnChorusAndBlocksRecentEco()
    {
        Song song = BuildWorshipSong();
        SlideTracker tracker = new(song, new SlideTrackerOptions
        {
            EnableAnticipation = true,
            CooldownSeconds = 1.0,
            RecentBackwardGuardSeconds = 6.0
        });

        // 1) Estando no último slide (Refrão 2, idx 3) após sair do slide 2 há mais de 6s:
        //    cantar apenas "toda honra" (2 palavras fortes únicas do Refrão, idx 2) já volta em 1 único chunk!
        tracker.SetCurrentIndex(2, timestampSeconds: 0.0);
        tracker.SetCurrentIndex(3, timestampSeconds: 3.0);
        tracker.ResetWindow();

        AlignmentDecision fastBack = tracker.Update(new TranscriptChunk("toda honra", 10.0));
        Assert.Equal(AlignmentAction.Jump, fastBack.Action);
        Assert.Equal(2, fastBack.TargetIndex);

        // 2) Guarda anti-eco imediato: se acabou de sair do slide 2 há apenas 2s (< 6s),
        //    "toda honra" NÃO deve puxar de volta imediatamente (evita oscilação 2 -> 3 -> 2).
        tracker.SetCurrentIndex(2, timestampSeconds: 15.0);
        tracker.SetCurrentIndex(3, timestampSeconds: 16.0);
        tracker.ResetWindow();

        AlignmentDecision blockedEco = tracker.Update(new TranscriptChunk("toda honra", 18.0));
        Assert.Equal(AlignmentAction.Hold, blockedEco.Action);
        Assert.Equal(3, blockedEco.TargetIndex);

        // 3) Duas palavras genéricas fora da música nunca disparam retorno falso.
        AlignmentDecision genericWords = tracker.Update(new TranscriptChunk("para sempre", 25.0));
        Assert.Equal(AlignmentAction.Hold, genericWords.Action);
    }

    [Fact]
    public async Task Runner_LostSyncHidesWithF9Faster_SearchesGlobally_AndJumpsBeforeUnhiding()
    {
        List<string> sentActions = [];
        using HttpClient http = new(new ActionRecordingHandler(sentActions));
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok-local", shadowMode: false);

        Song song = BuildWorshipSong();
        LiveProjectionRunner runner = new(client, new SlideTrackerOptions
        {
            EnableAnticipation = true,
            CooldownSeconds = 1.0
        })
        {
            AutoHideInstrumental = true,
            InstrumentalHideSeconds = 10.0,
            LostSyncHideSeconds = 3.5
        };
        runner.LoadSong(song, startIndex: 0);

        // 1) Cantor começa no slide 0 (estabelece vocal ativo)
        await runner.OnTranscriptAsync(new TranscriptChunk("ao romper da nova aurora", 1.0));
        Assert.False(runner.IsTextHidden);

        // 2) Cantor sai da letra / ministração espontânea por ~4s (3 chunks fora da música, bem abaixo dos 10s de silêncio)
        await runner.OnTranscriptAsync(new TranscriptChunk("igreja levanta as maos agora", 3.0));
        await runner.OnTranscriptAsync(new TranscriptChunk("vamos adorar ao rei eterno", 5.0));
        Assert.False(runner.IsTextHidden);

        await runner.OnTranscriptAsync(new TranscriptChunk("recebe a gloria neste lugar", 7.0));
        Assert.True(runner.IsTextHidden);
        Assert.True(runner.IsInLostSyncRecovery);
        Assert.Contains("SetF9:true", sentActions);

        // 3) Enquanto oculto com F9, a banda retoma direto no Refrão 2 (slide 3, distante do slide 0 antigo):
        //    busca global encontra o slide 3 em 1 único chunk e envia GoToIndex(3) ANTES de SetF9(false)!
        sentActions.Clear();
        AlignmentDecision? recovered = await runner.OnTranscriptAsync(
            new TranscriptChunk("tua graca nos sustenta e renova o nosso lar", 10.0));

        Assert.NotNull(recovered);
        Assert.Equal(AlignmentAction.Jump, recovered!.Action);
        Assert.Equal(3, recovered.TargetIndex);
        Assert.False(runner.IsTextHidden);
        Assert.False(runner.IsInLostSyncRecovery);

        int jumpPos = sentActions.FindIndex(a => a.StartsWith("ActionGoToIndex:3", StringComparison.Ordinal));
        int unhidePos = sentActions.FindIndex(a => a == "SetF9:false");
        Assert.True(jumpPos >= 0, $"Esperava ActionGoToIndex:3, recebeu: {string.Join(", ", sentActions)}");
        Assert.True(unhidePos > jumpPos, $"GoToIndex deve ocorrer ANTES de SetF9(false), ordem: {string.Join(", ", sentActions)}");
    }

    [Fact]
    public async Task SqliteTransitionStore_EnforcesCap_Decay_CorrectionPenalty_SignatureInvalidation_AndUnix0600()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"lyricmind-sqlite-test-{Guid.NewGuid():N}");
        string dbPath = Path.Combine(tempRoot, "lyricmind.db");

        try
        {
            SqliteSongTransitionStore store = new(dbPath);
            Song originalSong = BuildWorshipSong();
            string sigV1 = SongTransitionWeights.ComputeSongSignature(originalSong);

            DateTimeOffset day0 = new(2026, 12, 1, 19, 0, 0, TimeSpan.Zero);

            // 1) Mesmo após muitas repetições, bônus fica rigidamente limitado a MaxLearnedBonus (+0.06)
            for (int i = 0; i < 30; i++)
            {
                await store.RecordTransitionAsync(sigV1, originalSong.Title, fromIndex: 3, toIndex: 2, isManual: true, timestampUtc: day0);
            }

            IReadOnlyDictionary<(int FromIndex, int ToIndex), double> freshPriors =
                await store.GetTransitionPriorsAsync(sigV1, nowUtc: day0.AddHours(1));
            Assert.True(freshPriors.TryGetValue((3, 2), out double cappedBonus));
            Assert.InRange(cappedBonus, 0.055, SongTransitionWeights.MaxLearnedBonus);

            // 2) Decaimento temporal (meia-vida 45 dias): após 180 dias o peso cai fortemente
            await store.RecordTransitionAsync(sigV1, originalSong.Title, fromIndex: 2, toIndex: 0, isManual: false, timestampUtc: day0);
            IReadOnlyDictionary<(int FromIndex, int ToIndex), double> recentSingle =
                await store.GetTransitionPriorsAsync(sigV1, nowUtc: day0.AddDays(1));
            IReadOnlyDictionary<(int FromIndex, int ToIndex), double> staleSingle =
                await store.GetTransitionPriorsAsync(sigV1, nowUtc: day0.AddDays(180));
            Assert.True(recentSingle.ContainsKey((2, 0)));
            Assert.False(staleSingle.ContainsKey((2, 0)));

            // 3) Autocorreção imediata: penaliza transição errada (1 -> 3) e reforça a correta (1 -> 2)
            await store.RecordTransitionAsync(sigV1, originalSong.Title, fromIndex: 1, toIndex: 3, isManual: false, timestampUtc: day0);
            await store.RecordCorrectionPenaltyAsync(sigV1, originalSong.Title, wrongFromIndex: 1, wrongToIndex: 3, correctedToIndex: 2, timestampUtc: day0);

            IReadOnlyDictionary<(int FromIndex, int ToIndex), double> afterCorrection =
                await store.GetTransitionPriorsAsync(sigV1, nowUtc: day0.AddMinutes(5));
            Assert.False(afterCorrection.ContainsKey((1, 3)));
            Assert.True(afterCorrection.TryGetValue((1, 2), out double correctedBonus) && correctedBonus > 0.0);

            // 4) Invalidação automática por assinatura estrutural quando slides são editados no Holyrics
            Song editedSong = new(
                originalSong.Id,
                originalSong.Title,
                originalSong.Artist,
                [.. originalSong.Items, new Slide(4, "Aleluia ao Rei eterno\nDigno de toda adoração", "Final")]);
            string sigV2 = SongTransitionWeights.ComputeSongSignature(editedSong);
            Assert.NotEqual(sigV1, sigV2);
            IReadOnlyDictionary<(int FromIndex, int ToIndex), double> editedPriors =
                await store.GetTransitionPriorsAsync(sigV2, nowUtc: day0.AddMinutes(5));
            Assert.Empty(editedPriors);

            // 5) Estatísticas + Permissões Unix 0600 + ClearSong / ClearAll
            SongTransitionMemoryStats stats = await store.GetStatsAsync();
            Assert.Equal(1, stats.SongCount);
            Assert.True(stats.TransitionCount >= 3);

            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(dbPath));
            }

            await store.ClearSongAsync(sigV1);
            SongTransitionMemoryStats cleared = await store.GetStatsAsync();
            Assert.Equal(0, cleared.TransitionCount);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Runner_IsolatesOfflineTestsFromSqlite_AndRecordsLiveManualCorrectionPenalty()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"lyricmind-runner-sqlite-{Guid.NewGuid():N}");
        string dbPath = Path.Combine(tempRoot, "lyricmind.db");

        try
        {
            SqliteSongTransitionStore store = new(dbPath);
            List<string> sentActions = [];
            using HttpClient http = new(new ActionRecordingHandler(sentActions));
            HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok-local", shadowMode: false);

            Song song = BuildWorshipSong();
            LiveProjectionRunner runner = new(
                client,
                new SlideTrackerOptions { EnableAnticipation = true, CooldownSeconds = 1.0 },
                transitionMemoryStore: store);
            runner.LoadSong(song, startIndex: 0);

            // 1) Sessão offline de teste/demo NUNCA grava no SQLite
            runner.IsOfflineTestSession = true;
            await runner.SyncManualSlideAsync(2, timestampSeconds: 5.0);
            Assert.Equal(0, (await store.GetStatsAsync()).TransitionCount);

            // 2) Sessão ao vivo grava transição automática e, se o operador corrigir em < 4s, aplica penalidade + reforço!
            runner.IsOfflineTestSession = false;
            runner.LoadSong(song, startIndex: 0);
            await runner.OnTranscriptAsync(new TranscriptChunk("ao romper da nova aurora ergue se a nossa voz em paz", 1.0));
            await runner.OnTranscriptAsync(new TranscriptChunk("cada passo em teu caminho forca e esperanca traz", 3.0));
            Assert.Equal(1, runner.Tracker!.CurrentIndex);

            // Operador corrige imediatamente (< 4s) de 1 para 2 -> penaliza 0->1 e reforça 0->2!
            await runner.SyncManualSlideAsync(2, timestampSeconds: 3.5);
            IReadOnlyDictionary<(int FromIndex, int ToIndex), double> priors =
                await store.GetTransitionPriorsAsync(runner.CurrentSongSignature!);
            Assert.False(priors.ContainsKey((0, 1)));
            Assert.True(priors.TryGetValue((0, 2), out double boosted) && boosted > 0.0);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void JsonlEventAuditStore_SetStorageDirectory_SwitchesAndResetsToDefaultCleanly()
    {
        string customDir = Path.Combine(Path.GetTempPath(), $"lyricmind-custom-logs-{Guid.NewGuid():N}");
        JsonlEventAuditStore store = new();
        string defaultDir = store.StorageDirectory;

        store.SetStorageDirectory(customDir);
        string expected = Path.Combine(Path.GetFullPath(customDir), JsonlEventAuditStore.CustomDirectoryName);
        Assert.Equal(expected, store.StorageDirectory);

        // Escolher a própria subpasta não cria outra dentro dela.
        store.SetStorageDirectory(expected);
        Assert.Equal(expected, store.StorageDirectory);

        store.SetStorageDirectory(string.Empty);
        Assert.Equal(defaultDir, store.StorageDirectory);
    }

    private sealed class ActionRecordingHandler(List<string> actions) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri?.AbsolutePath ?? string.Empty;
            string action = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? path;
            string body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;

            if (action.Equals("SetF9", StringComparison.OrdinalIgnoreCase))
            {
                actions.Add(body.Contains("true", StringComparison.OrdinalIgnoreCase) ? "SetF9:true" : "SetF9:false");
            }
            else if (action.Equals("ActionGoToIndex", StringComparison.OrdinalIgnoreCase))
            {
                string digits = new(body.Where(char.IsDigit).ToArray());
                actions.Add($"ActionGoToIndex:{digits}");
            }
            else
            {
                actions.Add(action);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status":"ok"}""", Encoding.UTF8, "application/json")
            };
        }
    }
}
