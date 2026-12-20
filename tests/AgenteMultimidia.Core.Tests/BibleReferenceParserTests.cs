using AgenteMultimidia.Core.Bible;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Tests;

public sealed class BibleReferenceParserTests
{
    [Fact]
    public void Parse_ResolvesBookChapterThenVerseFromMemory()
    {
        BibleReferenceParser parser = new(defaultVersion: "ARA", contextTtlSeconds: 120.0);

        BibleReference? first = parser.Parse("Então, Isaías 55 diz assim: ó vós todos", 10.0);
        Assert.NotNull(first);
        Assert.Equal("Isaías 55:1", first.Formatted);
        Assert.False(first.ResolvedFromContext);

        BibleReference? second = parser.Parse("Olha só, tá? Versículo 3. Inclinai os ouvidos", 23.0);
        Assert.NotNull(second);
        Assert.Equal("Isaías 55:3", second.Formatted);
        Assert.True(second.ResolvedFromContext);
    }

    [Fact]
    public void Parse_SupportsVerseRangeAndExplicitVersion()
    {
        BibleReferenceParser parser = new(defaultVersion: "ARA");

        BibleReference? reference = parser.Parse("Abra em Salmos 23 versículo 1 ao 4 na NVI", 5.0);
        Assert.NotNull(reference);
        Assert.Equal("Salmos 23:1-4", reference.Formatted);
        Assert.Equal("NVI", reference.Version);
    }

    [Fact]
    public void Parse_IgnoresGenericMentions()
    {
        BibleReferenceParser parser = new();

        Assert.Null(parser.Parse("A Bíblia fala que a fé é coisa do espírito", 5.0));
        Assert.Null(parser.Parse("Pega aquele versículo pequeno que toca o coração", 10.0));
    }

    [Fact]
    public void Parse_ExpiresContextAfterTtl()
    {
        BibleReferenceParser parser = new(contextTtlSeconds: 30.0);
        parser.Parse("Romanos 8", 0.0);

        Assert.Null(parser.Parse("Versículo 28", 120.0));
    }

    [Fact]
    public void Parse_RecognizesColonAndSpokenShortReferences()
    {
        BibleReferenceParser parser = new();

        BibleReference? r1 = parser.Parse("Romanos 6:10", 1.0);
        Assert.NotNull(r1);
        Assert.Equal("Romanos 6:10", r1.Formatted);

        BibleReference? r2 = parser.Parse("Romanos 1 8", 5.0);
        Assert.NotNull(r2);
        Assert.Equal("Romanos 1:8", r2.Formatted);
    }
}
