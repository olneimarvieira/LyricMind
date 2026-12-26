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

    [Theory]
    [InlineData("minha música é pra Ti, Senhor", false)]
    [InlineData("com aplausos e louvor ao Rei", false)]
    [InlineData("tchau tristeza, a alegria chegou", false)]
    [InlineData("Música", true)]
    [InlineData("[Música] [Música]", true)]
    [InlineData("(Aplausos)", true)]
    [InlineData("Tchau, tchau!", true)]
    [InlineData("Então é isso, obrigado por assistir ao vídeo", true)]
    public void IsHallucination_KeepsLyricsThatContainCommonWords(string text, bool expected) =>
        Assert.Equal(expected, TranscriptDeltaExtractor.IsHallucination(text));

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

    [Fact]
    public void DiscoverLocalWavFiles_FindsWavFilesAndPrioritizesSampleWav()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"lyricmind-wav-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "notes.txt"), "ignored");
            File.WriteAllBytes(Path.Combine(tempDir, "zebra.wav"), [0, 1]);
            File.WriteAllBytes(Path.Combine(tempDir, "alpha.wav"), [0, 1]);
            File.WriteAllBytes(Path.Combine(tempDir, "sample.wav"), [0, 1]);

            IReadOnlyList<string> found = NativeWhisperSession.DiscoverLocalWavFiles(tempDir);
            Assert.Equal(3, found.Count);
            Assert.Equal("sample.wav", Path.GetFileName(found[0]));
            Assert.Equal("alpha.wav", Path.GetFileName(found[1]));
            Assert.Equal("zebra.wav", Path.GetFileName(found[2]));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void IsRepetitionLoop_RejectsOnlyImpossibleRepetition()
    {
        Assert.True(TranscriptDeltaExtractor.IsRepetitionLoop(string.Join(' ', Enumerable.Repeat("brilha eterna luz", 9))));
        Assert.True(TranscriptDeltaExtractor.IsRepetitionLoop(string.Join(", ", Enumerable.Repeat("seis", 80))));
        Assert.False(TranscriptDeltaExtractor.IsRepetitionLoop("santo santo santo santo santo santo santo santo"));
        Assert.False(TranscriptDeltaExtractor.IsRepetitionLoop("brilha eterna luz brilha eterna luz brilha eterna luz"));
        Assert.False(TranscriptDeltaExtractor.IsRepetitionLoop(null));
    }

    [Theory]
    [InlineData("E aí", true)]
    [InlineData("A CIDADE NO BRASIL", true)]
    [InlineData("E aí eu cantarei", false)]
    [InlineData("Aleluia", false)]
    public void IsHallucination_CoversWhatWasHeardOverInstrumentals(string text, bool expected) =>
        Assert.Equal(expected, TranscriptDeltaExtractor.IsHallucination(text));
}
