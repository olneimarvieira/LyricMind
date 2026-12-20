using AgenteMultimidia.Core.Alignment;
using AgenteMultimidia.Core.Discovery;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Tests;

public sealed class SlideTrackerTests
{
    private static Song CreateSong()
    {
        const string lyrics = """
            [Verso 1]
            Na calma desta manhã
            Ergamos nossa canção
            Com fé e gratidão
            Abrimos o coração

            [Refrão]
            Brilha Tua luz aqui
            Guia os passos até o fim
            Tua graça me sustenta
            E renova o meu viver

            [Verso 2]
            Mesmo em meio à tempestade
            Tua voz traz calmaria
            Meu abrigo é seguro
            És a minha alegria
            """;

        return new Song("1", "Exemplo", "", LyricsFormatter.Format(lyrics));
    }

    [Fact]
    public void Update_HoldsOnOpeningLine()
    {
        SlideTracker tracker = new(CreateSong(), new SlideTrackerOptions { CooldownSeconds = 1.0 });
        AlignmentDecision dec = tracker.Update(new TranscriptChunk("na calma desta manha ergamos nossa cancao", 0.0));

        Assert.Equal(AlignmentAction.Hold, dec.Action);
        Assert.Equal(0, dec.TargetIndex);
    }

    [Fact]
    public void Update_AdvancesWithAnticipationWhenEnabled()
    {
        SlideTracker tracker = new(CreateSong(), new SlideTrackerOptions { EnableAnticipation = true, CooldownSeconds = 1.0 });
        tracker.Update(new TranscriptChunk("com fe e gratidao", 0.0));
        AlignmentDecision dec = tracker.Update(new TranscriptChunk("abrimos o coracao", 2.0));

        Assert.Equal(AlignmentAction.Advance, dec.Action);
        Assert.Equal(1, dec.TargetIndex);
    }

    [Fact]
    public void Update_ExactModeAdvancesOnlyAtEndOrNextSlide()
    {
        SlideTracker tracker = new(CreateSong(), new SlideTrackerOptions { EnableAnticipation = false, CooldownSeconds = 1.0 });
        AlignmentDecision mid = tracker.Update(new TranscriptChunk("com fe e gratidao", 0.0));
        Assert.Equal(AlignmentAction.Hold, mid.Action);

        AlignmentDecision end = tracker.Update(new TranscriptChunk("abrimos o coracao", 2.0));
        Assert.Equal(AlignmentAction.Advance, end.Action);
        Assert.Equal(1, end.TargetIndex);
    }

    [Fact]
    public void Update_RespectsCooldown()
    {
        SlideTracker tracker = new(CreateSong(), new SlideTrackerOptions { CooldownSeconds = 1.5 });
        tracker.Update(new TranscriptChunk("abrimos o coracao", 2.0));
        AlignmentDecision dec = tracker.Update(new TranscriptChunk("renova o meu viver", 2.5));

        Assert.Equal(AlignmentAction.Hold, dec.Action);
        Assert.Equal(1, dec.TargetIndex);
    }

    [Fact]
    public void Update_HoldsOnSpontaneousSpeech()
    {
        SlideTracker tracker = new(CreateSong(), new SlideTrackerOptions { CooldownSeconds = 1.0 });
        tracker.SetCurrentIndex(2, 0.0);
        AlignmentDecision dec = tracker.Update(new TranscriptChunk("igreja levanta as maos vamos orar agora", 3.0));

        Assert.Equal(AlignmentAction.Hold, dec.Action);
        Assert.Equal(2, dec.TargetIndex);
    }

    [Fact]
    public void Update_JumpsBackToChorus()
    {
        SlideTracker tracker = new(CreateSong(), new SlideTrackerOptions { CooldownSeconds = 1.0 });
        tracker.SetCurrentIndex(2, 0.0);
        AlignmentDecision dec = tracker.Update(new TranscriptChunk("brilha tua luz aqui guia os passos ate o fim", 3.0));

        Assert.Equal(AlignmentAction.Jump, dec.Action);
        Assert.Equal(1, dec.TargetIndex);
    }

    [Fact]
    public void Update_ShortTailCatchesNextSlideAfterDroppedWords()
    {
        SlideTracker tracker = new(CreateSong(), new SlideTrackerOptions { CooldownSeconds = 1.0 });
        tracker.SetCurrentIndex(1, 0.0);
        tracker.Update(new TranscriptChunk("brilha tua luz aqui", 2.0));
        // Simula pular palavras finais do refrão e entrar direto em "mesmo em meio a tempestade"
        AlignmentDecision dec = tracker.Update(new TranscriptChunk("mesmo em meio a tempestade", 5.0));

        Assert.Equal(AlignmentAction.Advance, dec.Action);
        Assert.Equal(2, dec.TargetIndex);
    }
}
