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

    [Theory]
    [InlineData("meu filho Lucas 12 anos de idade")]
    [InlineData("meu filho Lucas doze anos de idade")]
    [InlineData("o Daniel 3 dias depois voltou")]
    [InlineData("o pastor Marcos 2 vezes me ligou")]
    [InlineData("o Lucas 12")]
    [InlineData("a Ester 5 minutos depois chegou")]
    [InlineData("o irmão João 3 filhos lindos")]
    [InlineData("Pedro e João 2 homens simples")]
    [InlineData("Judas 30 moedas de prata recebeu")]
    [InlineData("Tiago 4 foi embora mais cedo")]
    [InlineData("eu aprendi em Salmos 3 coisas importantes")]
    public void Parse_IgnoresPeopleAndQuantitiesInSermon(string text)
    {
        BibleReferenceParser parser = new();
        Assert.Null(parser.Parse(text, 1.0));
        Assert.Null(parser.LastBook);
    }

    [Theory]
    [InlineData("João 3", "João 3:1")]
    [InlineData("abra comigo em João 3 por favor", "João 3:1")]
    [InlineData("no evangelho de Lucas 12 Jesus conta uma parábola", "Lucas 12:1")]
    [InlineData("no livro do profeta Daniel 3 vemos a fornalha", "Daniel 3:1")]
    [InlineData("o Daniel capítulo 3 é impressionante", "Daniel 3:1")]
    [InlineData("Lucas 12 a partir do versículo 5", "Lucas 12:1")]
    [InlineData("Isaías 55 diz assim", "Isaías 55:1")]
    [InlineData("o João 3:16 que todos conhecem", "João 3:16")]
    [InlineData("Romanos 8 nos mostra a graça", "Romanos 8:1")]
    [InlineData("Salmos 23 o Senhor é o meu pastor", "Salmos 23:1")]
    [InlineData("João 14 caminho verdade e vida, versículo 6", "João 14:1")]
    [InlineData("meu filho Lucas 12 anos leu Romanos 8:28", "Romanos 8:28")]
    [InlineData("o Lucas 12 anos de idade, abram em Daniel 3", "Daniel 3:1")]
    public void Parse_KeepsRealReferencesWithReadingSignals(string text, string expected)
    {
        BibleReference? result = new BibleReferenceParser().Parse(text, 1.0);
        Assert.NotNull(result);
        Assert.Equal(expected, $"{result.Book} {result.Chapter}:{result.VerseStart}");
    }
}
