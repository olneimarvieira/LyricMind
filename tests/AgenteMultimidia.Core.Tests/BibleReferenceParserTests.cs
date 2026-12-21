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

    [Fact]
    public void Parse_RecognizesSpokenPortugueseNumbersOrdinalsRangesAndSingleChapterBooks()
    {
        BibleReferenceParser parser = new(defaultVersion: "ARA");

        BibleReference? jn = parser.Parse("Abra em João capítulo três versículo dezesseis", 1.0);
        Assert.NotNull(jn);
        Assert.Equal("João 3:16", jn.Formatted);
        Assert.False(jn.IsImplicitVerseOne);

        BibleReference? ps = parser.Parse("Salmo cento e dezenove versículo cento e cinco", 2.0);
        Assert.NotNull(ps);
        Assert.Equal("Salmos 119:105", ps.Formatted);

        BibleReference? cor = parser.Parse("Primeira Coríntios treze versículos quatro a sete na NVI", 3.0);
        Assert.NotNull(cor);
        Assert.Equal("1 Coríntios 13:4-7", cor.Formatted);
        Assert.Equal("NVI", cor.Version);

        BibleReference? rom = parser.Parse("Romanos oito, vinte e oito", 4.0);
        Assert.NotNull(rom);
        Assert.Equal("Romanos 8:28", rom.Formatted);

        BibleReference? colonRange = parser.Parse("João 3:16-18", 5.0);
        Assert.NotNull(colonRange);
        Assert.Equal("João 3:16-18", colonRange.Formatted);

        BibleReference? jude = parser.Parse("Judas versículo vinte e quatro", 6.0);
        Assert.NotNull(jude);
        Assert.Equal("Judas 1:24", jude.Formatted);

        BibleReference? phm = parser.Parse("Filemom 6", 7.0);
        Assert.NotNull(phm);
        Assert.Equal("Filemom 1:6", phm.Formatted);

        BibleReference? v1 = parser.Parse("Versículo primeiro", 8.0);
        Assert.NotNull(v1);
        Assert.Equal("Filemom 1:1", v1.Formatted);
        Assert.True(v1.ResolvedFromContext);
        Assert.False(v1.IsImplicitVerseOne);
    }

    [Fact]
    public void Parse_SupportsThreeStepReferenceBookThenChapterThenVerse_AndMarksImplicitVerseOne()
    {
        BibleReferenceParser parser = new(defaultVersion: "ARA");

        // Passo 1: abertura explícita só com livro -> prepara contexto sem projetar ainda
        BibleReference? step1 = parser.Parse("Irmãos, vamos abrir no livro de Romanos", 1.0);
        Assert.Null(step1);
        Assert.Equal("Romanos", parser.LastBook);
        Assert.Null(parser.LastChapter);

        // Passo 2: capítulo sem versículo -> abre no v.1 marcando IsImplicitVerseOne = true
        BibleReference? step2 = parser.Parse("Capítulo oito", 4.0);
        Assert.NotNull(step2);
        Assert.Equal("Romanos 8:1", step2.Formatted);
        Assert.True(step2.ResolvedFromContext);
        Assert.True(step2.IsImplicitVerseOne);

        // Passo 3: versículo específico -> IsImplicitVerseOne = false
        BibleReference? step3 = parser.Parse("Versículo vinte e oito", 7.0);
        Assert.NotNull(step3);
        Assert.Equal("Romanos 8:28", step3.Formatted);
        Assert.True(step3.ResolvedFromContext);
        Assert.False(step3.IsImplicitVerseOne);
    }

    [Fact]
    public void Parse_RejectsColloquialFalsePositivesAndInvalidChapterBounds()
    {
        BibleReferenceParser parser = new(defaultVersion: "ARA");

        // Nomes próprios bíblicos + artigos/números coloquiais NÃO podem virar referência
        Assert.Null(parser.Parse("João um dia falou com Pedro sobre esperança", 1.0));
        Assert.Null(parser.Parse("Marcos duas vezes lembrou dessa história", 2.0));
        Assert.Null(parser.Parse("Vamos ler um versículo especial hoje", 3.0));

        // Capítulos fora dos limites do cânon são rejeitados
        Assert.Null(parser.Parse("João 50:1", 4.0));
        Assert.Null(parser.Parse("Romanos 25", 5.0));
        Assert.Null(parser.Parse("Salmos 200", 6.0));

        // Contexto ativo não deve disparar em expressão metafórica ("capítulo 2 da nossa vida")
        parser.Parse("Romanos 8:28", 10.0);
        Assert.Null(parser.Parse("Nesse capítulo 2 da nossa vida precisamos confiar", 12.0));
    }
}
