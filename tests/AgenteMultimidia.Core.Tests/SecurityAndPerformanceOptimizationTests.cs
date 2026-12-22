using System.Net;
using System.Text;
using AgenteMultimidia.Core.Alignment;
using AgenteMultimidia.Core.Audit;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Infrastructure.Persistence;
using AgenteMultimidia.Infrastructure.Projection;

namespace AgenteMultimidia.Core.Tests;

public sealed class SecurityAndPerformanceOptimizationTests
{
    [Fact]
    public async Task JsonSettingsStore_SavesAtomically_LeavesNoTempFiles_AndSetsUnix0600()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"lyricmind-settings-test-{Guid.NewGuid():N}");
        string settingsPath = Path.Combine(tempRoot, "LyricMind", "settings.json");

        try
        {
            JsonSettingsStore store = new(settingsPath);
            AppSettings expected = new()
            {
                HolyricsBaseUrl = "http://192.168.1.50:8091",
                HolyricsToken = "tok-local-test-only",
                DefaultBibleVersion = "NVI",
                StartInShadowMode = true,
                EnableAuditLogging = true,
                AuditLogRetentionDays = 45
            };

            await store.SaveAsync(expected);

            Assert.True(File.Exists(settingsPath));
            string[] leftoverTemps = Directory.GetFiles(Path.GetDirectoryName(settingsPath)!, "*.tmp");
            Assert.Empty(leftoverTemps);

            AppSettings loaded = await store.LoadAsync();
            Assert.Equal("http://192.168.1.50:8091", loaded.HolyricsBaseUrl);
            Assert.Equal("tok-local-test-only", loaded.HolyricsToken);
            Assert.Equal("NVI", loaded.DefaultBibleVersion);
            Assert.Equal(45, loaded.AuditLogRetentionDays);

            if (!OperatingSystem.IsWindows())
            {
                UnixFileMode fileMode = File.GetUnixFileMode(settingsPath);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, fileMode);

                UnixFileMode dirMode = File.GetUnixFileMode(Path.GetDirectoryName(settingsPath)!);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, dirMode);
            }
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
    public async Task JsonSettingsStore_MigratesTransparentlyFromLegacyPath_AndHandlesConcurrentSaves()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"lyricmind-legacy-test-{Guid.NewGuid():N}");
        string legacyPath = Path.Combine(tempRoot, "AgenteMultimidia", "settings.json");
        string primaryPath = Path.Combine(tempRoot, "LyricMind", "settings.json");

        try
        {
            JsonSettingsStore legacyWriter = new(legacyPath);
            await legacyWriter.SaveAsync(new AppSettings
            {
                HolyricsBaseUrl = "http://10.0.0.25:8091",
                DefaultBibleVersion = "ACF"
            });

            JsonSettingsStore store = new(primaryPath, legacyPath);
            AppSettings migrated = await store.LoadAsync();
            Assert.Equal("http://10.0.0.25:8091", migrated.HolyricsBaseUrl);
            Assert.Equal("ACF", migrated.DefaultBibleVersion);
            Assert.False(File.Exists(primaryPath));

            // Disparos concorrentes de SaveAsync + LoadAsync não devem corromper o JSON nem falhar
            Task[] tasks = Enumerable.Range(0, 12)
                .Select(async i =>
                {
                    await store.SaveAsync(new AppSettings
                    {
                        HolyricsBaseUrl = $"http://192.168.0.{10 + i}:8091",
                        AuditLogRetentionDays = 10 + i
                    });
                    AppSettings snapshot = await store.LoadAsync();
                    Assert.StartsWith("http://192.168.0.", snapshot.HolyricsBaseUrl, StringComparison.Ordinal);
                })
                .ToArray();

            await Task.WhenAll(tasks);
            Assert.True(File.Exists(primaryPath));
            Assert.True(File.Exists(legacyPath));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("http://localhost:8091", true)]
    [InlineData("http://127.0.0.1:8080", true)]
    [InlineData("http://192.168.1.50:8091", true)]
    [InlineData("http://10.10.0.15:8091", true)]
    [InlineData("http://172.16.0.10:8091", true)]
    [InlineData("http://172.31.255.250:8091", true)]
    [InlineData("http://100.84.12.9:8091", true)]      // Tailscale / ZeroTier / CGNAT
    [InlineData("http://169.254.10.20:8091", true)]    // Link-local
    [InlineData("http://[fe80::1]:8091", true)]        // IPv6 link-local
    [InlineData("http://[fd12:3456::1]:8091", true)]   // IPv6 ULA
    [InlineData("http://pc-cabine:8091", true)]        // Hostname local da cabine
    [InlineData("http://holyrics-igreja.local:8091", true)]
    [InlineData("http://projecao.lan:8091", true)]
    [InlineData("https://holyrics.minhaigreja.com.br:8443", true)]
    [InlineData("http://8.8.8.8:8091", false)]         // IP público sem TLS -> bloqueado!
    [InlineData("http://172.32.0.10:8091", false)]     // Fora da faixa privada 172.16-31 -> bloqueado!
    [InlineData("http://100.128.0.1:8091", false)]     // Fora de 100.64.0.0/10 -> bloqueado!
    [InlineData("http://holyrics.dominio-publico.com:8091", false)]
    public void HolyricsClient_IsEndpointAllowed_ProtectsTokenOnPublicInternet_WhileAllowingAllChurchLans(
        string rawUrl,
        bool expectedAllowed)
    {
        Uri uri = new(rawUrl);
        bool allowed = HolyricsClient.IsEndpointAllowed(uri, allowInsecureRemoteHttp: false, out string? reason);

        Assert.Equal(expectedAllowed, allowed);
        if (expectedAllowed)
        {
            Assert.Null(reason);
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(reason));
        }

        // Escape hatch explícito libera HTTP remoto caso algum túnel específico exija
        if (!expectedAllowed && uri.Scheme == Uri.UriSchemeHttp)
        {
            Assert.True(HolyricsClient.IsEndpointAllowed(uri, allowInsecureRemoteHttp: true, out _));
        }
    }

    [Fact]
    public async Task HolyricsClient_BlocksPublicHttpBeforeSendingTokenOverNetwork()
    {
        int networkCalls = 0;
        using HttpClient http = new(new StubHttpHandler(_ =>
        {
            Interlocked.Increment(ref networkCalls);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":\"ok\",\"data\":null}", Encoding.UTF8, "application/json")
            };
        }));

        HolyricsClient client = new(http, "http://8.8.8.8:8091", "token-super-secreto", shadowMode: true);

        HolyricsConnectionResult testRes = await client.TestConnectionDetailedAsync();
        Assert.False(testRes.Success);
        Assert.Equal(0, networkCalls);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetCurrentPresentationAsync());
        Assert.Equal(0, networkCalls);

        // Ao reconfigurar para um IP de LAN da igreja, funciona normalmente
        client.Configure("http://192.168.15.40:8091", "token-super-secreto");
        HolyricsConnectionResult lanRes = await client.TestConnectionDetailedAsync();
        Assert.True(lanRes.Success);
        Assert.Equal(1, networkCalls);
    }

    [Fact]
    public void HolyricsClient_SanitizeMessage_RedactsQueryToken_UserInfo_AndLiteralToken()
    {
        const string secret = "MeuTokenCabine#2026";
        string escaped = Uri.EscapeDataString(secret);
        string raw = $"Falha ao conectar em http://operador:senha123@192.168.1.50:8091/api/ShowVerse?token={escaped} (chave literal {secret})";

        string sanitized = HolyricsClient.SanitizeMessage(raw, secret);

        Assert.DoesNotContain(secret, sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(escaped, sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("senha123", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("operador:", sanitized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task JsonlEventAuditStore_CachesEventSummaries_InvalidatesOnAppend_AndPreventsPathTraversal()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"lyricmind-audit-cache-{Guid.NewGuid():N}");
        try
        {
            JsonlEventAuditStore store = new(tempDir);

            AuditLogEntry first = new(
                EntryId: "e001",
                TimestampUtc: DateTimeOffset.UtcNow,
                SessionSeconds: 1.5,
                EventId: "2026-12-22-culto-noite",
                EventName: "Culto de Domingo",
                SessionId: "sess01",
                CorrelationId: "corr01",
                Kind: AuditEventKind.TranscriptChunk,
                Origin: AuditEventOrigin.Automatic,
                ExecutionMode: AuditExecutionMode.Shadow,
                Outcome: AuditActionOutcome.Observed,
                Phase: "Worship",
                TranscriptDelta: "ao romper da nova aurora");
            await store.AppendAsync(first);

            IReadOnlyList<EventLogSummary> firstList = await store.ListEventsAsync();
            Assert.Single(firstList);
            Assert.Equal(1, firstList[0].EntryCount);
            Assert.Equal(1, firstList[0].SessionCount);

            // Segunda chamada lê direto do cache O(1) mantendo os mesmos dados
            IReadOnlyList<EventLogSummary> cachedList = await store.ListEventsAsync();
            Assert.Single(cachedList);
            Assert.Equal(1, cachedList[0].EntryCount);

            // Novo append altera o tamanho do arquivo -> invalida o cache automaticamente
            await store.AppendAsync(new AuditLogEntry(
                EntryId: "e002",
                TimestampUtc: DateTimeOffset.UtcNow,
                SessionSeconds: 3.0,
                EventId: "2026-12-22-culto-noite",
                EventName: "Culto de Domingo",
                SessionId: "sess02",
                CorrelationId: "corr01",
                Kind: AuditEventKind.SlideTransition,
                Origin: AuditEventOrigin.Automatic,
                ExecutionMode: AuditExecutionMode.Shadow,
                Outcome: AuditActionOutcome.SimulatedShadow,
                Phase: "Worship",
                FromSlideIndex: 0,
                ToSlideIndex: 1,
                ActionLabel: "Next"));

            IReadOnlyList<EventLogSummary> updatedList = await store.ListEventsAsync();
            Assert.Single(updatedList);
            Assert.Equal(2, updatedList[0].EntryCount);
            Assert.Equal(2, updatedList[0].SessionCount);

            // Tentativa de path traversal em EventId fica contida dentro de tempDir com permissões 0600
            await store.AppendAsync(first with { EventId = "../../escape_attempt" });
            string[] filesInDir = Directory.GetFiles(tempDir, "*.jsonl");
            Assert.Equal(2, filesInDir.Length);
            foreach (string f in filesInDir)
            {
                Assert.StartsWith(Path.GetFullPath(tempDir), Path.GetFullPath(f), StringComparison.Ordinal);
                if (!OperatingSystem.IsWindows())
                {
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(f));
                }
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void SlideTracker_FastBackwardReturn_MatchesThreeWordUniqueOpening_AndRepeatedChorus()
    {
        Song song = new(
            "s1",
            "Hino com Refrão Repetido",
            "Equipe",
            [
                new Slide(0, "Ao romper da nova aurora\nErgue-se a nossa voz em paz", "Verso 1"),
                new Slide(1, "Toda honra e gratidão\nCantaremos sem cessar", "Refrão"),
                new Slide(2, "Mesmo quando o vento sopra\nFirme está o nosso altar", "Verso 2"),
                new Slide(3, "Toda honra e gratidão\nCantaremos sem cessar", "Refrão"),
                new Slide(4, "Santo eterno redentor\nDigno de todo louvor", "Ponte")
            ]);

        SlideTracker tracker = new(song, new SlideTrackerOptions
        {
            EnableAnticipation = true,
            CooldownSeconds = 1.0
        });

        // 1) Abertura de 3 palavras com 2 palavras de conteúdo ("mesmo quando o" do Verso 2)
        // retorna imediatamente em 1 único chunk para o slide 2!
        tracker.SetCurrentIndex(4, timestampSeconds: 0.0);
        AlignmentDecision backThreeContentWords = tracker.Update(new TranscriptChunk("mesmo quando o", 5.0));
        Assert.Equal(AlignmentAction.Jump, backThreeContentWords.Action);
        Assert.Equal(2, backThreeContentWords.TargetIndex);

        // 2) Já "ao romper da" (apenas 1 palavra de conteúdo + 2 preposições curtas) segura com segurança,
        // e salta imediatamente assim que entra a 2ª palavra de conteúdo ("ao romper da nova").
        tracker.SetCurrentIndex(2, timestampSeconds: 8.0);
        tracker.ResetWindow();
        AlignmentDecision oneContentHold = tracker.Update(new TranscriptChunk("ao romper da", 12.0));
        Assert.Equal(AlignmentAction.Hold, oneContentHold.Action);
        AlignmentDecision twoContentJump = tracker.Update(new TranscriptChunk("nova", 12.5));
        Assert.Equal(AlignmentAction.Jump, twoContentJump.Action);
        Assert.Equal(0, twoContentJump.TargetIndex);

        // 3) Estando na Ponte (slide 4), cantar as primeiras palavras do Refrão repetido (presente em 1 e 3)
        // retorna em 1 único chunk para a ocorrência anterior mais próxima (slide 3), sem esperar o refrão inteiro.
        tracker.SetCurrentIndex(4, timestampSeconds: 15.0);
        tracker.ResetWindow();
        AlignmentDecision backToChorus = tracker.Update(new TranscriptChunk("toda honra e gratidao", 20.0));
        Assert.Equal(AlignmentAction.Jump, backToChorus.Action);
        Assert.Equal(3, backToChorus.TargetIndex);
    }

    [Fact]
    public void TextNormalizer_StackAllocDp_ComputesAccurateSimilarityAcrossShortAndLongInputs()
    {
        double exact = TextNormalizer.SimilarityRatio("toda honra e gratidao", "Toda honra e gratidão!");
        Assert.True(exact >= 0.99);

        double oneWordSwap = TextNormalizer.SimilarityRatio(
            "toda honra e adoracao cantaremos sem cessar",
            "toda honra e gratidao cantaremos sem cessar");
        Assert.InRange(oneWordSwap, 0.78, 0.95);

        string longA = string.Join(' ', Enumerable.Repeat("ao romper da nova aurora ergue se a nossa voz", 6));
        string longB = string.Join(' ', Enumerable.Repeat("ao romper da nova aurora ergue se a nossa luz", 6));
        double longSim = TextNormalizer.SimilarityRatio(longA, longB);
        Assert.InRange(longSim, 0.85, 0.98);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
