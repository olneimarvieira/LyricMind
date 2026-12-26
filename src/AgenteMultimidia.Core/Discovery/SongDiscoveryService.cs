using System.Collections.Concurrent;
using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Alignment;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Discovery;

public enum SongDiscoveryStatus
{
    /// <summary>O trecho pertence à música já carregada.</summary>
    AlreadyLoaded,
    NotFound,

    /// <summary>Há uma boa candidata, mas ela precisa ser confirmada por outro trecho.</summary>
    NeedsConfirmation,

    /// <summary>Músicas diferentes combinam com o trecho: a escolha fica com o operador.</summary>
    Ambiguous,
    Found
}

public sealed record SongDiscoveryResult(
    SongDiscoveryStatus Status,
    MatchCandidate? Match = null,
    IReadOnlyList<MatchCandidate>? Alternatives = null)
{
    public string Reason { get; init; } = string.Empty;
    public IReadOnlyList<string> Queries { get; init; } = [];

    /// <summary>Todas as músicas comparadas, da mais à menos parecida.</summary>
    public IReadOnlyList<MatchCandidate> Candidates { get; init; } = [];
}

/// <summary>
/// Descobre qual música está sendo cantada: pesquisa trechos curtos da transcrição na base de letras e só aceita
/// uma candidata depois de comparar o trecho com a letra completa.
/// <see cref="Observe"/> é leve e decide quando vale a pena tentar; <see cref="IdentifyAsync"/> faz as consultas
/// e deve ter uma única execução por vez.
/// </summary>
public sealed class SongDiscoveryService(ISongLibrary library)
{
    private const int MinEvidenceWords = 6;
    private const int MinContentWords = 3;
    private const int MaxBufferedWords = 14;
    private const int MinFullTextWords = 7;
    private const int MinNewWordsPerAttempt = 3;
    private const int MaxCandidates = 15;
    private const int MaxCachedSongs = 200;
    private const int StrongMatchWords = 8;
    private const int MaxRememberedAttempts = 5;
    private const double AudioWindowSeconds = 4.0;
    private const int MaxRestatedWords = 4;

    private static readonly HashSet<string> FillerWords = new(StringComparer.Ordinal) { "amem", "obrigado" };

    private readonly ISongLibrary _library = library ?? throw new ArgumentNullException(nameof(library));
    private readonly ConcurrentDictionary<string, Song> _songCache = new(StringComparer.Ordinal);
    private readonly List<string> _recentWords = [];
    private double _lastTimestampSeconds = -1e9;
    private double _nextAttemptSeconds = -1e9;
    private int _newWords;
    private double _ignoreFullTextUntilSeconds = -1e9;

    // Indícios dos últimos trechos. `_generation` impede que uma busca iniciada antes da limpeza os grave de volta.
    private readonly object _cluesLock = new();
    private readonly Queue<(string[] SongIds, string Title, double Score)> _clues = new();
    private int _generation;

    public double AttemptIntervalSeconds { get; set; } = 3.0;

    /// <summary>Pausa no canto a partir da qual as palavras anteriores deixam de valer como evidência.</summary>
    public double EvidenceGapSeconds { get; set; } = 8.0;

    public double LoadedSongScore { get; set; } = 0.60;
    public double MinScore { get; set; } = 0.72;
    public double StrongScore { get; set; } = 0.86;

    /// <summary>Nota a partir da qual um trecho distorcido ainda conta como indício.</summary>
    public double MinPartialScore { get; set; } = 0.55;

    /// <summary>Soma das notas dos indícios da mesma música para aceitá-la: exige ao menos dois trechos.</summary>
    public double MinAccumulatedScore { get; set; } = 1.25;
    public double MinAdvantageOverLoaded { get; set; } = 0.15;
    public double AmbiguityMargin { get; set; } = 0.08;

    public void Reset()
    {
        ClearEvidence();
        _songCache.Clear();
        _ignoreFullTextUntilSeconds = -1e9;
        _lastTimestampSeconds = -1e9;
        _nextAttemptSeconds = -1e9;
    }

    /// <summary>Descarta o que foi ouvido até aqui (ex.: a fala virou referência bíblica).</summary>
    public void ClearEvidence()
    {
        _recentWords.Clear();
        _newWords = 0;
        lock (_cluesLock)
        {
            _generation++;
            _clues.Clear();
        }
    }

    /// <summary>
    /// A música carregada mudou: descarta o que foi ouvido e, enquanto a janela de áudio ainda tiver a música
    /// anterior, usa só as palavras novas.
    /// </summary>
    public void NotifySongChanged()
    {
        ClearEvidence();
        _ignoreFullTextUntilSeconds = _lastTimestampSeconds + AudioWindowSeconds;
    }

    private void ClearClues(int generation)
    {
        lock (_cluesLock)
        {
            if (generation == _generation)
            {
                _clues.Clear();
            }
        }
    }

    private string[] GetRememberedIds(int generation)
    {
        lock (_cluesLock)
        {
            return generation == _generation ? [.. _clues.SelectMany(c => c.SongIds).Distinct(StringComparer.Ordinal)] : [];
        }
    }

    /// <summary>Guarda o trecho e diz se os indícios já bastam para a música que ele aponta.</summary>
    private bool RememberAttempt(int generation, IReadOnlyList<Song> songs, double score = 0.0)
    {
        lock (_cluesLock)
        {
            if (generation != _generation)
            {
                return false;
            }

            // Pelo título, porque a mesma música costuma ter mais de um cadastro e a melhor nota alterna entre eles.
            string title = songs.Count == 1 ? TextNormalizer.Normalize(songs[0].Title) : string.Empty;
            _clues.Enqueue(([.. songs.Select(s => s.Id)], title, score));
            while (_clues.Count > MaxRememberedAttempts)
            {
                _clues.Dequeue();
            }

            return songs.Count == 1 && _clues.Where(c => c.Title == title).Sum(c => c.Score) >= MinAccumulatedScore;
        }
    }

    public void PostponeAttempts(double seconds) => _nextAttemptSeconds = _lastTimestampSeconds + seconds;

    /// <summary>
    /// Registra um trecho transcrito e devolve o texto a identificar quando há palavras novas suficientes; senão, <c>null</c>.
    /// </summary>
    public string? Observe(string? fullText, string? deltaText, double timestampSeconds)
    {
        if (timestampSeconds < _lastTimestampSeconds)
        {
            // O relógio voltou (áudio de teste reposicionado).
            ClearEvidence();
            _nextAttemptSeconds = -1e9;
            _ignoreFullTextUntilSeconds = -1e9;
        }
        else if (timestampSeconds - _lastTimestampSeconds > EvidenceGapSeconds)
        {
            ClearEvidence();
        }

        _lastTimestampSeconds = timestampSeconds;
        AddWords(SplitWords(deltaText));

        if (_newWords < MinNewWordsPerAttempt || timestampSeconds < _nextAttemptSeconds)
        {
            return null;
        }

        // A janela completa do Whisper é mais coerente que a soma dos deltas; o acumulado cobre canto lento.
        string[] window = timestampSeconds < _ignoreFullTextUntilSeconds ? [] : SplitWords(fullText);
        string evidence = string.Join(' ', window.Length >= MinFullTextWords ? window : [.. _recentWords]);
        string[] tokens = TextNormalizer.Tokenize(evidence);
        if (tokens.Length < MinEvidenceWords
            || tokens.Where(t => t.Length >= 4).Distinct(StringComparer.Ordinal).Count() < MinContentWords)
        {
            return null;
        }

        _newWords = 0;
        _nextAttemptSeconds = timestampSeconds + AttemptIntervalSeconds;
        return evidence;
    }

    public async Task<SongDiscoveryResult> IdentifyAsync(
        string evidence,
        Song? loadedSong,
        CancellationToken cancellationToken = default)
    {
        int generation = Volatile.Read(ref _generation);
        List<string> queries = [];
        List<MatchCandidate> ranked = [];
        double loadedScore = loadedSong is null ? 0.0 : ScoreAgainstLyrics(evidence, loadedSong);
        if (loadedScore >= LoadedSongScore)
        {
            return Finish(SongDiscoveryStatus.AlreadyLoaded, $"trecho combina {loadedScore:P0} com a música carregada", clear: true);
        }

        Dictionary<string, int> hits = await SearchCandidateIdsAsync(evidence, queries, cancellationToken).ConfigureAwait(false);

        // Ordenação estável: em empate, mantém a ordem devolvida pela pesquisa.
        List<string> songIds = [.. hits.Keys.OrderByDescending(id => hits[id])];

        // Quem apareceu nos trechos anteriores continua sendo comparado, mesmo que a pesquisa deste trecho falhe.
        string[] remembered = GetRememberedIds(generation);
        foreach (string id in remembered.Union(songIds.Take(MaxCandidates)))
        {
            Song? song = await GetSongCachedAsync(id, cancellationToken).ConfigureAwait(false);
            if (song is not null)
            {
                ranked.Add(new MatchCandidate(song, Math.Round(ScoreAgainstLyrics(evidence, song), 4), 0));
            }
        }

        ranked = [.. ranked.OrderByDescending(c => c.Score)];
        if (ranked.Count == 0)
        {
            RememberAttempt(generation, []);
            return Finish(SongDiscoveryStatus.NotFound, "a pesquisa não devolveu nenhuma música");
        }

        MatchCandidate best = ranked[0];
        if (string.Equals(best.Song.Id, loadedSong?.Id, StringComparison.Ordinal) && best.Score >= MinPartialScore)
        {
            return Finish(SongDiscoveryStatus.AlreadyLoaded, "a melhor candidata já está carregada", clear: true);
        }

        string bestTitle = TextNormalizer.Normalize(best.Song.Title);
        bool beatsLoaded = best.Score >= loadedScore + MinAdvantageOverLoaded;
        if (best.Score >= MinScore && beatsLoaded)
        {
            // Cadastros repetidos da mesma música não são dúvida; títulos diferentes com nota parecida são.
            List<MatchCandidate> close = [.. ranked.Where(c => c.Score >= MinScore && c.Score > best.Score - AmbiguityMargin)];
            if (close.Any(c => TextNormalizer.Normalize(c.Song.Title) != bestTitle))
            {
                RememberAttempt(generation, [.. close.Select(c => c.Song)]);
                return Finish(SongDiscoveryStatus.Ambiguous, "mais de uma música combina com o trecho", alternatives: close);
            }

            // Se uma música não comparada apareceu em tantas pesquisas quanto esta, pode ser igual: exige confirmação.
            if (best.Score >= StrongScore
                && TextNormalizer.Tokenize(evidence).Length >= StrongMatchWords
                && songIds.Skip(MaxCandidates).All(id => hits[id] < hits.GetValueOrDefault(best.Song.Id)))
            {
                return Finish(SongDiscoveryStatus.Found, "trecho longo e muito parecido", Locate(best), clear: true);
            }
        }

        // Um trecho mal transcrito vale como indício só quando aponta para uma única música.
        double rival = ranked
            .Where(c => TextNormalizer.Normalize(c.Song.Title) != bestTitle)
            .Select(c => c.Score)
            .Append(loadedScore)
            .Max();
        if (best.Score < MinPartialScore || best.Score - rival < MinAdvantageOverLoaded)
        {
            // Mantém os indícios anteriores: um trecho ruim no meio do canto não apaga os bons.
            RememberAttempt(generation, []);
            return Finish(SongDiscoveryStatus.NotFound, best.Score < MinPartialScore
                ? $"a mais parecida, “{best.Song.Title}”, chegou só a {best.Score:P0}"
                : $"“{best.Song.Title}” ({best.Score:P0}) não se destaca das outras");
        }

        if (RememberAttempt(generation, [best.Song], best.Score))
        {
            return Finish(SongDiscoveryStatus.Found, "confirmada por mais de um trecho", Locate(best), clear: true);
        }

        return Finish(SongDiscoveryStatus.NeedsConfirmation, "aguardando outro trecho que confirme", Locate(best));

        MatchCandidate Locate(MatchCandidate c) => c with { MatchedSlideIndex = FindCurrentSlide(evidence, c.Song) };

        SongDiscoveryResult Finish(
            SongDiscoveryStatus status,
            string reason,
            MatchCandidate? match = null,
            IReadOnlyList<MatchCandidate>? alternatives = null,
            bool clear = false)
        {
            if (clear)
            {
                ClearClues(generation);
            }

            return new SongDiscoveryResult(status, match, alternatives)
            {
                Reason = reason,
                Queries = queries,
                Candidates = ranked
            };
        }
    }

    // Canto lento chega em pedaços refeitos ("pra dizer", "pra dizerem", "pra dizer então") e com "Amém" inventado
    // nas pausas. Somados como estão, eles não se parecem com letra nenhuma.
    private void AddWords(string[] words)
    {
        if (words.All(w => FillerWords.Contains(TextNormalizer.Normalize(w))))
        {
            return;
        }

        string first = TextNormalizer.Normalize(words[0]);
        for (int i = Math.Max(0, _recentWords.Count - MaxRestatedWords); i < _recentWords.Count; i++)
        {
            if (TextNormalizer.TokenFuzzySimilarity(TextNormalizer.Normalize(_recentWords[i]), first) >= 0.85)
            {
                // O trecho recomeça daqui: a versão nova substitui a anterior.
                _recentWords.RemoveRange(i, _recentWords.Count - i);
                break;
            }
        }

        _recentWords.AddRange(words);
        _newWords += words.Length;
        if (_recentWords.Count > MaxBufferedWords)
        {
            _recentWords.RemoveRange(0, _recentWords.Count - MaxBufferedWords);
        }
    }

    /// <summary>
    /// Trechos de 3 e 2 palavras para pesquisar, do mais ao menos distintivo. São muitos e curtos porque uma única
    /// palavra mal transcrita ou uma quebra de linha na letra bastaria para a pesquisa de uma frase longa não achar nada.
    /// </summary>
    public static IReadOnlyList<string> BuildQueries(string evidence)
    {
        string[] words = SplitWords(evidence);
        List<string> queries = [.. PickWindows(words, size: 3, count: 5), .. PickWindows(words, size: 2, count: 3)];
        return [.. queries.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static IEnumerable<string> PickWindows(string[] words, int size, int count)
    {
        List<int> chosen = [];
        IEnumerable<int> starts = Enumerable
            .Range(0, Math.Max(0, words.Length - size + 1))
            .OrderByDescending(start => WindowWeight(words.AsSpan(start, size)));
        foreach (int start in starts)
        {
            if (chosen.Count == count)
            {
                break;
            }

            if (chosen.All(c => Math.Abs(c - start) >= 2))
            {
                chosen.Add(start);
            }
        }

        return chosen.Select(start => string.Join(' ', words.Skip(start).Take(size).Select(TrimPunctuation)));
    }

    private static int WindowWeight(ReadOnlySpan<string> window)
    {
        int weight = 0;
        for (int i = 0; i < window.Length; i++)
        {
            string word = TrimPunctuation(window[i]);
            weight += word.Length >= 4 ? word.Length : 0;

            // "bem-vindo" e "bem vindo" não se encontram na pesquisa.
            if (word.Contains('-', StringComparison.Ordinal))
            {
                weight -= 4;
            }

            // Pontuação no meio costuma marcar troca de verso, onde a letra cadastrada tem quebra de linha.
            if (i < window.Length - 1 && char.IsPunctuation(window[i][^1]))
            {
                weight -= 6;
            }
        }

        return weight;
    }

    private async Task<Dictionary<string, int>> SearchCandidateIdsAsync(string evidence, List<string> sentQueries, CancellationToken cancellationToken)
    {
        Dictionary<string, int> hits = new(StringComparer.Ordinal);
        foreach (string query in BuildQueries(evidence))
        {
            sentQueries.Add(query);
            foreach (Song found in await _library.FindSongsByLyricsAsync(query, cancellationToken).ConfigureAwait(false))
            {
                hits[found.Id] = hits.GetValueOrDefault(found.Id) + 1;
            }

            if (hits.Values.Any(count => count >= 3))
            {
                break;
            }
        }

        return hits;
    }

    private async Task<Song?> GetSongCachedAsync(string songId, CancellationToken cancellationToken)
    {
        if (_songCache.TryGetValue(songId, out Song? cached))
        {
            return cached;
        }

        Song? song = await _library.GetSongAsync(songId, cancellationToken).ConfigureAwait(false);
        if (song is null || song.Items.Count == 0)
        {
            return null;
        }

        if (_songCache.Count >= MaxCachedSongs)
        {
            _songCache.Clear();
        }

        _songCache[songId] = song;
        return song;
    }

    // Compara com a letra inteira, e não slide a slide, porque o trecho pode atravessar a troca de slide.
    private static double ScoreAgainstLyrics(string evidence, Song song) =>
        TextNormalizer.PartialSimilarity(evidence, string.Join(' ', song.Items.Select(s => s.Text)));

    // As últimas palavras indicam onde o canto está agora.
    private static int FindCurrentSlide(string evidence, Song song)
    {
        string tail = string.Join(' ', TextNormalizer.Tokenize(evidence).TakeLast(5));
        int titleIndex = TitleSlide.FindIndex(song);
        Song sung = new(song.Id, song.Title, song.Artist, [.. song.Items.Where(s => s.Index != titleIndex)]);
        return new SongIdentifier([sung]).Identify(tail, minWords: 1, minScore: 0.0).FirstOrDefault()?.MatchedSlideIndex ?? 0;
    }

    private static string[] SplitWords(string? text) =>
        [.. (text ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Any(char.IsLetterOrDigit))];

    private static string TrimPunctuation(string word)
    {
        int start = 0;
        int end = word.Length;
        while (start < end && !char.IsLetterOrDigit(word[start]))
        {
            start++;
        }

        while (end > start && !char.IsLetterOrDigit(word[end - 1]))
        {
            end--;
        }

        return word[start..end];
    }
}
