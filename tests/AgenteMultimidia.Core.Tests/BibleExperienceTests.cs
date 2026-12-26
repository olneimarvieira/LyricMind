using System.Net;
using System.Text;
using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Bible;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Core.Orchestration;
using AgenteMultimidia.Infrastructure.Bible;
using AgenteMultimidia.Infrastructure.Projection;

namespace AgenteMultimidia.Core.Tests;

public sealed class BibleExperienceTests
{
    private sealed class MockBibleTextProvider : IBibleTextProvider
    {
        public string Name => "Mock Verificado";
        public Func<BibleReference, CancellationToken, Task<BibleTextLookupResult>>? Handler { get; set; }
        public Func<string, int, string, CancellationToken, Task<int?>>? ChapterCountHandler { get; set; }
        public Dictionary<(string Version, string Book, int Chapter), Dictionary<int, string>> Data { get; } = [];

        public Task<BibleTextLookupResult> GetVerseTextAsync(BibleReference reference, CancellationToken cancellationToken = default)
        {
            if (Handler is not null)
            {
                return Handler(reference, cancellationToken);
            }

            string ver = (reference.Version ?? string.Empty).ToUpperInvariant();
            if (!Data.Keys.Any(k => string.Equals(k.Version, ver, StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult(new BibleTextLookupResult(
                    BibleTextLookupStatus.VersionUnavailable,
                    SourceName: Name,
                    Message: $"Texto indisponível para {ver}."));
            }

            if (!Data.TryGetValue((ver, reference.Book, reference.Chapter), out Dictionary<int, string>? verses))
            {
                return Task.FromResult(new BibleTextLookupResult(
                    BibleTextLookupStatus.OutOfChapterBounds,
                    SourceName: Name,
                    Message: $"{reference.Book} {reference.Chapter} fora dos limites."));
            }

            int max = verses.Keys.Max();
            if (reference.VerseStart < 1 || reference.VerseStart > max)
            {
                return Task.FromResult(new BibleTextLookupResult(
                    BibleTextLookupStatus.OutOfChapterBounds,
                    SourceName: Name,
                    ChapterVerseCount: max,
                    Message: $"{reference.Book} {reference.Chapter} possui {max} versículos."));
            }

            int end = Math.Min(reference.VerseEnd ?? reference.VerseStart, max);
            List<string> lines = [];
            for (int v = reference.VerseStart; v <= end; v++)
            {
                if (verses.TryGetValue(v, out string? txt))
                {
                    lines.Add(end > reference.VerseStart ? $"{v}. {txt}" : txt);
                }
            }

            return Task.FromResult(new BibleTextLookupResult(
                BibleTextLookupStatus.Found,
                Text: string.Join("\n", lines),
                SourceName: $"{Name} ({ver})",
                ChapterVerseCount: max));
        }

        public Task<int?> GetChapterVerseCountAsync(string book, int chapter, string version, CancellationToken cancellationToken = default)
        {
            if (ChapterCountHandler is not null)
            {
                return ChapterCountHandler(book, chapter, version, cancellationToken);
            }

            string ver = version.ToUpperInvariant();
            if (Data.TryGetValue((ver, book, chapter), out Dictionary<int, string>? verses) && verses.Count > 0)
            {
                return Task.FromResult<int?>(verses.Keys.Max());
            }

            return Task.FromResult<int?>(null);
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<(string Url, string Body)> Calls { get; } = [];
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? AsyncResponder { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            string url = request.RequestUri?.ToString() ?? string.Empty;
            lock (Calls)
            {
                Calls.Add((url, body));
            }

            if (AsyncResponder is not null)
            {
                return await AsyncResponder(request, cancellationToken).ConfigureAwait(false);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status":"ok"}""", Encoding.UTF8, "application/json")
            };
        }
    }

    [Fact]
    public void VoiceCommandParser_RecognizesContextualDirectives_AndRejectsCommonSermonSpeech()
    {
        // Comandos válidos
        BibleVoiceCommand? next1 = BibleVoiceCommandParser.Parse("Irmãos, vamos ler o próximo versículo");
        Assert.NotNull(next1);
        Assert.Equal(BibleNavigationDirection.Next, next1.Direction);
        Assert.Equal(1, next1.Steps);

        BibleVoiceCommand? next2 = BibleVoiceCommandParser.Parse("avança");
        Assert.NotNull(next2);
        Assert.Equal(BibleNavigationDirection.Next, next2.Direction);

        BibleVoiceCommand? next3 = BibleVoiceCommandParser.Parse("pode avançar por favor");
        Assert.NotNull(next3);
        Assert.Equal(BibleNavigationDirection.Next, next3.Direction);

        BibleVoiceCommand? prev1 = BibleVoiceCommandParser.Parse("volta um versículo pra gente reler");
        Assert.NotNull(prev1);
        Assert.Equal(BibleNavigationDirection.Previous, prev1.Direction);
        Assert.Equal(1, prev1.Steps);

        BibleVoiceCommand? prev2 = BibleVoiceCommandParser.Parse("volta dois versículos");
        Assert.NotNull(prev2);
        Assert.Equal(BibleNavigationDirection.Previous, prev2.Direction);
        Assert.Equal(2, prev2.Steps);

        BibleVoiceCommand? prev3 = BibleVoiceCommandParser.Parse("volta aí por favor");
        Assert.NotNull(prev3);
        Assert.Equal(BibleNavigationDirection.Previous, prev3.Direction);

        // Falsos positivos comuns de sermão -> TODOS devem ser ignorados!
        Assert.Null(BibleVoiceCommandParser.Parse("A igreja avança em fé todos os dias"));
        Assert.Null(BibleVoiceCommandParser.Parse("O amor ao próximo é o maior mandamento"));
        Assert.Null(BibleVoiceCommandParser.Parse("Quem volta para Deus encontra paz verdadeira"));
        Assert.Null(BibleVoiceCommandParser.Parse("O próximo passo da nossa caminhada é orar"));
        Assert.Null(BibleVoiceCommandParser.Parse("Quando o tempo passa tudo se renova"));
        Assert.Null(BibleVoiceCommandParser.Parse("Não avança ainda, vamos refletir aqui"));
        Assert.Null(BibleVoiceCommandParser.Parse("Não volta atrás na sua decisão"));
    }

    [Fact]
    public async Task ModeRouter_VoiceNavRequiresContext_ExplicitRefHasPrecedence_AppliedOnceAndRepeatsIntentionally()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        MockBibleTextProvider provider = new();
        provider.Data[("NVI", "Salmos", 117)] = new()
        {
            [1] = "Texto sintético de teste verso 1.",
            [2] = "Texto sintético de teste verso 2."
        };
        provider.Data[("NVI", "Romanos", 8)] = Enumerable.Range(1, 39).ToDictionary(v => v, v => $"Texto sintético Rm 8:{v}.");
        LiveProjectionRunner runner = new(client, bibleTextProvider: provider)
        {
            BibleNavigationCooldownSeconds = 2.5
        };
        ServiceModeRouter router = new(runner);
        router.SetManualPhase(ServicePhase.Sermon);

        // 1. Sem contexto ativo -> comando de voz ignorado, zero HTTP
        ServiceModeRouteResult noCtx = await router.ProcessTranscriptAsync("próximo versículo", "próximo versículo", 1.0, "NVI");
        Assert.Null(noCtx.BibleResult);
        Assert.Empty(handler.Calls);

        // 2. Abre Salmos 117:1 em NVI
        ServiceModeRouteResult open = await router.ProcessTranscriptAsync("Salmos 117:1", "Salmos 117:1", 5.0, "NVI");
        Assert.Equal("Salmos 117:1", open.BibleResult?.Reference?.Formatted);
        Assert.Single(handler.Calls);

        // 3. Comando "volta um versículo" no v.1 (extremo inferior) -> BoundaryReached, sem HTTP redundante
        ServiceModeRouteResult lowerBound = await router.ProcessTranscriptAsync("volta um versículo", "volta um versículo", 8.0, "NVI");
        Assert.Equal(BibleProjectionStatus.BoundaryReached, lowerBound.BibleResult?.Status);
        Assert.Equal("Salmos 117:1", runner.CurrentBibleReference?.Formatted);
        Assert.Single(handler.Calls);

        // 4. "próximo versículo" avança 117:1 -> 117:2 preservando versão NVI
        ServiceModeRouteResult stepNext = await router.ProcessTranscriptAsync("próximo versículo", "próximo versículo", 11.0, "NVI");
        Assert.Equal(BibleProjectionStatus.ProjectedLive, stepNext.BibleResult?.Status);
        Assert.Equal("Salmos 117:2", stepNext.BibleResult?.Reference?.Formatted);
        Assert.Equal("NVI", stepNext.BibleResult?.Reference?.Version);
        Assert.Equal(2, handler.Calls.Count);
        Assert.Equal("""{"references":"Salmos 117:2","version":"NVI"}""", handler.Calls[1].Body);

        // 5. Repetição/sobreposição imediata na janela (< 2.5s) -> aplicada APENAS UMA VEZ!
        ServiceModeRouteResult repeated = await router.ProcessTranscriptAsync("próximo versículo", "próximo versículo", 12.2, "NVI");
        Assert.Equal(2, handler.Calls.Count);

        // 6. Comando intencional após cooldown no último versículo (Salmos 117:2) -> BoundaryReached (não projeta 117:3!)
        ServiceModeRouteResult upperBound = await router.ProcessTranscriptAsync("próximo versículo agora", "próximo versículo agora", 16.0, "NVI");
        Assert.Equal(BibleProjectionStatus.BoundaryReached, upperBound.BibleResult?.Status);
        Assert.Equal("Salmos 117:2", runner.CurrentBibleReference?.Formatted);
        Assert.Equal(2, handler.Calls.Count);

        // 7. Referência explícita tem precedência absoluta sobre comando na mesma fala
        ServiceModeRouteResult explicitPrecedence = await router.ProcessTranscriptAsync(
            "Vamos para o próximo versículo, Romanos 8:28",
            "próximo versículo Romanos 8:28",
            20.0,
            "NVI");
        Assert.Equal("Romanos 8:28", explicitPrecedence.BibleResult?.Reference?.Formatted);
        Assert.Null(explicitPrecedence.BibleResult?.NavigationCommand);
        Assert.Equal(3, handler.Calls.Count);
        Assert.Equal("""{"references":"Romanos 8:28","version":"NVI"}""", handler.Calls[2].Body);

        // 8. Dois comandos intencionais espaçados (> cooldown): avança para 8:29 e depois 8:30
        ServiceModeRouteResult int1 = await router.ProcessTranscriptAsync("avança", "avança", 24.0, "NVI");
        Assert.Equal("Romanos 8:29", int1.BibleResult?.Reference?.Formatted);
        ServiceModeRouteResult int2 = await router.ProcessTranscriptAsync("pode avançar", "pode avançar", 28.0, "NVI");
        Assert.Equal("Romanos 8:30", int2.BibleResult?.Reference?.Formatted);
        Assert.Equal(5, handler.Calls.Count);
    }

    [Fact]
    public async Task Runner_VoiceNavigationRespectsShadowPauseManualConcurrencyAndFailureRetry()
    {
        int call = 0;
        RecordingHandler handler = new()
        {
            AsyncResponder = (_, _) =>
            {
                call++;
                // 2ª chamada (primeiro "avança" AO VIVO) falha com HTTP 500 -> deve permitir retry sem corromper CurrentBibleReference!
                if (call == 2)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    {
                        Content = new StringContent("""{"status":"error","error":"Temporary outage"}""", Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"status":"ok"}""", Encoding.UTF8, "application/json")
                });
            }
        };

        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        MockBibleTextProvider provider = new();
        provider.Data[("ARA", "Romanos", 6)] = Enumerable.Range(1, 23).ToDictionary(v => v, v => $"Texto sintético Rm 6:{v}.");
        LiveProjectionRunner runner = new(client, bibleTextProvider: provider) { BibleNavigationCooldownSeconds = 2.5 };

        // 1. Projeta Romanos 6:10 AO VIVO
        await runner.OnBibleTranscriptAsync("Romanos 6:10", 1.0, "ARA", autoProject: true);
        Assert.Equal("Romanos 6:10", runner.CurrentBibleReference?.Formatted);

        // 2. Falha HTTP ao avançar por voz -> lança erro e MANTÉM CurrentBibleReference em 6:10!
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            runner.OnBibleVoiceCommandAsync("próximo versículo", 4.0, "ARA"));
        Assert.Equal("Romanos 6:10", runner.CurrentBibleReference?.Formatted);

        // 3. Retry imediato (mesmo < 2.5s!) funciona porque a tentativa anterior falhou!
        BibleProjectionResult retry = await runner.OnBibleVoiceCommandAsync("próximo versículo", 5.0, "ARA");
        Assert.Equal(BibleProjectionStatus.ProjectedLive, retry.Status);
        Assert.Equal("Romanos 6:11", runner.CurrentBibleReference?.Formatted);

        // 4. Pausa (Kill-Switch) bloqueia comando de voz sem HTTP e sem mover referência
        runner.Pause();
        BibleProjectionResult paused = await runner.OnBibleVoiceCommandAsync("avança", 10.0, "ARA");
        Assert.Equal(BibleProjectionStatus.DetectedPaused, paused.Status);
        Assert.Equal("Romanos 6:11", runner.CurrentBibleReference?.Formatted);
        Assert.Equal(3, handler.Calls.Count(c => c.Url.Contains("ShowVerse", StringComparison.Ordinal)));

        // 5. Retoma em SHADOW MODE -> simula sem enviar HTTP
        runner.Resume();
        client.ShadowMode = true;
        BibleProjectionResult shadow = await runner.OnBibleVoiceCommandAsync("volta um versículo", 15.0, "ARA");
        Assert.Equal(BibleProjectionStatus.SimulatedShadow, shadow.Status);
        Assert.Equal("Romanos 6:10", runner.CurrentBibleReference?.Formatted);
        Assert.Equal(3, handler.Calls.Count(c => c.Url.Contains("ShowVerse", StringComparison.Ordinal)));

        // 6. Controle manual StepBibleVerseAsync atualiza CurrentBibleReference em SHADOW sem HTTP
        BibleProjectionResult manualStep = await runner.StepBibleVerseAsync(1, "ARA", timestampSeconds: 18.0);
        Assert.Equal(BibleProjectionStatus.SimulatedShadow, manualStep.Status);
        Assert.Equal("Romanos 6:11", runner.CurrentBibleReference?.Formatted);
        Assert.Equal(3, handler.Calls.Count(c => c.Url.Contains("ShowVerse", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task PreviewService_DiscardsStaleAsyncResponseOnVersionOrRefSwitch_EnforcesExactVersionAndChapterBounds()
    {
        TaskCompletionSource<BibleTextLookupResult> slowAraGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        MockBibleTextProvider provider = new();
        provider.Data[("NVI", "Salmos", 117)] = new()
        {
            [1] = "Texto sintético NVI 117:1.",
            [2] = "Texto sintético NVI 117:2."
        };

        provider.Handler = async (reference, ct) =>
        {
            if (reference.Version == "ARA")
            {
                // Simula resposta lenta que chega depois de o usuário já ter trocado para NVI
                return await slowAraGate.Task.ConfigureAwait(false);
            }

            provider.Handler = null;
            BibleTextLookupResult res = await provider.GetVerseTextAsync(reference, ct).ConfigureAwait(false);
            return res;
        };

        using BiblePreviewService preview = new(provider);

        // Inicia carga lenta de ARA
        Task<BiblePreviewSnapshot> staleTask = preview.LoadPreviewAsync(new BibleReference("Salmos", 117, 1, null, "ARA"));

        // Antes de ARA responder, usuário troca versão para NVI -> resposta atualizada deve prevalecer!
        BiblePreviewSnapshot latest = await preview.LoadPreviewAsync(new BibleReference("Salmos", 117, 1, null, "NVI"));
        Assert.False(latest.IsStale);
        Assert.Equal(BiblePreviewSlotStatus.Available, latest.Current.Status);
        Assert.Equal("Texto sintético NVI 117:1.", latest.Current.BodyText);
        Assert.Equal(BiblePreviewSlotStatus.Available, latest.Next.Status);
        Assert.Equal("Texto sintético NVI 117:2.", latest.Next.BodyText);

        // Agora a resposta atrasada de ARA completa -> marcada como IsStale=true para nunca sobrescrever NVI!
        slowAraGate.SetResult(new BibleTextLookupResult(BibleTextLookupStatus.Found, "Texto antigo ARA", "SlowMock", 2));
        BiblePreviewSnapshot stale = await staleTask;
        Assert.True(stale.IsStale);

        // Limite de capítulo (Salmos 117:2 -> último versículo -> Next é EndOfChapter, não fabrica 117:3!)
        BiblePreviewSnapshot lastVerse = await preview.LoadPreviewAsync(new BibleReference("Salmos", 117, 2, null, "NVI"));
        Assert.Equal(BiblePreviewSlotStatus.Available, lastVerse.Current.Status);
        Assert.Equal(BiblePreviewSlotStatus.EndOfChapter, lastVerse.Next.Status);
        Assert.Null(lastVerse.Next.Reference);

        // Versão sem base disponível (ACF) -> retorna Unavailable claro, NUNCA substitui pelo texto de NVI nem fabrica 117:2!
        BiblePreviewSnapshot missingVersion = await preview.LoadPreviewAsync(new BibleReference("Salmos", 117, 1, null, "ACF"));
        Assert.Equal(BiblePreviewSlotStatus.Unavailable, missingVersion.Current.Status);
        Assert.DoesNotContain("Texto sintético NVI", missingVersion.Current.BodyText, StringComparison.Ordinal);
        Assert.Equal(BiblePreviewSlotStatus.Unavailable, missingVersion.Next.Status);
        Assert.Null(missingVersion.Next.Reference);

        // Falha/exceção no provedor -> retorna Error limpo sem derrubar a UI
        provider.Handler = (_, _) => throw new IOException("Falha simulada de disco");
        BiblePreviewSnapshot errSnap = await preview.LoadPreviewAsync(new BibleReference("Salmos", 117, 1, null, "NVI"));
        Assert.Equal(BiblePreviewSlotStatus.Error, errSnap.Current.Status);
        Assert.Contains("Falha simulada", errSnap.Current.BodyText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocalJsonBibleTextProvider_ReadsExactVersionOnly_RejectsVersionMismatchAndHandlesMissingCatalog()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"lyricmind_bible_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Arquivo válido com texto puramente sintético de teste
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "ARA.json"),
                """
                {
                  "version": "ARA",
                  "books": {
                    "Romanos": {
                      "6": {
                        "10": "Texto fictício de teste v10.",
                        "11": "Texto fictício de teste v11."
                      }
                    }
                  }
                }
                """,
                Encoding.UTF8);

            // Arquivo com versão declarada divergente (diz ARA dentro de NVI.json) -> deve recusar!
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "NVI.json"),
                """{"version":"ARA","books":{"Romanos":{"6":{"10":"Errado"}}}}""",
                Encoding.UTF8);

            LocalJsonBibleTextProvider provider = new([tempDir]);

            // Versão exata ARA: encontra versículo e intervalo
            BibleTextLookupResult single = await provider.GetVerseTextAsync(new BibleReference("Romanos", 6, 10, null, "ARA"));
            Assert.Equal(BibleTextLookupStatus.Found, single.Status);
            Assert.Equal("Texto fictício de teste v10.", single.Text);
            Assert.Equal(11, single.ChapterVerseCount);

            BibleTextLookupResult range = await provider.GetVerseTextAsync(new BibleReference("Romanos", 6, 10, 11, "ARA"));
            Assert.Equal(BibleTextLookupStatus.Found, range.Status);
            Assert.Contains("10. Texto fictício de teste v10.", range.Text, StringComparison.Ordinal);
            Assert.Contains("11. Texto fictício de teste v11.", range.Text, StringComparison.Ordinal);

            // Versão divergente no arquivo NVI.json -> retorna Error (não mistura versões!)
            BibleTextLookupResult mismatch = await provider.GetVerseTextAsync(new BibleReference("Romanos", 6, 10, null, "NVI"));
            Assert.Equal(BibleTextLookupStatus.Error, mismatch.Status);

            // Versão ausente ACF -> retorna VersionUnavailable claro
            BibleTextLookupResult unavailable = await provider.GetVerseTextAsync(new BibleReference("Romanos", 6, 10, null, "ACF"));
            Assert.Equal(BibleTextLookupStatus.VersionUnavailable, unavailable.Status);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ModeRouter_WorshipIgnoresBibleVoiceNav_SupportsPrimedBookToSermon_AndSerializesConcurrentNav()
    {
        TaskCompletionSource<HttpResponseMessage> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int showCount = 0;
        RecordingHandler handler = new()
        {
            AsyncResponder = (_, _) =>
            {
                int current = Interlocked.Increment(ref showCount);
                if (current == 2)
                {
                    return gate.Task;
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"status":"ok"}""", Encoding.UTF8, "application/json")
                });
            }
        };

        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        MockBibleTextProvider provider = new();
        provider.Data[("ARA", "Romanos", 8)] = Enumerable.Range(1, 39).ToDictionary(v => v, v => $"Texto sintético Rm 8:{v}.");
        LiveProjectionRunner runner = new(client, bibleTextProvider: provider) { BibleNavigationCooldownSeconds = 2.5 };
        ServiceModeRouter router = new(runner);

        // 1. Em Louvor, "avança" / "volta" NÃO deve alternar para Palavra nem enviar ShowVerse
        ServiceModeRouteResult inWorship = await router.ProcessTranscriptAsync("avança", "avança", 1.0, "ARA");
        Assert.Equal(ServicePhase.Worship, inWorship.TargetPhase);
        Assert.False(inWorship.ModeChanged);
        Assert.Empty(handler.Calls);

        // 2. Abertura de livro em 2 etapas a partir de Louvor ("abra no livro de Romanos" -> "capítulo oito versículo vinte e oito")
        ServiceModeRouteResult bookOnly = await router.ProcessTranscriptAsync(
            "Irmãos, vamos abrir no livro de Romanos",
            "vamos abrir no livro de Romanos",
            5.0,
            "ARA");
        Assert.Equal(ServicePhase.Worship, bookOnly.TargetPhase);
        Assert.False(bookOnly.ModeChanged);
        Assert.Empty(handler.Calls);

        ServiceModeRouteResult completed = await router.ProcessTranscriptAsync(
            "capítulo oito versículo vinte e oito",
            "capítulo oito versículo vinte e oito",
            8.0,
            "ARA");
        Assert.Equal(ServicePhase.Sermon, completed.TargetPhase);
        Assert.True(completed.ModeChanged);
        Assert.Equal("Romanos 8:28", completed.BibleResult?.Reference?.Formatted);
        Assert.Single(handler.Calls);

        // 3. Concorrência: dois "próximo versículo" simultâneos serializam sob _bibleGate e aplicam APENAS UMA VEZ
        Task<BibleProjectionResult> nav1 = runner.OnBibleVoiceCommandAsync("próximo versículo", 12.0, "ARA");
        Task<BibleProjectionResult> nav2 = runner.OnBibleVoiceCommandAsync("próximo versículo", 12.3, "ARA");

        gate.SetResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"status":"ok"}""", Encoding.UTF8, "application/json")
        });

        BibleProjectionResult r1 = await nav1;
        BibleProjectionResult r2 = await nav2;
        Assert.Equal(BibleProjectionStatus.ProjectedLive, r1.Status);
        Assert.Equal("Romanos 8:29", r1.Reference?.Formatted);
        Assert.Equal(BibleProjectionStatus.DuplicateSuppressed, r2.Status);
        Assert.Equal("Romanos 8:29", runner.CurrentBibleReference?.Formatted);
        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public void VoiceCommandParser_RejectsNegatedNarrativeAndPartialCommands_AndHandlesDualOrdersCleanly()
    {
        // Frases narrativas e negadas que NÃO devem navegar
        Assert.Null(BibleVoiceCommandParser.Parse("Não há próximo versículo"));
        Assert.Null(BibleVoiceCommandParser.Parse("Não tem versículo anterior"));
        Assert.Null(BibleVoiceCommandParser.Parse("Sem próximo versículo neste capítulo"));
        Assert.Null(BibleVoiceCommandParser.Parse("Vamos falar sobre o próximo versículo"));
        Assert.Null(BibleVoiceCommandParser.Parse("O próximo versículo fala de amor e perdão"));
        Assert.Null(BibleVoiceCommandParser.Parse("Antes do próximo versículo quero explicar o contexto"));
        Assert.Null(BibleVoiceCommandParser.Parse("No versículo anterior Paulo disse isso"));
        Assert.Null(BibleVoiceCommandParser.Parse("Como vimos no versículo anterior"));

        // Trechos parciais narrativos ("vamos passar" -> "vamos passar por dificuldades")
        Assert.Null(BibleVoiceCommandParser.Parse("vamos passar"));
        Assert.Null(BibleVoiceCommandParser.Parse("vamos passar por dificuldades"));
        Assert.Null(BibleVoiceCommandParser.Parse("vamos voltar"));
        Assert.Null(BibleVoiceCommandParser.Parse("vai passar"));
        Assert.Null(BibleVoiceCommandParser.Parse("a igreja avança"));

        // Duas ordens contraditórias na mesma fala sem autocorreção -> ambíguo -> rejeitado!
        Assert.Null(BibleVoiceCommandParser.Parse("avança e depois volta"));
        Assert.Null(BibleVoiceCommandParser.Parse("volta um versículo e vai para o próximo versículo"));

        // Autocorreção explícita na mesma fala -> honra a 2ª ordem!
        BibleVoiceCommand? selfCorrNext = BibleVoiceCommandParser.Parse("volta um versículo, não, próximo versículo");
        Assert.NotNull(selfCorrNext);
        Assert.Equal(BibleNavigationDirection.Next, selfCorrNext.Direction);
        Assert.Equal(1, selfCorrNext.Steps);

        BibleVoiceCommand? selfCorrPrev = BibleVoiceCommandParser.Parse("avança um versículo, quer dizer, volta um versículo");
        Assert.NotNull(selfCorrPrev);
        Assert.Equal(BibleNavigationDirection.Previous, selfCorrPrev.Direction);
        Assert.Equal(1, selfCorrPrev.Steps);

        // Mesma direção reforçada num único fôlego -> aplica conservadoramente UMA única vez (+1)
        BibleVoiceCommand? emphatic = BibleVoiceCommandParser.Parse("avança, avança");
        Assert.NotNull(emphatic);
        Assert.Equal(BibleNavigationDirection.Next, emphatic.Direction);
        Assert.Equal(1, emphatic.Steps);

        // Pedidos claros do pastor continuam funcionando
        Assert.Equal(BibleNavigationDirection.Next, BibleVoiceCommandParser.Parse("próximo versículo")?.Direction);
        Assert.Equal(BibleNavigationDirection.Next, BibleVoiceCommandParser.Parse("próximo versículo por favor")?.Direction);
        Assert.Equal(BibleNavigationDirection.Next, BibleVoiceCommandParser.Parse("vamos ler o próximo versículo")?.Direction);
        Assert.Equal(BibleNavigationDirection.Next, BibleVoiceCommandParser.Parse("pode passar")?.Direction);
        Assert.Equal(BibleNavigationDirection.Previous, BibleVoiceCommandParser.Parse("pode voltar")?.Direction);
        Assert.Equal(BibleNavigationDirection.Previous, BibleVoiceCommandParser.Parse("volta para o versículo anterior")?.Direction);
    }

    [Fact]
    public async Task ModeRouter_BlocksSplitNegatedNarrativePartialOverlaps_AndAllowsIntentionalIdenticalRepeatAfterPause()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);
        MockBibleTextProvider provider = new();
        provider.Data[("ARA", "Romanos", 8)] = Enumerable.Range(1, 39).ToDictionary(v => v, v => $"Texto sintético Rm 8:{v}.");
        LiveProjectionRunner runner = new(client, bibleTextProvider: provider) { BibleNavigationCooldownSeconds = 2.5 };
        ServiceModeRouter router = new(runner);
        router.SetManualPhase(ServicePhase.Sermon);

        // Abre Romanos 8:28
        await router.ProcessTranscriptAsync("Romanos 8:28", "Romanos 8:28", 1.0, "ARA");
        Assert.Equal("Romanos 8:28", runner.CurrentBibleReference?.Formatted);
        Assert.Single(handler.Calls);

        // 1. "não há próximo versículo" dividido em 2 ticks sobrepostos -> NÃO pode navegar!
        await router.ProcessTranscriptAsync("não há", "não há", 4.0, "ARA");
        await router.ProcessTranscriptAsync("não há próximo versículo", "próximo versículo", 5.1, "ARA");
        Assert.Equal("Romanos 8:28", runner.CurrentBibleReference?.Formatted);
        Assert.Single(handler.Calls);

        // 2. "vamos falar sobre o próximo versículo" dividido em 2 ticks -> NÃO pode navegar!
        await router.ProcessTranscriptAsync("vamos falar sobre o", "vamos falar sobre o", 7.0, "ARA");
        await router.ProcessTranscriptAsync("vamos falar sobre o próximo versículo", "próximo versículo", 8.1, "ARA");
        Assert.Equal("Romanos 8:28", runner.CurrentBibleReference?.Formatted);
        Assert.Single(handler.Calls);

        // 3. Trecho parcial "vamos passar" virando "vamos passar por dificuldades" -> NÃO pode navegar!
        await router.ProcessTranscriptAsync("vamos passar", "vamos passar", 10.0, "ARA");
        await router.ProcessTranscriptAsync("vamos passar por dificuldades", "por dificuldades", 11.1, "ARA");
        Assert.Equal("Romanos 8:28", runner.CurrentBibleReference?.Formatted);
        Assert.Single(handler.Calls);

        // 4. "a igreja avança" dividido em 2 ticks -> NÃO pode navegar!
        await router.ProcessTranscriptAsync("a igreja", "a igreja", 13.0, "ARA");
        await router.ProcessTranscriptAsync("a igreja avança", "avança", 14.1, "ARA");
        Assert.Equal("Romanos 8:28", runner.CurrentBibleReference?.Formatted);
        Assert.Single(handler.Calls);

        // 5. Pedido real após fim de frase pontuada -> avança 8:28 -> 8:29!
        ServiceModeRouteResult firstOrder = await router.ProcessTranscriptAsync(
            "Deus é fiel em todo tempo. Próximo versículo.",
            "Próximo versículo.",
            17.0,
            "ARA");
        Assert.Equal(BibleProjectionStatus.ProjectedLive, firstOrder.BibleResult?.Status);
        Assert.Equal("Romanos 8:29", runner.CurrentBibleReference?.Formatted);
        Assert.Equal(2, handler.Calls.Count);

        // 6. Sobreposição imediata (< 2.5s) -> suprimida (aplicada uma vez)
        await router.ProcessTranscriptAsync("Próximo versículo.", "Próximo versículo.", 18.1, "ARA");
        Assert.Equal("Romanos 8:29", runner.CurrentBibleReference?.Formatted);
        Assert.Equal(2, handler.Calls.Count);

        // 7. Nova ordem idêntica INTENCIONAL após silêncio/pausa (>= 2.5s, com `deltaText` novo após limpeza de prevText) -> avança 8:29 -> 8:30!
        ServiceModeRouteResult secondIdentical = await router.ProcessTranscriptAsync(
            "Próximo versículo.",
            "Próximo versículo.",
            22.0,
            "ARA");
        Assert.Equal(BibleProjectionStatus.ProjectedLive, secondIdentical.BibleResult?.Status);
        Assert.Equal("Romanos 8:30", runner.CurrentBibleReference?.Formatted);
        Assert.Equal(3, handler.Calls.Count);
    }

    [Fact]
    public async Task Runner_BlocksForwardStepWithoutInventingVerseWhenChapterCountUnknownOrFails_AndAllowsKnownBoundsAndBackward()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);

        // Cenário A: sem provedor bíblico (contagem ausente) em Salmos 117:2 (último versículo real do capítulo)
        LiveProjectionRunner runnerWithoutProvider = new(client, bibleTextProvider: null);
        await runnerWithoutProvider.OnBibleTranscriptAsync("Salmos 117:2", 1.0, "ARA", autoProject: true);
        Assert.Equal("Salmos 117:2", runnerWithoutProvider.CurrentBibleReference?.Formatted);
        Assert.Single(handler.Calls);

        // Voz ("próximo versículo") e botão manual (+1) NÃO podem fabricar Salmos 117:3 nem enviar ShowVerse!
        BibleProjectionResult voiceUnknown = await runnerWithoutProvider.OnBibleVoiceCommandAsync("próximo versículo", 4.0, "ARA");
        Assert.Equal(BibleProjectionStatus.ChapterLimitUnknown, voiceUnknown.Status);
        Assert.Equal("Salmos 117:2", runnerWithoutProvider.CurrentBibleReference?.Formatted);
        Assert.Single(handler.Calls);

        BibleProjectionResult manualUnknown = await runnerWithoutProvider.StepBibleVerseAsync(1, "ARA", timestampSeconds: 5.0);
        Assert.Equal(BibleProjectionStatus.ChapterLimitUnknown, manualUnknown.Status);
        Assert.Equal("Salmos 117:2", runnerWithoutProvider.CurrentBibleReference?.Formatted);
        Assert.Single(handler.Calls);

        // Retrocesso (-1) conhece limite inferior invariante (v.1) -> funciona normalmente sem risco de inventar versículo!
        BibleProjectionResult manualBack = await runnerWithoutProvider.StepBibleVerseAsync(-1, "ARA", timestampSeconds: 6.0);
        Assert.Equal(BibleProjectionStatus.ProjectedLive, manualBack.Status);
        Assert.Equal("Salmos 117:1", runnerWithoutProvider.CurrentBibleReference?.Formatted);
        Assert.Equal(2, handler.Calls.Count);

        // Cenário B: provedor falha temporariamente ao consultar contagem -> bloqueia com ChapterLimitUnknown sem suprimir retry;
        // ao recuperar com contagem conhecida (2 versículos), avança 1 -> 2 e trava no último verso conhecido com BoundaryReached!
        bool failProvider = true;
        MockBibleTextProvider flakyProvider = new()
        {
            ChapterCountHandler = (book, ch, ver, _) =>
            {
                if (failProvider)
                {
                    throw new IOException("Erro simulado ao ler catálogo");
                }

                return Task.FromResult<int?>(book == "Salmos" && ch == 117 && ver == "ARA" ? 2 : null);
            }
        };

        LiveProjectionRunner runnerWithFlaky = new(client, bibleTextProvider: flakyProvider);
        await runnerWithFlaky.OnBibleTranscriptAsync("Salmos 117:1", 10.0, "ARA", autoProject: true);
        int callsAfterOpen = handler.Calls.Count;

        // Falha no provedor bloqueia voz e botão sem alterar CurrentBibleReference e sem enviar ShowVerse
        BibleProjectionResult voiceFail = await runnerWithFlaky.OnBibleVoiceCommandAsync("avança", 12.0, "ARA");
        Assert.Equal(BibleProjectionStatus.ChapterLimitUnknown, voiceFail.Status);
        Assert.Contains("falha", voiceFail.Note ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Salmos 117:1", runnerWithFlaky.CurrentBibleReference?.Formatted);
        Assert.Equal(callsAfterOpen, handler.Calls.Count);

        BibleProjectionResult manualFail = await runnerWithFlaky.StepBibleVerseAsync(1, "ARA", timestampSeconds: 12.5);
        Assert.Equal(BibleProjectionStatus.ChapterLimitUnknown, manualFail.Status);
        Assert.Equal("Salmos 117:1", runnerWithFlaky.CurrentBibleReference?.Formatted);
        Assert.Equal(callsAfterOpen, handler.Calls.Count);

        // Recuperação imediata (< 2.5s): como a falha não gravou cooldown, o retry avança 117:1 -> 117:2!
        failProvider = false;
        BibleProjectionResult recovered = await runnerWithFlaky.OnBibleVoiceCommandAsync("avança", 13.0, "ARA");
        Assert.Equal(BibleProjectionStatus.ProjectedLive, recovered.Status);
        Assert.Equal("Salmos 117:2", runnerWithFlaky.CurrentBibleReference?.Formatted);
        Assert.Equal(callsAfterOpen + 1, handler.Calls.Count);

        // Último verso conhecido (Salmos 117:2): tanto voz quanto botão retornam BoundaryReached sem enviar 117:3!
        BibleProjectionResult voiceAtEnd = await runnerWithFlaky.OnBibleVoiceCommandAsync("próximo versículo", 17.0, "ARA");
        Assert.Equal(BibleProjectionStatus.BoundaryReached, voiceAtEnd.Status);
        Assert.Equal("Salmos 117:2", runnerWithFlaky.CurrentBibleReference?.Formatted);

        BibleProjectionResult manualAtEnd = await runnerWithFlaky.StepBibleVerseAsync(1, "ARA", timestampSeconds: 18.0);
        Assert.Equal(BibleProjectionStatus.BoundaryReached, manualAtEnd.Status);
        Assert.Equal("Salmos 117:2", runnerWithFlaky.CurrentBibleReference?.Formatted);
        Assert.Equal(callsAfterOpen + 1, handler.Calls.Count);

        // Versão sem contagem (NVI ausente no mock): bloqueia com ChapterLimitUnknown sem inventar 117:3
        BibleProjectionResult missingVerCount = await runnerWithFlaky.StepBibleVerseAsync(1, "NVI", timestampSeconds: 19.0);
        Assert.Equal(BibleProjectionStatus.ChapterLimitUnknown, missingVerCount.Status);
        Assert.Equal(callsAfterOpen + 1, handler.Calls.Count);
    }

    [Fact]
    public async Task ConsultationProvider_LoadsVerifiedBibliaLivreSeparatelyWithoutClaimingProjectedVersionMatch()
    {
        LocalJsonBibleTextProvider faithfulProvider = new([Path.Combine(Path.GetTempPath(), $"empty_bible_dir_{Guid.NewGuid():N}")]);
        LocalConsultationBibleProvider consultationProvider = new();

        // 1. Verifica metadados de procedência e licença CC BY 3.0 BR do arquivo incorporado
        BibleConsultationMetadata? meta = consultationProvider.Metadata;
        Assert.NotNull(meta);
        Assert.Contains("Bíblia Livre", meta.TranslationName, StringComparison.Ordinal);
        Assert.Contains("CC BY 3.0 BR", meta.License, StringComparison.Ordinal);
        Assert.Contains("Diego Santos", meta.Attribution, StringComparison.Ordinal);
        Assert.Contains("ebible.org", meta.SourceUrl, StringComparison.OrdinalIgnoreCase);

        // 2. Consulta direta em livros extremos e conhecidos (AT e NT)
        BibleConsultationResult gen1 = await consultationProvider.GetConsultationTextAsync(new BibleReference("Gênesis", 1, 1, null, "ARA"));
        Assert.Equal(BibleTextLookupStatus.Found, gen1.Status);
        Assert.Contains("No princípio criou Deus", gen1.Text ?? string.Empty, StringComparison.Ordinal);

        BibleConsultationResult jn316 = await consultationProvider.GetConsultationTextAsync(new BibleReference("João", 3, 16, null, "NVI"));
        Assert.Equal(BibleTextLookupStatus.Found, jn316.Status);
        Assert.Contains("Deus amou o mundo", jn316.Text ?? string.Empty, StringComparison.Ordinal);

        BibleConsultationResult revEnd = await consultationProvider.GetConsultationTextAsync(new BibleReference("Apocalipse", 22, 21, null, "ACF"));
        Assert.Equal(BibleTextLookupStatus.Found, revEnd.Status);
        Assert.Equal(21, revEnd.ConsultationChapterVerseCount);

        // 3. Integração no BiblePreviewService:
        //    - Preview fiel da projeção (ARA) PERMANECE explicitamente Unavailable (Next.Reference == null, ChapterVerseCount == null)
        //    - Texto de consulta aparece separado com aviso explícito de divergência para ARA e NVI
        using BiblePreviewService preview = new(faithfulProvider, consultationProvider);

        BiblePreviewSnapshot withConsult = await preview.LoadPreviewAsync(
            new BibleReference("Romanos", 8, 28, null, "ARA"),
            includeConsultationText: true);
        Assert.False(withConsult.IsStale);
        Assert.Equal(BiblePreviewSlotStatus.Unavailable, withConsult.Current.Status);
        Assert.Equal(BiblePreviewSlotStatus.Unavailable, withConsult.Next.Status);
        Assert.Null(withConsult.Next.Reference);
        Assert.Null(withConsult.ChapterVerseCount);

        Assert.NotNull(withConsult.Consultation);
        Assert.Equal(BiblePreviewSlotStatus.Available, withConsult.Consultation.Status);
        Assert.Contains("Bíblia Livre", withConsult.Consultation.Disclaimer, StringComparison.Ordinal);
        Assert.Contains("CC BY 3.0 BR", withConsult.Consultation.Disclaimer, StringComparison.Ordinal);
        Assert.Contains("pode divergir da versão projetada (ARA)", withConsult.Consultation.Disclaimer, StringComparison.Ordinal);
        Assert.Contains("contribuem para o bem", withConsult.Consultation.CurrentText ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("Romanos 8:29", withConsult.Consultation.NextHeader ?? string.Empty, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(withConsult.Consultation.NextText));

        // 4. Fim de capítulo na base de consulta (Salmos 117:2) -> respeita fim de capítulo sem inventar 117:3
        BiblePreviewSnapshot endConsult = await preview.LoadPreviewAsync(
            new BibleReference("Salmos", 117, 2, null, "NVI"),
            includeConsultationText: true);
        Assert.Equal(BiblePreviewSlotStatus.Unavailable, endConsult.Current.Status);
        Assert.NotNull(endConsult.Consultation);
        Assert.True(endConsult.Consultation.IsEndOfChapterInConsultation);
        Assert.Contains("Fim de Salmos 117", endConsult.Consultation.NextHeader ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("pode divergir da versão projetada (NVI)", endConsult.Consultation.Disclaimer, StringComparison.Ordinal);

        // 5. Desligando a opção de consulta -> Consultation vem null e preview fiel segue Unavailable
        BiblePreviewSnapshot withoutConsult = await preview.LoadPreviewAsync(
            new BibleReference("Romanos", 8, 28, null, "ARA"),
            includeConsultationText: false);
        Assert.Equal(BiblePreviewSlotStatus.Unavailable, withoutConsult.Current.Status);
        Assert.Null(withoutConsult.Consultation);
    }

    [Fact]
    public async Task Runner_NextVerseUsesConsultationChapterCountFallback_ForRomans2_28_AndStopsAtRealChapterEnd()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        HolyricsClient client = new(http, "http://127.0.0.1:8091", "tok", shadowMode: false);

        // Sem catálogo JSON exato para ARA, mas com a base embutida de consulta (Bíblia Livre)
        LocalJsonBibleTextProvider emptyExactProvider = new([Path.Combine(Path.GetTempPath(), $"no-bibles-{Guid.NewGuid():N}")]);
        LocalConsultationBibleProvider consultationProvider = new();
        LiveProjectionRunner runner = new(
            client,
            bibleTextProvider: emptyExactProvider,
            bibleReadingFallbackProvider: consultationProvider);

        // Abre Romanos 2:28 em ARA (Romanos 2 possui 29 versículos)
        BibleProjectionResult open = await runner.OnBibleTranscriptAsync("Romanos 2:28", 1.0, "ARA", autoProject: true);
        Assert.Equal(BibleProjectionStatus.ProjectedLive, open.Status);
        Assert.Equal("Romanos 2:28", runner.CurrentBibleReference?.Formatted);
        Assert.Equal("ARA", runner.CurrentBibleReference?.Version);

        // "próximo versículo" avança para Romanos 2:29 mantendo versão ARA!
        BibleProjectionResult next = await runner.OnBibleVoiceCommandAsync("próximo versículo", 5.0, "ARA");
        Assert.Equal(BibleProjectionStatus.ProjectedLive, next.Status);
        Assert.Equal("Romanos 2:29", runner.CurrentBibleReference?.Formatted);
        Assert.Equal("ARA", runner.CurrentBibleReference?.Version);

        // Novo "próximo versículo" no último versículo real (2:29) trava em BoundaryReached sem inventar 2:30!
        BibleProjectionResult atEnd = await runner.OnBibleVoiceCommandAsync("próximo versículo", 9.0, "ARA");
        Assert.Equal(BibleProjectionStatus.BoundaryReached, atEnd.Status);
        Assert.Equal("Romanos 2:29", runner.CurrentBibleReference?.Formatted);

        // "volta para o versículo anterior" recua para Romanos 2:28 normalmente
        BibleProjectionResult back = await runner.OnBibleVoiceCommandAsync("volta para o versículo anterior", 13.0, "ARA");
        Assert.Equal(BibleProjectionStatus.ProjectedLive, back.Status);
        Assert.Equal("Romanos 2:28", runner.CurrentBibleReference?.Formatted);
    }
}
