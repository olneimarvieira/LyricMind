using AgenteMultimidia.Infrastructure.Stt;

namespace AgenteMultimidia.Core.Tests;

public sealed class TranscriptDeltaExtractorTests
{
    [Fact]
    public void ExtractDelta_ReturnsOnlyNewWordsAcrossOverlappingWindows()
    {
        string delta = TranscriptDeltaExtractor.ExtractDelta(
            "Ao romper da nova aurora surge",
            "nova aurora surge nossa voz em paz");

        Assert.Equal("nossa voz em paz", delta);
    }

    [Fact]
    public void ExtractDelta_ReturnsEmptyWhenWindowDidNotAdvance()
    {
        string delta = TranscriptDeltaExtractor.ExtractDelta(
            "O Senhor é bom",
            "O Senhor é bom");

        Assert.Equal(string.Empty, delta);
    }

    [Fact]
    public void IsHallucination_FiltersCommonWhisperSilenceArtifacts()
    {
        Assert.True(TranscriptDeltaExtractor.IsHallucination("Obrigado por assistir!"));
        Assert.True(TranscriptDeltaExtractor.IsHallucination("[Música]"));
        Assert.False(TranscriptDeltaExtractor.IsHallucination("Romanos 6:10"));
    }

    [Fact]
    public void ExtractDelta_DoesNotReemitTailOnEarlyWindowJitter()
    {
        string delta = TranscriptDeltaExtractor.ExtractDelta(
            "Ao romper da nova aurora ergue-se a nossa voz",
            "Ao romper na nova aurora ergue-se a nossa voz");

        Assert.Equal(string.Empty, delta);
    }

    [Fact]
    public void ExtractDelta_UsesInteriorAnchorToEmitOnlyNewWordsAfterJitter()
    {
        string delta = TranscriptDeltaExtractor.ExtractDelta(
            "Ao romper da nova aurora ergue-se",
            "Ao romper na nova aurora ergue-se a nossa voz");

        Assert.Equal("a nossa voz", delta);
    }
}
