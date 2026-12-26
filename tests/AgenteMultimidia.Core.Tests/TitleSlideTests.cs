using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Alignment;
using AgenteMultimidia.Core.Discovery;
using AgenteMultimidia.Core.Models;
using Xunit;

namespace AgenteMultimidia.Core.Tests;

public sealed class TitleSlideTests
{
    private static readonly SlideTrackerOptions Anticipating = new() { EnableAnticipation = true, CooldownSeconds = 1.25 };

    private static Song SongWithFirstSlide(string firstSlide, string title = "Brilha Eterna Luz", string artist = "Grupo Horizonte") =>
        new("1", title, artist,
        [
            new Slide(0, firstSlide),
            new Slide(1, "Quando a noite chega fria\nEu procuro o teu calor"),
            new Slide(2, "Cada passo no caminho\nMe aproxima do pastor"),
            new Slide(3, "Brilha eterna luz"),
            new Slide(4, "Sobre os montes e cidades\nTodo povo cantará"),
            new Slide(5, "Vem o dia da colheita\nNossa espera findará"),
            new Slide(6, "Levantamos nossas vozes\nCom ternura e gratidão")
        ]);

    [Theory]
    [InlineData("Brilha Eterna Luz", true)]
    [InlineData("BRILHA ETERNA LUZ\nGrupo Horizonte", true)]
    [InlineData("Brilha Eterna Luz\nMinistério Grupo Horizonte", true)]
    [InlineData("Brilha eterna luz\nBrilha eterna luz", false)]
    [InlineData("Brilha eterna luz sobre o meu viver", false)]
    [InlineData("Ao romper da nova aurora\nErgue-se a nossa voz", false)]
    public void FindIndex_RecognizesOnlySlidesThatJustPresentTheSong(string firstSlide, bool isTitle)
    {
        Assert.Equal(isTitle ? 0 : -1, TitleSlide.FindIndex(SongWithFirstSlide(firstSlide)));
        Assert.Equal(isTitle ? 0 : -1, TitleSlide.FindIndex(SongWithFirstSlide(firstSlide, "Brilha Eterna Luz (Grupo Horizonte)", "")));
    }

    [Fact]
    public void FindIndex_KeepsTheOnlySlideOfASong() =>
        Assert.Equal(-1, TitleSlide.FindIndex(new Song("1", "Aleluia", "", [new Slide(0, "Aleluia"), new Slide(1, " ")])));

    [Theory]
    [InlineData(4, true)]
    [InlineData(6, true)]
    [InlineData(4, false)]
    [InlineData(6, false)]
    public void ReturnToChorus_NeverLandsOnTitleSlide(int from, bool anticipate)
    {
        SlideTracker tracker = new(SongWithFirstSlide("Brilha Eterna Luz\nGrupo Horizonte"), anticipate ? Anticipating : null, from);
        tracker.SetTransitionPriors(new Dictionary<(int, int), double> { [(from, 0)] = 0.06 });

        List<int> visited = Sing(tracker, "brilha eterna", "brilha eterna luz", "brilha eterna luz brilha eterna luz");

        Assert.DoesNotContain(0, visited);
        Assert.Contains(3, visited);
    }

    [Fact]
    public void Recovery_NeverLandsOnTitleSlide()
    {
        SlideTracker tracker = new(SongWithFirstSlide("Brilha Eterna Luz"), Anticipating, 6);

        AlignmentDecision decision = tracker.Update(new TranscriptChunk("brilha eterna luz", 10.0), isRecoverySearch: true);

        Assert.Equal(3, decision.TargetIndex);
    }

    [Fact]
    public void ReturnToFirstVerse_StillWorks_WithAndWithoutTitleSlide()
    {
        SlideTracker titled = new(SongWithFirstSlide("Brilha Eterna Luz"), Anticipating, 6);
        SlideTracker verseFirst = new(SongWithFirstSlide("Ao romper da nova aurora\nErgue-se a nossa voz"), Anticipating, 6);

        Assert.Contains(1, Sing(titled, "quando a noite chega fria"));
        Assert.Contains(0, Sing(verseFirst, "ao romper da nova aurora"));
    }

    [Fact]
    public void TitleSlide_StillAdvancesToFirstVerse()
    {
        SlideTracker tracker = new(SongWithFirstSlide("Brilha Eterna Luz"), Anticipating);

        Assert.Equal(1, Sing(tracker, "quando a noite chega")[^1]);
    }

    [Fact]
    public async Task Discovery_OpensTheChorusInsteadOfTheTitle()
    {
        SongDiscoveryResult result = await new SongDiscoveryService(new OneSong(SongWithFirstSlide("Brilha Eterna Luz")))
            .IdentifyAsync("cada passo no caminho me aproxima do pastor brilha eterna luz", null);

        Assert.Equal(3, result.Match!.MatchedSlideIndex);
    }

    private static List<int> Sing(SlideTracker tracker, params string[] windows)
    {
        List<int> visited = [];
        double t = 20.0;
        foreach (string heard in windows)
        {
            visited.Add(tracker.Update(new TranscriptChunk(heard, t)).TargetIndex);
            t += 1.0;
        }

        return visited;
    }

    private sealed class OneSong(Song song) : ISongLibrary
    {
        public Task<IReadOnlyList<Song>> FindSongsByLyricsAsync(string snippet, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Song>>([song]);

        public Task<Song?> GetSongAsync(string songId, CancellationToken cancellationToken = default) =>
            Task.FromResult<Song?>(song);
    }
}
