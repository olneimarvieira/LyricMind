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

    private static Song CreateLongSongWithRepeatedChoruses()
    {
        // 14 slides (índices 0..13) com versos distintos, refrões repetidos (3, 7, 12) e ponte distinta (9..11)
        Slide[] slides =
        [
            new(0, "Na calma desta manhã\nErgamos nossa canção", "Verso 1"),
            new(1, "Com fé e gratidão\nAbrimos o coração", "Verso 1"),
            new(2, "Tua graça traz vigor\nRenova o nosso andar", "Verso 1"),
            new(3, "Brilha Tua luz aqui\nGuia os passos até o fim", "Refrão"),
            new(4, "Toda honra e louvor\nCantaremos sem cessar", "Refrão"),
            new(5, "Mesmo em meio à tempestade\nTua voz traz calmaria", "Verso 2"),
            new(6, "Meu abrigo é seguro\nÉs a minha alegria", "Verso 2"),
            new(7, "Brilha Tua luz aqui\nGuia os passos até o fim", "Refrão"),
            new(8, "Toda honra e louvor\nCantaremos sem cessar", "Refrão"),
            new(9, "Ergam os olhos para o alto\nO Rei está presente", "Ponte"),
            new(10, "Os céus declaram Tua glória\nDe norte a sul ressoa", "Ponte"),
            new(11, "Para sempre reinas Tu\nSobre toda a criação", "Ponte"),
            new(12, "Brilha Tua luz aqui\nGuia os passos até o fim", "Refrão"),
            new(13, "No silêncio da adoração\nTe entregamos nosso altar", "Final")
        ];
        return new Song("long-14", "Cântico Completo", "", slides);
    }

    [Fact]
    public void Update_CorrectIncrementalTranscriptionTracksSequentiallyWithLowLatency()
    {
        SlideTracker tracker = new(CreateLongSongWithRepeatedChoruses(), new SlideTrackerOptions { EnableAnticipation = false, CooldownSeconds = 1.6 });

        // Slide 0 -> 1 -> 2 -> 3 -> 4 acompanhando transcrição correta linha a linha
        Assert.Equal(AlignmentAction.Hold, tracker.Update(new TranscriptChunk("na calma desta manha", 1.0)).Action);
        AlignmentDecision to1 = tracker.Update(new TranscriptChunk("ergamos nossa cancao", 2.2));
        Assert.Equal(AlignmentAction.Advance, to1.Action);
        Assert.Equal(1, to1.TargetIndex);

        Assert.Equal(AlignmentAction.Hold, tracker.Update(new TranscriptChunk("com fe e gratidao", 4.0)).Action);
        AlignmentDecision to2 = tracker.Update(new TranscriptChunk("abrimos o coracao", 5.2));
        Assert.Equal(AlignmentAction.Advance, to2.Action);
        Assert.Equal(2, to2.TargetIndex);

        Assert.Equal(AlignmentAction.Hold, tracker.Update(new TranscriptChunk("tua graca traz vigor", 7.0)).Action);
        AlignmentDecision to3 = tracker.Update(new TranscriptChunk("renova o nosso andar", 8.2));
        Assert.Equal(AlignmentAction.Advance, to3.Action);
        Assert.Equal(3, to3.TargetIndex);

        Assert.Equal(AlignmentAction.Hold, tracker.Update(new TranscriptChunk("brilha tua luz aqui", 10.0)).Action);
        AlignmentDecision to4 = tracker.Update(new TranscriptChunk("guia os passos ate o fim", 11.2));
        Assert.Equal(AlignmentAction.Advance, to4.Action);
        Assert.Equal(4, to4.TargetIndex);
    }

    [Fact]
    public void Update_PreventsSpuriousDistantJump3To13AndBack_WhileAllowingConfirmedRealJump()
    {
        SlideTracker tracker = new(CreateLongSongWithRepeatedChoruses(), new SlideTrackerOptions { EnableAnticipation = false, CooldownSeconds = 1.6 });
        tracker.SetCurrentIndex(2, 0.0); // Slide 3 (1-based)

        // Cantor está no slide 3
        AlignmentDecision on3 = tracker.Update(new TranscriptChunk("tua graca traz vigor", 2.0));
        Assert.Equal(AlignmentAction.Hold, on3.Action);
        Assert.Equal(2, tracker.CurrentIndex);

        // STT emite um trecho curto/espúrio que lembra o slide 14 (índice 13) -> NÃO pode pular imediatamente (3 -> 13)
        AlignmentDecision spurious = tracker.Update(new TranscriptChunk("te entregamos nosso altar", 4.0));
        Assert.Equal(AlignmentAction.Hold, spurious.Action);
        Assert.Equal(2, tracker.CurrentIndex);

        // Próximo chunk volta ao slide 3 -> cancela o pulo pendente sem nunca ter oscilado
        AlignmentDecision still3 = tracker.Update(new TranscriptChunk("tua graca traz vigor", 5.5));
        Assert.Equal(AlignmentAction.Hold, still3.Action);
        Assert.Equal(2, tracker.CurrentIndex);

        // Agora um salto REAL confirmado em 2 chunks consecutivos para a Ponte (índice 10)
        AlignmentDecision realHit1 = tracker.Update(new TranscriptChunk("os ceus declaram tua gloria", 8.0));
        Assert.Equal(AlignmentAction.Hold, realHit1.Action); // 1º hit aguarda confirmação (5 palavras < 6)
        AlignmentDecision realHit2 = tracker.Update(new TranscriptChunk("de norte a sul ressoa", 9.5));
        Assert.Equal(AlignmentAction.Jump, realHit2.Action);
        Assert.Equal(10, realHit2.TargetIndex);
    }

    [Fact]
    public void Update_Prevents4To5To4OscillationOnLaggingTailEcho_AndAllowsIntentionalRepeat()
    {
        SlideTracker tracker = new(CreateLongSongWithRepeatedChoruses(), new SlideTrackerOptions { EnableAnticipation = false, CooldownSeconds = 1.6 });
        tracker.SetCurrentIndex(3, 0.0); // Slide 4 (1-based)

        tracker.Update(new TranscriptChunk("brilha tua luz aqui", 2.0));
        AlignmentDecision advance4To5 = tracker.Update(new TranscriptChunk("guia os passos ate o fim", 3.5));
        Assert.Equal(AlignmentAction.Advance, advance4To5.Action);
        Assert.Equal(4, tracker.CurrentIndex); // Slide 5 (1-based)

        // Eco atrasado do slide 4 durante cooldown -> descartado, não envenena janela
        AlignmentDecision echoInCooldown = tracker.Update(new TranscriptChunk("guia os passos ate o fim", 4.6));
        Assert.Equal(AlignmentAction.Hold, echoInCooldown.Action);
        Assert.Equal(4, tracker.CurrentIndex);

        // Mesmo se um eco atrasado de 4 palavras do slide 4 chegar logo após o cooldown (< 6s), NÃO pode oscilar 5 -> 4
        AlignmentDecision echoPostCooldown = tracker.Update(new TranscriptChunk("passos ate o fim", 5.8));
        Assert.Equal(AlignmentAction.Hold, echoPostCooldown.Action);
        Assert.Equal(4, tracker.CurrentIndex);

        // Cantor inicia o slide 5 -> permanece firme no slide 5
        AlignmentDecision on5 = tracker.Update(new TranscriptChunk("toda honra e louvor", 7.0));
        Assert.Equal(AlignmentAction.Hold, on5.Action);
        Assert.Equal(4, tracker.CurrentIndex);

        // Se o ministro REALMENTE repetir o slide 4 (2 chunks consecutivos novos do slide 4), confirma e volta ao slide 4
        AlignmentDecision repeat1 = tracker.Update(new TranscriptChunk("brilha tua luz aqui", 10.0));
        Assert.Equal(AlignmentAction.Hold, repeat1.Action);
        AlignmentDecision repeat2 = tracker.Update(new TranscriptChunk("guia os passos ate o fim", 11.5));
        Assert.Equal(AlignmentAction.Jump, repeat2.Action);
        Assert.Equal(3, repeat2.TargetIndex);
    }

    [Fact]
    public void Update_ExactModeDoesNotAdvancePrematurelyWhenMidSlideLineSharesEndingWithLastLine()
    {
        Song repeatedEndingSong = new("dup-tail", "Cauda Repetida", "", [
            new Slide(0, "Vimos hoje te adorar Senhor\nCom alegria no coração\nLevantamos nossa voz\nPara sempre te adorar Senhor", "Verso 1"),
            new Slide(1, "Santo és Tu ó Rei da glória", "Refrão")
        ]);
        SlideTracker tracker = new(repeatedEndingSong, new SlideTrackerOptions { EnableAnticipation = false, CooldownSeconds = 1.6 });

        // Fim da 1ª linha termina com "te adorar senhor" (igual ao fim da 4ª linha) -> NÃO deve avançar no meio do slide!
        AlignmentDecision endLine1 = tracker.Update(new TranscriptChunk("vimos hoje te adorar senhor", 2.0));
        Assert.Equal(AlignmentAction.Hold, endLine1.Action);
        Assert.Equal(0, tracker.CurrentIndex);

        // Continua linhas intermediárias -> permanece no slide 0
        Assert.Equal(AlignmentAction.Hold, tracker.Update(new TranscriptChunk("com alegria no coracao levantamos nossa voz", 5.0)).Action);

        // Agora conclui a 4ª linha real ("para sempre te adorar senhor") -> cauda única expandida bate e avança!
        AlignmentDecision endLine4 = tracker.Update(new TranscriptChunk("para sempre te adorar senhor", 8.0));
        Assert.Equal(AlignmentAction.Advance, endLine4.Action);
        Assert.Equal(1, endLine4.TargetIndex);
    }

    [Fact]
    public void Update_RepeatedChorusesPreferNextAndCurrentSlideOverEarlierDuplicate()
    {
        SlideTracker tracker = new(CreateLongSongWithRepeatedChoruses(), new SlideTrackerOptions { EnableAnticipation = false, CooldownSeconds = 1.6 });
        tracker.SetCurrentIndex(6, 0.0); // Slide 7 (Verso 2), cujo próximo slide (7) é Refrão idêntico aos slides 3 e 12

        // Cantor entra no refrão (idêntico nos índices 3, 7 e 12) -> DEVE avançar para o índice 7 (CurrentIndex + 1), nunca voltar ao 3!
        AlignmentDecision toSecondChorus = tracker.Update(new TranscriptChunk("brilha tua luz aqui guia os passos", 3.0));
        Assert.Equal(AlignmentAction.Advance, toSecondChorus.Action);
        Assert.Equal(7, toSecondChorus.TargetIndex);

        // Continuando no refrão 2 -> DEVE permanecer no índice 7 (nunca pular para 3 ou 12)
        AlignmentDecision staySecondChorus = tracker.Update(new TranscriptChunk("brilha tua luz aqui", 6.0));
        Assert.Equal(AlignmentAction.Hold, staySecondChorus.Action);
        Assert.Equal(7, tracker.CurrentIndex);
    }

    [Fact]
    public void Update_HandlesCumulativeOverlappingAndImpreciseTranscriptions()
    {
        SlideTracker tracker = new(CreateSong(), new SlideTrackerOptions { EnableAnticipation = false, CooldownSeconds = 1.6 });

        // Transcrições cumulativas sobrepostas com pequenos erros de STT ("ergamo nosa", "corasao")
        Assert.Equal(AlignmentAction.Hold, tracker.Update(new TranscriptChunk("na calma desta manha", 1.0)).Action);
        Assert.Equal(AlignmentAction.Hold, tracker.Update(new TranscriptChunk("na calma desta manha ergamo nosa cancao", 2.1)).Action);
        Assert.Equal(AlignmentAction.Hold, tracker.Update(new TranscriptChunk("ergamo nosa cancao com fe e gratidao", 3.2)).Action);

        AlignmentDecision adv = tracker.Update(new TranscriptChunk("com fe e gratidao abrimos o corasao", 4.3));
        Assert.Equal(AlignmentAction.Advance, adv.Action);
        Assert.Equal(1, adv.TargetIndex);
    }

    [Fact]
    public void Update_ResetsCooldownCleanlyWhenSessionClockRestartsFromZero()
    {
        SlideTracker tracker = new(CreateSong(), new SlideTrackerOptions { EnableAnticipation = false, CooldownSeconds = 1.6 });

        // Sessão 1 avança em t = 120.0s
        tracker.SetCurrentIndex(0, 120.0);

        // Sessão 2 reinicia o relógio em t = 1.1s -> NÃO pode ficar travado em cooldown por 120 segundos!
        AlignmentDecision afterRestart = tracker.Update(new TranscriptChunk("com fe e gratidao abrimos o coracao", 1.1));
        Assert.Equal(AlignmentAction.Advance, afterRestart.Action);
        Assert.Equal(1, afterRestart.TargetIndex);
    }

    [Fact]
    public void Update_ToleratesSingleConfusedDroppedOrInsertedWordAtSlideEnd()
    {
        // Caso 1: 1 palavra confundida na última palavra do slide ("coração" -> "salão")
        SlideTracker tSub = new(CreateSong(), new SlideTrackerOptions { EnableAnticipation = false, CooldownSeconds = 1.6 });
        Assert.Equal(AlignmentAction.Hold, tSub.Update(new TranscriptChunk("na calma desta manha ergamos nossa cancao", 1.0)).Action);
        AlignmentDecision subAdv = tSub.Update(new TranscriptChunk("com fe e gratidao abrimos o salao", 3.0));
        Assert.Equal(AlignmentAction.Advance, subAdv.Action);
        Assert.Equal(1, subAdv.TargetIndex);

        // Caso 2: 1 palavra omitida na cauda ("abrimos o coração" -> "abrimos coração")
        SlideTracker tDrop = new(CreateSong(), new SlideTrackerOptions { EnableAnticipation = false, CooldownSeconds = 1.6 });
        Assert.Equal(AlignmentAction.Hold, tDrop.Update(new TranscriptChunk("com fe e gratidao", 1.0)).Action);
        AlignmentDecision dropAdv = tDrop.Update(new TranscriptChunk("abrimos coracao", 3.0));
        Assert.Equal(AlignmentAction.Advance, dropAdv.Action);
        Assert.Equal(1, dropAdv.TargetIndex);

        // Caso 3: 1 palavra extra inserida ("abrimos o coração" -> "abrimos o meu coração")
        SlideTracker tIns = new(CreateSong(), new SlideTrackerOptions { EnableAnticipation = false, CooldownSeconds = 1.6 });
        Assert.Equal(AlignmentAction.Hold, tIns.Update(new TranscriptChunk("com fe e gratidao", 1.0)).Action);
        AlignmentDecision insAdv = tIns.Update(new TranscriptChunk("abrimos o meu coracao", 3.0));
        Assert.Equal(AlignmentAction.Advance, insAdv.Action);
        Assert.Equal(1, insAdv.TargetIndex);
    }

    [Fact]
    public void Update_CatchesNextSlideOpeningWithLeftoverWordsOrConfusedWord_AndHandlesFuzzyOverlapBlocks()
    {
        // Caso 1: 3 palavras do próximo slide chegando logo após palavras do slide atual (antes crushed por janela fixa de 4)
        SlideTracker tLeftover = new(CreateSong(), new SlideTrackerOptions { EnableAnticipation = false, CooldownSeconds = 1.6 });
        tLeftover.Update(new TranscriptChunk("na calma desta manha ergamos nossa cancao com fe", 1.0));
        AlignmentDecision nextFromOpening = tLeftover.Update(new TranscriptChunk("brilha tua luz", 3.0));
        Assert.Equal(AlignmentAction.Advance, nextFromOpening.Action);
        Assert.Equal(1, nextFromOpening.TargetIndex);

        // Caso 2: 1 palavra confundida no início do próximo slide ("tempestade" -> "realidade")
        SlideTracker tNextSub = new(CreateSong(), new SlideTrackerOptions { EnableAnticipation = false, CooldownSeconds = 1.6 });
        tNextSub.SetCurrentIndex(1, 0.0);
        tNextSub.Update(new TranscriptChunk("brilha tua luz aqui", 2.0));
        AlignmentDecision nextSub = tNextSub.Update(new TranscriptChunk("mesmo em meio a realidade", 4.5));
        Assert.Equal(AlignmentAction.Advance, nextSub.Action);
        Assert.Equal(2, nextSub.TargetIndex);

        // Caso 3: blocos sobrepostos com oscilação de 1 letra ("ergamo" -> "ergamos") + avanço limpo
        SlideTracker tOverlap = new(CreateLongSongWithRepeatedChoruses(), new SlideTrackerOptions { EnableAnticipation = false, CooldownSeconds = 1.6 });
        Assert.Equal(AlignmentAction.Hold, tOverlap.Update(new TranscriptChunk("na calma desta manha ergamo nossa", 1.0)).Action);
        AlignmentDecision afterFuzzyOverlap = tOverlap.Update(new TranscriptChunk("desta manha ergamos nossa cancao", 2.2));
        Assert.Equal(AlignmentAction.Advance, afterFuzzyOverlap.Action);
        Assert.Equal(1, afterFuzzyOverlap.TargetIndex);
    }

    [Fact]
    public void Update_BalancesFuzzyToleranceWithSafetyOnSimilarSlidesOffSongSpeechAndRepeatedChoruses()
    {
        // 1. Slides consecutivos com início parecido ("Santo é o Senhor...") -> NÃO avança antes das palavras diferenciadoras!
        Song similarOpenings = new("sim-open", "Slides Parecidos", "", [
            new Slide(0, "Santo é o Senhor na terra\nReina com poder aqui", "Verso 1"),
            new Slide(1, "Santo é o Senhor nos céus\nAnjos cantam sem cessar", "Verso 2"),
            new Slide(2, "Toda glória ao Rei eterno\nPara sempre reinará", "Refrão")
        ]);
        SlideTracker simTracker = new(similarOpenings, new SlideTrackerOptions { EnableAnticipation = false, CooldownSeconds = 1.6 });
        AlignmentDecision sharedOpening = simTracker.Update(new TranscriptChunk("santo e o senhor", 1.0));
        Assert.Equal(AlignmentAction.Hold, sharedOpening.Action);
        Assert.Equal(0, simTracker.CurrentIndex);

        // Quando entram as palavras diferenciadoras do slide 1 ("santo e o senhor nos ceus anjos") -> avança!
        AlignmentDecision distNext = simTracker.Update(new TranscriptChunk("santo e o senhor nos ceus anjos", 3.0));
        Assert.Equal(AlignmentAction.Advance, distNext.Action);
        Assert.Equal(1, distNext.TargetIndex);

        // 2. Fala espontânea fora da música contendo palavras comuns ("senhor", "amor", "glória") -> HOLD!
        AlignmentDecision offSong = simTracker.Update(new TranscriptChunk("aleluia senhor obrigado por este dia de paz", 6.0));
        Assert.Equal(AlignmentAction.Hold, offSong.Action);
        Assert.Equal(1, simTracker.CurrentIndex);

        // 3. Refrões duplicados com 1 palavra confundida ("brilha sua luz aqui") -> avança para o refrão seguinte (7), nunca volta ao 3!
        SlideTracker dupTracker = new(CreateLongSongWithRepeatedChoruses(), new SlideTrackerOptions { EnableAnticipation = false, CooldownSeconds = 1.6 });
        dupTracker.SetCurrentIndex(6, 0.0);
        AlignmentDecision dupNext = dupTracker.Update(new TranscriptChunk("brilha sua luz aqui guia os passos", 3.0));
        Assert.Equal(AlignmentAction.Advance, dupNext.Action);
        Assert.Equal(7, dupNext.TargetIndex);

        // 4. Retorno ao refrão a partir da Ponte (índice 10) mesmo com 1 palavra confundida ("brilha sua luz...")
        dupTracker.SetCurrentIndex(10, 5.0);
        dupTracker.ResetWindow();
        AlignmentDecision backToChorus = dupTracker.Update(new TranscriptChunk("brilha sua luz aqui guia os passos ate o fim", 8.0));
        Assert.Equal(AlignmentAction.Jump, backToChorus.Action);
        Assert.Equal(12, backToChorus.TargetIndex); // Refrão mais próximo (distância 2 à frente vs 3 atrás)
    }

    [Fact]
    public void Update_PenultimateAnticipation_HoldsMidSlideAndAdvancesRightBeforeFinalWord()
    {
        Song demoSong = new("demo-ant", "Cântico de Demonstração", "", [
            new Slide(0, "Ao romper da nova aurora\nErgue-se a nossa voz em paz\nCada passo em Teu caminho\nForça e esperança traz", "Verso 1"),
            new Slide(1, "Mesmo quando o vento sopra\nFirme está o nosso altar\nTua luz acende o dia\nE nos guia ao caminhar", "Verso 2"),
            new Slide(2, "Toda honra e gratidão\nCantaremos sem cessar", "Refrão")
        ]);

        SlideTracker tracker = new(demoSong, new SlideTrackerOptions { EnableAnticipation = true, CooldownSeconds = 1.25 });

        // Linhas 1, 2 e 3: nunca antecipa no meio do slide
        Assert.Equal(AlignmentAction.Hold, tracker.Update(new TranscriptChunk("ao romper da nova aurora ergue se a nossa voz em paz", 1.0)).Action);
        Assert.Equal(AlignmentAction.Hold, tracker.Update(new TranscriptChunk("cada passo em teu caminho", 2.5)).Action);
        Assert.Equal(0, tracker.CurrentIndex);

        // Penúltima cláusula ("força e esperança", 1 palavra antes de "traz") -> antecipa com precisão!
        AlignmentDecision penult = tracker.Update(new TranscriptChunk("forca e esperanca", 3.6));
        Assert.Equal(AlignmentAction.Advance, penult.Action);
        Assert.Equal(1, penult.TargetIndex);

        // Slide 1: segura nas linhas 1..3 e antecipa em "e nos guia ao" / "guia ao"
        Assert.Equal(AlignmentAction.Hold, tracker.Update(new TranscriptChunk("mesmo quando o vento sopra firme esta o nosso altar", 5.5)).Action);
        Assert.Equal(AlignmentAction.Hold, tracker.Update(new TranscriptChunk("tua luz acende o dia", 7.0)).Action);
        AlignmentDecision penult2 = tracker.Update(new TranscriptChunk("e nos guia ao", 8.2));
        Assert.Equal(AlignmentAction.Advance, penult2.Action);
        Assert.Equal(2, penult2.TargetIndex);
    }

    [Fact]
    public void Update_PenultimateAnticipation_DoesNotFireOnRepeatedMidSlidePhraseOrShortSlide()
    {
        // Slide com frase repetida no meio (mesma penúltima cláusula aparece na linha 1) -> NÃO antecipa na linha 1!
        Song repeatedPenult = new("rep-penult", "Repetida", "", [
            new Slide(0, "Te adorar ó Rei eterno\nCom todo nosso coração\nTe adorar ó Rei aqui", "Verso 1"),
            new Slide(1, "Santo és Tu Senhor", "Refrão")
        ]);

        SlideTracker tracker = new(repeatedPenult, new SlideTrackerOptions { EnableAnticipation = true, CooldownSeconds = 1.25 });
        AlignmentDecision line1 = tracker.Update(new TranscriptChunk("te adorar o rei eterno", 1.0));
        Assert.Equal(AlignmentAction.Hold, line1.Action);
        Assert.Equal(0, tracker.CurrentIndex);
    }

    [Fact]
    public void Update_BackwardOpeningFastPath_ReturnsInSingleChunkOnUniqueOpening_WithoutReopeningTailOscillation()
    {
        Song demoSong = new("demo-back", "Cântico de Demonstração", "", [
            new Slide(0, "Ao romper da nova aurora\nErgue-se a nossa voz em paz\nCada passo em Teu caminho\nForça e esperança traz", "Verso 1"),
            new Slide(1, "Mesmo quando o vento sopra\nFirme está o nosso altar\nTua luz acende o dia\nE nos guia ao caminhar", "Verso 2"),
            new Slide(2, "Toda honra e gratidão\nCantaremos sem cessar", "Refrão"),
            new Slide(3, "Tua graça nos sustenta\nE renova o nosso lar", "Refrão 2")
        ]);

        SlideTracker tracker = new(demoSong, new SlideTrackerOptions { EnableAnticipation = true, CooldownSeconds = 1.25 });

        // Avança do slide 0 para o slide 1 no fim da estrofe
        tracker.Update(new TranscriptChunk("ao romper da nova aurora ergue se a nossa voz em paz", 1.0));
        AlignmentDecision adv01 = tracker.Update(new TranscriptChunk("cada passo em teu caminho forca e esperanca", 2.5));
        Assert.Equal(AlignmentAction.Advance, adv01.Action);
        Assert.Equal(1, tracker.CurrentIndex);

        // Eco atrasado da cauda do slide 0 logo após cooldown -> NÃO pode puxar de volta ao slide 0!
        AlignmentDecision laggingTail = tracker.Update(new TranscriptChunk("forca e esperanca traz", 4.0));
        Assert.Equal(AlignmentAction.Hold, laggingTail.Action);
        Assert.Equal(1, tracker.CurrentIndex);

        // Agora o ministro RECOMEÇA o slide 0 pelas 4 primeiras palavras ("ao romper da nova") -> volta em 1 único chunk!
        AlignmentDecision fastBack = tracker.Update(new TranscriptChunk("ao romper da nova aurora", 5.5));
        Assert.Equal(AlignmentAction.Jump, fastBack.Action);
        Assert.Equal(0, fastBack.TargetIndex);
        Assert.Contains("Retorno rápido", fastBack.Reason);

        // Estando no slide 3, volta rapidamente ao início do slide 1 com apenas 4 palavras (mesmo com 1 leve variação)
        tracker.SetCurrentIndex(3, 8.0);
        tracker.ResetWindow();
        AlignmentDecision fastBack1 = tracker.Update(new TranscriptChunk("mesmo quando o vento", 10.0));
        Assert.Equal(AlignmentAction.Jump, fastBack1.Action);
        Assert.Equal(1, fastBack1.TargetIndex);

        // Caso real crítico: janela CHEIA com palavras do slide atual (slide 1) quando o cantor volta ao slide 0
        // com 6 palavras ("ao romper da nova aurora ergue se") -> DEVE voltar em 1 único chunk, sem ficar preso em Hold!
        tracker.Update(new TranscriptChunk("mesmo quando o vento sopra firme esta o nosso altar tua luz acende o dia", 12.0));
        AlignmentDecision fastBackMidWindow = tracker.Update(new TranscriptChunk("ao romper da nova aurora ergue se", 14.0));
        Assert.Equal(AlignmentAction.Jump, fastBackMidWindow.Action);
        Assert.Equal(0, fastBackMidWindow.TargetIndex);
        Assert.Contains("Retorno rápido", fastBackMidWindow.Reason);
    }

    [Theory]
    [InlineData("rios correm", 1)]
    [InlineData("nossa voz rios correm pelo", 1)]
    [InlineData("rios profundos", 0)]
    [InlineData("minha casa", 0)]
    public void NextSlide_IsAcceptedByItsFirstTwoWords(string heard, int expected)
    {
        Song song = new("1", "Teste", "",
        [
            new Slide(0, "ao romper da nova aurora ergue se a nossa voz"),
            new Slide(1, "rios correm pelo vale onde a sede terminou"),
            new Slide(2, "minha casa se alegra porque vieste morar")
        ]);
        SlideTracker tracker = new(song, new SlideTrackerOptions { EnableAnticipation = true });

        Assert.Equal(expected, tracker.Update(new TranscriptChunk(heard, 10.0)).TargetIndex);
    }

    [Fact]
    public void NextSlideFirstWords_DoNotAdvance_WhenTheyBelongToCurrentSlide()
    {
        Song song = new("1", "Teste", "",
        [
            new Slide(0, "rios correm pelo vale e trazem nova esperanca"),
            new Slide(1, "rios correm sem parar ate encontrar o mar")
        ]);
        SlideTracker tracker = new(song, new SlideTrackerOptions { EnableAnticipation = true });

        Assert.DoesNotContain("Primeiras palavras", tracker.Update(new TranscriptChunk("rios correm", 10.0)).Reason);
        Assert.Equal(0, new SlideTracker(song, new SlideTrackerOptions { EnableAnticipation = true })
            .Update(new TranscriptChunk("rios correm pelo", 10.0)).TargetIndex);
    }

    private static SlideTracker CreateBridgeTracker()
    {
        string[] slides = ["minha casa se alegra", "rios correm pelo vale", "abre todas as janelas", "deixa o vento soprar", "sobre aguas mais profundas"];
        SlideTracker tracker = new(
            new Song("1", "Teste", "", [.. slides.Select((text, i) => new Slide(i, text))]),
            new SlideTrackerOptions { EnableAnticipation = true });
        for (int i = 1; i < slides.Length; i++)
        {
            tracker.SetCurrentIndex(i, i * 5.0);
        }

        return tracker;
    }

    [Fact]
    public void RepeatedBlock_ReturnsOnFirstWordsOfRecentlySungSlide() =>
        Assert.Equal(1, CreateBridgeTracker().Update(new TranscriptChunk("rios correm", 24.0)).TargetIndex);

    [Fact]
    public void RepeatedBlock_DoesNotReturn_WhenSlideWasSungLongAgo() =>
        Assert.Equal(4, CreateBridgeTracker().Update(new TranscriptChunk("rios correm", 95.0)).TargetIndex);

    [Fact]
    public void RepeatedBlock_ConfirmsReturn_WhenSingingAlreadyMovedToTheFollowingSlide()
    {
        SlideTracker tracker = CreateBridgeTracker();

        Assert.Equal(AlignmentAction.Hold, tracker.Update(new TranscriptChunk("correm pelo", 24.0)).Action);
        Assert.Equal(AlignmentAction.Hold, tracker.Update(new TranscriptChunk("xadrez", 25.0)).Action);
        Assert.Equal(2, tracker.Update(new TranscriptChunk("todas as janelas", 26.0)).TargetIndex);
    }

    [Fact]
    public void RepeatedBlock_PrefersCopyAhead_WhenLyricsRepeatTheChorus()
    {
        string[] slides = ["rios correm pelo vale", "minha casa se alegra", "deixa o vento soprar", "rios correm pelo vale"];
        SlideTracker tracker = new(
            new Song("1", "Teste", "", [.. slides.Select((text, i) => new Slide(i, text))]),
            new SlideTrackerOptions { EnableAnticipation = true });
        tracker.SetCurrentIndex(1, 5.0);
        tracker.SetCurrentIndex(2, 10.0);

        Assert.Equal(3, tracker.Update(new TranscriptChunk("rios correm", 15.0)).TargetIndex);
    }
}
