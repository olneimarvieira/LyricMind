using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Alignment;

public sealed record SlideTrackerOptions
{
    public int WindowWords { get; init; } = 18;
    public int TailWords { get; init; } = 3;
    public int ShortRecentWords { get; init; } = 4;
    public int LongRecentWords { get; init; } = 8;
    public bool EnableAnticipation { get; init; }
    public double MinConfidence { get; init; } = 0.64;
    public double AnticipationConfidence { get; init; } = 0.72;
    public double ExactAdvanceConfidence { get; init; } = 0.74;
    public double JumpConfidence { get; init; } = 0.80;
    public double CooldownSeconds { get; init; } = 1.6;
    public double CurrentSlideBias { get; init; } = 0.08;
    public double NextSlideBias { get; init; } = 0.10;
    public double SectionJumpBias { get; init; } = 0.05;
}

/// <summary>
/// Alinhador em tempo real para passagem automática de slides (P0).
/// Inclui antecipação nas últimas palavras, avaliação combinada de cauda curta (4) e longa (8),
/// pulo estrutural para refrão/ponte, cooldown anti-tremor e HOLD em falas espontâneas.
/// </summary>
public sealed class SlideTracker
{
    private readonly Song _song;
    private readonly SlideTrackerOptions _options;
    private readonly Queue<string> _window = new();
    private readonly Dictionary<int, string[]> _slideTokens = [];
    private double _lastChangeSeconds = -1e9;

    public SlideTracker(Song song, SlideTrackerOptions? options = null, int startIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(song);
        if (song.Items.Count == 0)
        {
            throw new ArgumentException("A música precisa ter pelo menos um slide.", nameof(song));
        }

        _song = song;
        _options = options ?? new SlideTrackerOptions();
        CurrentIndex = Math.Clamp(startIndex, 0, song.Items.Count - 1);

        foreach (Slide slide in song.Items)
        {
            _slideTokens[slide.Index] = TextNormalizer.Tokenize(slide.Text);
        }
    }

    public int CurrentIndex { get; private set; }
    public Song Song => _song;

    public void SetCurrentIndex(int index, double? timestampSeconds = null)
    {
        CurrentIndex = Math.Clamp(index, 0, _song.Items.Count - 1);
        if (timestampSeconds.HasValue)
        {
            _lastChangeSeconds = timestampSeconds.Value;
        }
    }

    public void ResetWindow() => _window.Clear();

    public AlignmentDecision Update(TranscriptChunk chunk)
    {
        string[] newWords = TextNormalizer.Tokenize(chunk.Text);
        if (newWords.Length == 0)
        {
            return new AlignmentDecision(AlignmentAction.Hold, CurrentIndex, CurrentIndex, 0.0, "Trecho vazio");
        }

        foreach (string word in newWords)
        {
            _window.Enqueue(word);
            while (_window.Count > _options.WindowWords)
            {
                _window.Dequeue();
            }
        }

        if ((chunk.TimestampSeconds - _lastChangeSeconds) < _options.CooldownSeconds)
        {
            return new AlignmentDecision(AlignmentAction.Hold, CurrentIndex, CurrentIndex, 0.0, "Em cooldown após troca recente");
        }

        string[] windowWords = [.. _window];

        // 1. Antecipação pelo fim do slide atual (opcional — desligada no Modo Exato padrão)
        bool hasNext = CurrentIndex + 1 < _song.Items.Count;
        if (hasNext && _options.EnableAnticipation)
        {
            double antScore = ComputeAnticipationScore(windowWords);
            if (antScore >= _options.AnticipationConfidence)
            {
                int previous = CurrentIndex;
                CurrentIndex = previous + 1;
                _lastChangeSeconds = chunk.TimestampSeconds;
                return new AlignmentDecision(
                    AlignmentAction.Advance,
                    previous,
                    CurrentIndex,
                    Math.Round(antScore, 4),
                    $"Antecipação no fim do slide {previous}");
            }
        }

        // 2. Pontuação combinando cauda longa (8) e cauda curta (4) para responder rápido a transições
        Dictionary<int, double> scores = ScoreSlides(windowWords);
        KeyValuePair<int, double> best = scores.MaxBy(kv => kv.Value);
        double currentScore = scores[CurrentIndex];

        // No Modo Exato, se o cantor terminou a última linha do slide atual com alta confiança,
        // avança somente quando a frase inteira foi concluída (sem antecipar antes de terminar).
        if (hasNext && !_options.EnableAnticipation && windowWords.Length >= 3)
        {
            double exactTail = ComputeAnticipationScore(windowWords);
            if (exactTail >= 0.86)
            {
                int previous = CurrentIndex;
                CurrentIndex = previous + 1;
                _lastChangeSeconds = chunk.TimestampSeconds;
                return new AlignmentDecision(
                    AlignmentAction.Advance,
                    previous,
                    CurrentIndex,
                    Math.Round(exactTail, 4),
                    $"Fim exato do slide {previous} concluído",
                    scores);
            }
        }

        if (best.Value < _options.MinConfidence)
        {
            return new AlignmentDecision(
                AlignmentAction.Hold,
                CurrentIndex,
                CurrentIndex,
                best.Value,
                "Confiança baixa (possível espontâneo/ministração)",
                scores);
        }

        if (best.Key == CurrentIndex)
        {
            return new AlignmentDecision(
                AlignmentAction.Hold,
                CurrentIndex,
                CurrentIndex,
                best.Value,
                "Permanece no slide atual",
                scores);
        }

        // 3. Avanço direto para o próximo slide (exige margem clara sobre o slide atual no modo exato)
        double minNextScore = _options.EnableAnticipation ? _options.MinConfidence : _options.ExactAdvanceConfidence;
        double minNextMargin = _options.EnableAnticipation ? 0.0 : 0.06;
        if (best.Key == CurrentIndex + 1 && best.Value >= minNextScore && (best.Value - currentScore) >= minNextMargin)
        {
            int previous = CurrentIndex;
            CurrentIndex = best.Key;
            _lastChangeSeconds = chunk.TimestampSeconds;
            return new AlignmentDecision(
                AlignmentAction.Advance,
                previous,
                CurrentIndex,
                best.Value,
                "Início do próximo slide detectado",
                scores);
        }

        // 4. Pulo não-linear (ex.: volta ao refrão ou início)
        if (best.Value >= _options.JumpConfidence && (best.Value - currentScore) >= 0.08)
        {
            int previous = CurrentIndex;
            CurrentIndex = best.Key;
            _lastChangeSeconds = chunk.TimestampSeconds;
            return new AlignmentDecision(
                AlignmentAction.Jump,
                previous,
                CurrentIndex,
                best.Value,
                $"Pulo estrutural para o slide {best.Key}",
                scores);
        }

        return new AlignmentDecision(
            AlignmentAction.Hold,
            CurrentIndex,
            CurrentIndex,
            best.Value,
            "Diferença insuficiente para trocar de slide",
            scores);
    }

    private double ComputeAnticipationScore(string[] windowWords)
    {
        if (!_slideTokens.TryGetValue(CurrentIndex, out string[]? currentTokens)
            || currentTokens.Length == 0
            || windowWords.Length < 2)
        {
            return 0.0;
        }

        int tailLen = Math.Min(_options.TailWords, Math.Min(currentTokens.Length, windowWords.Length));
        string slideTail = string.Join(' ', currentTokens[^tailLen..]);
        string spokenTail = string.Join(' ', windowWords[^tailLen..]);
        return TextNormalizer.SimilarityRatio(spokenTail, slideTail);
    }

    private Dictionary<int, double> ScoreSlides(string[] windowWords)
    {
        int longLen = Math.Min(_options.LongRecentWords, windowWords.Length);
        string longText = string.Join(' ', windowWords[^longLen..]);

        string? shortText = null;
        if (windowWords.Length >= 3)
        {
            int shortLen = Math.Min(_options.ShortRecentWords, windowWords.Length);
            if (shortLen < longLen)
            {
                shortText = string.Join(' ', windowWords[^shortLen..]);
            }
        }

        Dictionary<int, double> scores = new(_song.Items.Count);
        foreach (Slide slide in _song.Items)
        {
            double baseScore = TextNormalizer.PartialSimilarity(longText, slide.Text);
            if (shortText is not null)
            {
                double shortScore = TextNormalizer.PartialSimilarity(shortText, slide.Text);
                // Leve desconto de 0.03 na cauda curta para evitar falsos positivos em 3 palavras genéricas
                baseScore = Math.Max(baseScore, shortScore - 0.03);
            }

            double bias = slide.Index == CurrentIndex
                ? _options.CurrentSlideBias
                : slide.Index == CurrentIndex + 1
                    ? _options.NextSlideBias
                    : slide.IsChorusLike
                        ? _options.SectionJumpBias
                        : 0.0;

            scores[slide.Index] = Math.Round(Math.Clamp(baseScore + bias, 0.0, 1.0), 4);
        }

        return scores;
    }
}
