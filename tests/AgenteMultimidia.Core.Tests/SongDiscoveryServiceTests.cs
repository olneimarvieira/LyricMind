using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Discovery;
using AgenteMultimidia.Core.Models;
using Xunit;

namespace AgenteMultimidia.Core.Tests;

public sealed class SongDiscoveryServiceTests
{
    private const string AuroraEvidence = "mesmo quando o vento sopra firme está o nosso altar";

    private static readonly Song Aurora = new("10", "Nova Aurora", "", [
        new Slide(0, "Ao romper da nova aurora\nErgue-se a nossa voz em paz"),
        new Slide(1, "Mesmo quando o vento sopra\nFirme está o nosso altar"),
        new Slide(2, "Toda honra e gratidão\nCantaremos sem cessar")]);

    private static readonly Song River = new("20", "Rio de Alegria", "", [
        new Slide(0, "Corre um rio de alegria\nDescendo pelas montanhas"),
        new Slide(1, "Crianças dançam na praça\nCelebrando a colheita")]);

    [Fact]
    public async Task Identify_FindsSongAndCurrentSlide_WhenAnotherSongIsLoaded()
    {
        SongDiscoveryService service = new(new FakeLibrary(Aurora, River));

        SongDiscoveryResult result = await service.IdentifyAsync(AuroraEvidence, River);

        Assert.Equal(SongDiscoveryStatus.Found, result.Status);
        Assert.Equal("10", result.Match!.Song.Id);
        Assert.Equal(1, result.Match.MatchedSlideIndex);
    }

    [Fact]
    public async Task Identify_DoesNotSearch_WhenLoadedSongIsBeingSung()
    {
        FakeLibrary library = new(Aurora, River);

        SongDiscoveryResult result = await new SongDiscoveryService(library).IdentifyAsync(AuroraEvidence, Aurora);

        Assert.Equal(SongDiscoveryStatus.AlreadyLoaded, result.Status);
        Assert.Equal(0, library.SearchCount);
    }

    [Fact]
    public async Task Identify_AsksForConfirmation_WhenEvidenceIsShort()
    {
        SongDiscoveryService service = new(new FakeLibrary(Aurora));

        Assert.Equal(SongDiscoveryStatus.NeedsConfirmation, (await service.IdentifyAsync("toda honra e gratidão cantaremos sem", null)).Status);
        Assert.Equal(SongDiscoveryStatus.Found, (await service.IdentifyAsync("e gratidão cantaremos sem cessar toda", null)).Status);
    }

    [Fact]
    public async Task Identify_LeavesChoiceToOperator_WhenDifferentSongsShareTheLyrics()
    {
        Song other = new("30", "Altar Firme", "", Aurora.Items);

        SongDiscoveryResult result = await new SongDiscoveryService(new FakeLibrary(Aurora, other)).IdentifyAsync(AuroraEvidence, null);

        Assert.Equal(SongDiscoveryStatus.Ambiguous, result.Status);
        Assert.Equal(2, result.Alternatives!.Count);
    }

    [Fact]
    public async Task Identify_RejectsSearchHit_WhenLyricsDoNotMatch()
    {
        FakeLibrary library = new(River) { ReturnEverything = true };

        SongDiscoveryResult result = await new SongDiscoveryService(library).IdentifyAsync(AuroraEvidence, null);

        Assert.Equal(SongDiscoveryStatus.NotFound, result.Status);
    }

    [Fact]
    public async Task Identify_AddsUpDistortedSnippets_EvenWithABadOneBetween()
    {
        SongDiscoveryService service = new(new FakeLibrary(Aurora, River));

        SongDiscoveryResult first = await service.IdentifyAsync("mesmo quando o vento chora firme casa nosso tempo", null);
        SongDiscoveryResult noise = await service.IdentifyAsync("palavras que ninguém cadastrou em lugar algum", null);
        SongDiscoveryResult last = await service.IdentifyAsync("toda honra e gratidão contaremos sim cessa", null);

        Assert.Equal(SongDiscoveryStatus.NeedsConfirmation, first.Status);
        Assert.Equal(SongDiscoveryStatus.NotFound, noise.Status);
        Assert.NotEmpty(noise.Queries);
        Assert.NotEmpty(noise.Reason);
        Assert.Equal(SongDiscoveryStatus.Found, last.Status);
        Assert.Equal("10", last.Match!.Song.Id);
    }

    [Fact]
    public async Task Identify_ReachesSongBeyondTheFirstSearchResults()
    {
        // Muitas músicas têm "nossa voz"; só uma combina com o restante.
        Song[] common = [.. Enumerable.Range(0, 12).Select(i => new Song($"c{i}", $"Outra {i}", "", [new Slide(0, $"nossa voz canta {i}")]))];

        SongDiscoveryResult result = await new SongDiscoveryService(new FakeLibrary([.. common, Aurora]))
            .IdentifyAsync("romper da nova era nossa voz em paz", null);

        Assert.Equal("10", result.Candidates[0].Song.Id);
    }

    [Fact]
    public void Observe_DropsFillerAndRestatedWords()
    {
        SongDiscoveryService service = new(new FakeLibrary([Aurora]));
        string?[] results =
        [
            service.Observe("nossa casa", "nossa casa", 1.0),
            service.Observe("Amém.", "Amém.", 2.0),
            service.Observe("nossa casa canta", "nossa casa canta", 5.0),
            service.Observe("rios correm pelo vale", "rios correm pelo vale", 9.0)
        ];

        Assert.Equal("nossa casa canta rios correm pelo vale", results[^1]);
    }

    [Fact]
    public async Task SongChange_DiscardsCluesAndIgnoresAudioFromPreviousSong()
    {
        SongDiscoveryService service = new(new FakeLibrary(Aurora));
        Assert.NotNull(service.Observe(AuroraEvidence, AuroraEvidence, 10.0));
        await service.IdentifyAsync("toda honra e gratidão cantaremos sem", null);

        service.NotifySongChanged();

        Assert.Equal(SongDiscoveryStatus.NeedsConfirmation, (await service.IdentifyAsync("e gratidão cantaremos sem cessar toda", null)).Status);
        Assert.Null(service.Observe(AuroraEvidence, "corre um rio", 13.5));
        Assert.Contains("montanhas", service.Observe("corre um rio de alegria descendo pelas montanhas", "de alegria descendo pelas montanhas", 14.5));
    }

    [Fact]
    public async Task SearchStartedBeforeSongChange_DoesNotLeaveClues()
    {
        TaskCompletionSource gate = new();
        SongDiscoveryService service = new(new FakeLibrary(Aurora) { Gate = gate.Task });
        Task<SongDiscoveryResult> late = service.IdentifyAsync("toda honra e gratidão cantaremos sem", null);

        service.NotifySongChanged();
        gate.SetResult();
        await late;

        Assert.Equal(SongDiscoveryStatus.NeedsConfirmation, (await service.IdentifyAsync("e gratidão cantaremos sem cessar toda", null)).Status);
    }

    [Fact]
    public void Observe_WaitsForEnoughWords_AndRespectsInterval()
    {
        SongDiscoveryService service = new(new FakeLibrary());

        Assert.Null(service.Observe("mesmo quando", "mesmo quando", 1.0));
        Assert.NotNull(service.Observe(AuroraEvidence, "o vento sopra firme está o nosso altar", 2.0));
        Assert.Null(service.Observe(AuroraEvidence, "tua luz acende o dia", 3.0));
        Assert.NotNull(service.Observe(AuroraEvidence, "e nos guia ao caminhar", 5.5));
    }

    [Fact]
    public void BuildQueries_UsesShortSnippetsWithoutPunctuation()
    {
        IReadOnlyList<string> queries = SongDiscoveryService.BuildQueries("Mesmo quando o vento sopra, firme está o nosso altar.");

        Assert.NotEmpty(queries);
        Assert.All(queries, q => Assert.InRange(q.Split(' ').Length, 2, 3));
        Assert.All(queries, q => Assert.DoesNotContain(q, c => char.IsPunctuation(c)));
    }

    private sealed class FakeLibrary(params Song[] songs) : ISongLibrary
    {
        public bool ReturnEverything { get; init; }
        public int SearchCount { get; private set; }
        public Task Gate { get; init; } = Task.CompletedTask;

        public async Task<IReadOnlyList<Song>> FindSongsByLyricsAsync(string snippet, CancellationToken cancellationToken = default)
        {
            SearchCount++;
            await Gate;
            IReadOnlyList<Song> found = [.. songs
                .Where(s => ReturnEverything || s.Items.Any(i => i.Text.Replace('\n', ' ').Contains(snippet, StringComparison.OrdinalIgnoreCase)))
                .Select(s => new Song(s.Id, s.Title))];
            return found;
        }

        public Task<Song?> GetSongAsync(string songId, CancellationToken cancellationToken = default) =>
            Task.FromResult(songs.FirstOrDefault(s => s.Id == songId));
    }
}
