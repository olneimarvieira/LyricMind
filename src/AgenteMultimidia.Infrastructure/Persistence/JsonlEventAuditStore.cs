using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Alignment;
using AgenteMultimidia.Core.Audit;

namespace AgenteMultimidia.Infrastructure.Persistence;

/// <summary>
/// Armazena localmente logs de transcrição e ações correlacionáveis agrupados por culto/evento
/// em arquivos NDJSON (`<eventId>.jsonl`) e avaliações pós-evento em `<eventId>.eval.json`.
/// - Nunca grava áudio, nunca transmite dados e sanitiza padrões de token/credenciais antes de gravar.
/// - Tolerante a linhas corrompidas e com retenção configurável por dias.
/// </summary>
public sealed partial class JsonlEventAuditStore : IEventAuditStore
{
    /// <summary>
    /// Subpasta exclusiva criada dentro da pasta escolhida pelo usuário, para que retenção e limpeza
    /// nunca alcancem arquivos de outros programas.
    /// </summary>
    public const string CustomDirectoryName = "LyricMind-Logs";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions EvalJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    [GeneratedRegex(@"([?&]token=)[^&\s""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex TokenQueryRegex();

    [GeneratedRegex(@"(Bearer\s+)[A-Za-z0-9\-._~+/=]+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"((?:api[_-]?key|secret|password|token)\s*[:=]\s*)[^\s,;""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(@"[^a-zA-Z0-9_\-]+", RegexOptions.Compiled)]
    private static partial Regex UnsafeFileIdCharsRegex();

    private sealed record CachedEventSummary(long Length, DateTime LastWriteUtc, EventLogSummary? Summary);

    // Linhas lidas para decidir se um arquivo é do LyricMind (evita varrer arquivos grandes de outros programas).
    private const int OwnershipProbeLines = 50;

    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<string, CachedEventSummary> _summaryCache = new(StringComparer.Ordinal);
    private readonly string _defaultStorageDirectory;

    public JsonlEventAuditStore(string? storageDirectory = null, Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        _defaultStorageDirectory = Path.GetFullPath(Path.Combine(appData, "LyricMind", "logs", "events"));
        StorageDirectory = !string.IsNullOrWhiteSpace(storageDirectory)
            ? Path.GetFullPath(storageDirectory.Trim())
            : _defaultStorageDirectory;
    }

    public string StorageDirectory { get; private set; }

    /// <summary>
    /// Permite alterar a pasta local onde os arquivos NDJSON de auditoria são salvos.
    /// Os arquivos ficam sempre na subpasta <see cref="CustomDirectoryName"/> da pasta escolhida.
    /// Quando vazio/nulo, restaura o diretório padrão (<c>%AppData%/LyricMind/logs/events</c>).
    /// </summary>
    public void SetStorageDirectory(string? customDirectory)
    {
        string target = string.IsNullOrWhiteSpace(customDirectory)
            ? _defaultStorageDirectory
            : ResolveCustomDirectory(customDirectory);

        _ioGate.Wait();
        try
        {
            if (!string.Equals(StorageDirectory, target, StringComparison.Ordinal))
            {
                StorageDirectory = target;
                _summaryCache.Clear();
            }
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private static string ResolveCustomDirectory(string customDirectory)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(customDirectory.Trim()));
        return string.Equals(Path.GetFileName(root), CustomDirectoryName, StringComparison.OrdinalIgnoreCase)
            ? root
            : Path.Combine(root, CustomDirectoryName);
    }

    /// <summary>
    /// Move para a subpasta exclusiva os logs que versões anteriores gravavam direto na pasta escolhida.
    /// Só move arquivos reconhecidos como do LyricMind e nunca sobrescreve um arquivo existente.
    /// </summary>
    public async Task<int> MigrateLegacyLogsAsync(CancellationToken cancellationToken = default)
    {
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? parent = Path.GetDirectoryName(StorageDirectory);
            if (!string.Equals(Path.GetFileName(StorageDirectory), CustomDirectoryName, StringComparison.OrdinalIgnoreCase)
                || parent is null
                || !Directory.Exists(parent))
            {
                return 0;
            }

            int moved = 0;
            foreach (string source in Directory.EnumerateFiles(parent, "*.jsonl").ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();
                string eventId = Path.GetFileNameWithoutExtension(source);
                string target = Path.Combine(StorageDirectory, Path.GetFileName(source));
                if (File.Exists(target) || !await IsOwnLogAsync(source, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                JsonSettingsStore.EnsurePrivateDirectory(StorageDirectory);
                File.Move(source, target);
                moved++;

                string sourceEval = Path.Combine(parent, $"{eventId}.eval.json");
                string targetEval = GetEvaluationPath(eventId);
                if (File.Exists(sourceEval) && !File.Exists(targetEval))
                {
                    File.Move(sourceEval, targetEval);
                }
            }

            return moved;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public static string BuildEventId(string? eventName, DateTimeOffset timestampLocal)
    {
        string datePrefix = timestampLocal.ToString("yyyy-MM-dd");
        string normalized = TextNormalizer.Normalize(eventName);
        string slug = string.IsNullOrWhiteSpace(normalized)
            ? "evento"
            : string.Join('-', normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (slug.Length > 40)
        {
            slug = slug[..40].TrimEnd('-');
        }

        return $"{datePrefix}_{slug}";
    }

    public static string SanitizeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value ?? string.Empty;
        }

        string cleaned = TokenQueryRegex().Replace(value, "$1***");
        cleaned = BearerRegex().Replace(cleaned, "$1***");
        cleaned = KeyValueSecretRegex().Replace(cleaned, "$1***");
        return cleaned;
    }

    public async Task AppendAsync(AuditLogEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string safeEventId = SanitizeFileId(entry.EventId);
        AuditLogEntry sanitized = entry with
        {
            EventId = safeEventId,
            EventName = SanitizeText(entry.EventName),
            TranscriptDelta = entry.TranscriptDelta is null ? null : SanitizeText(entry.TranscriptDelta),
            TranscriptFull = entry.TranscriptFull is null ? null : SanitizeText(entry.TranscriptFull),
            Detail = entry.Detail is null ? null : SanitizeText(entry.Detail)
        };

        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            JsonSettingsStore.EnsurePrivateDirectory(StorageDirectory);
            string path = GetEventLogPath(safeEventId);
            string line = JsonSerializer.Serialize(sanitized, JsonOptions) + Environment.NewLine;
            await File.AppendAllTextAsync(path, line, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
            {
                JsonSettingsStore.TryApplyUnixOwnerReadWrite(path);
            }
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task<IReadOnlyList<EventLogSummary>> ListEventsAsync(CancellationToken cancellationToken = default)
    {
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(StorageDirectory))
            {
                return [];
            }

            List<EventLogSummary> summaries = [];
            HashSet<string> activeFiles = new(StringComparer.Ordinal);
            foreach (string file in Directory.EnumerateFiles(StorageDirectory, "*.jsonl"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                activeFiles.Add(file);
                EventLogSummary? summary = await GetOrComputeSummaryUnsafeAsync(file, cancellationToken).ConfigureAwait(false);
                if (summary is not null)
                {
                    summaries.Add(summary);
                }
            }

            // Limpa entradas de arquivos já removidos do cache
            if (_summaryCache.Count > activeFiles.Count)
            {
                foreach (string staleKey in _summaryCache.Keys.Where(k => !activeFiles.Contains(k)).ToList())
                {
                    _summaryCache.Remove(staleKey);
                }
            }

            return summaries.OrderByDescending(s => s.LastEntryUtc).ToList();
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task<EventAuditReport> LoadReportAsync(string eventId, CancellationToken cancellationToken = default)
    {
        string safeEventId = SanitizeFileId(eventId);
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string logPath = GetEventLogPath(safeEventId);
            if (!File.Exists(logPath))
            {
                return AuditReportCalculator.BuildReport(
                    safeEventId,
                    safeEventId,
                    [],
                    new Dictionary<string, AuditEntryEvaluation>(StringComparer.Ordinal),
                    skippedCorruptedLines: 0);
            }

            (List<AuditLogEntry> entries, int skipped) = await ReadEntriesUnsafeAsync(logPath, cancellationToken).ConfigureAwait(false);
            Dictionary<string, AuditEntryEvaluation> evals = await ReadEvaluationsUnsafeAsync(GetEvaluationPath(safeEventId), cancellationToken).ConfigureAwait(false);
            string eventName = entries.Count > 0 && !string.IsNullOrWhiteSpace(entries[^1].EventName)
                ? entries[^1].EventName
                : safeEventId;

            return AuditReportCalculator.BuildReport(safeEventId, eventName, entries, evals, skipped);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task SaveEvaluationAsync(string eventId, AuditEntryEvaluation evaluation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evaluation);
        string safeEventId = SanitizeFileId(eventId);
        AuditEntryEvaluation sanitized = evaluation with
        {
            Note = evaluation.Note is null ? null : SanitizeText(evaluation.Note)
        };

        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            JsonSettingsStore.EnsurePrivateDirectory(StorageDirectory);
            string evalPath = GetEvaluationPath(safeEventId);
            Dictionary<string, AuditEntryEvaluation> evals = await ReadEvaluationsUnsafeAsync(
                evalPath,
                cancellationToken,
                preserveCorrupted: true).ConfigureAwait(false);

            if (sanitized.Verdict == AuditVerdict.Unreviewed)
            {
                evals.Remove(sanitized.EntryId);
            }
            else
            {
                evals[sanitized.EntryId] = sanitized;
            }

            string json = JsonSerializer.Serialize(evals.Values.OrderBy(e => e.EvaluatedAtUtc).ToList(), EvalJsonOptions);
            await JsonSettingsStore.WriteAtomicallyAsync(
                evalPath,
                stream => stream.WriteAsync(Encoding.UTF8.GetBytes(json), cancellationToken).AsTask()).ConfigureAwait(false);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task<int> PruneExpiredEventsAsync(int retentionDays, CancellationToken cancellationToken = default)
    {
        int clampedDays = Math.Clamp(retentionDays, 1, 365);
        DateTimeOffset cutoff = _clock().AddDays(-clampedDays);

        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(StorageDirectory))
            {
                return 0;
            }

            int deleted = 0;
            foreach (string file in Directory.EnumerateFiles(StorageDirectory, "*.jsonl").ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();
                string eventId = Path.GetFileNameWithoutExtension(file);
                EventLogSummary? summary = await GetOrComputeSummaryUnsafeAsync(file, cancellationToken).ConfigureAwait(false);

                // Sem nenhum registro do LyricMind, o arquivo pode ser de outro programa: nunca apaga.
                if (summary is not null && summary.LastEntryUtc < cutoff)
                {
                    File.Delete(file);
                    _summaryCache.Remove(file);
                    string evalPath = GetEvaluationPath(eventId);
                    if (File.Exists(evalPath))
                    {
                        File.Delete(evalPath);
                    }

                    deleted++;
                }
            }

            return deleted;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task DeleteEventAsync(string eventId, CancellationToken cancellationToken = default)
    {
        string safeEventId = SanitizeFileId(eventId);
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string logPath = GetEventLogPath(safeEventId);
            if (File.Exists(logPath))
            {
                File.Delete(logPath);
                _summaryCache.Remove(logPath);
            }

            string evalPath = GetEvaluationPath(safeEventId);
            if (File.Exists(evalPath))
            {
                File.Delete(evalPath);
            }
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task<int> DeleteAllEventsAsync(CancellationToken cancellationToken = default)
    {
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(StorageDirectory))
            {
                _summaryCache.Clear();
                return 0;
            }

            int deleted = 0;
            foreach (string file in Directory.EnumerateFiles(StorageDirectory, "*.jsonl").ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await IsOwnLogAsync(file, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                File.Delete(file);
                deleted++;

                string evalFile = GetEvaluationPath(Path.GetFileNameWithoutExtension(file));
                if (File.Exists(evalFile))
                {
                    File.Delete(evalFile);
                }
            }

            _summaryCache.Clear();
            return deleted;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private string GetEventLogPath(string safeEventId) =>
        EnsureWithinStorageDirectory(Path.Combine(StorageDirectory, $"{safeEventId}.jsonl"));

    private string GetEvaluationPath(string safeEventId) =>
        EnsureWithinStorageDirectory(Path.Combine(StorageDirectory, $"{safeEventId}.eval.json"));

    private string EnsureWithinStorageDirectory(string candidatePath)
    {
        string fullCandidate = Path.GetFullPath(candidatePath);
        string root = StorageDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!fullCandidate.StartsWith(root, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Caminho de auditoria fora do diretório permitido.");
        }

        return fullCandidate;
    }

    private static string SanitizeFileId(string raw)
    {
        string normalized = TextNormalizer.Normalize(raw);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return "evento";
        }

        string safe = UnsafeFileIdCharsRegex().Replace(raw.Trim(), "_").Trim('_');
        return string.IsNullOrWhiteSpace(safe) ? "evento" : safe;
    }

    /// <summary>
    /// Interpreta uma linha como registro do LyricMind; devolve <c>null</c> se estiver corrompida ou for de outro programa.
    /// </summary>
    private static AuditLogEntry? TryParseEntry(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        try
        {
            AuditLogEntry? entry = JsonSerializer.Deserialize<AuditLogEntry>(line, JsonOptions);
            return entry is not null && IsOwnEntry(entry) ? entry : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsOwnEntry(AuditLogEntry entry) =>
        !string.IsNullOrWhiteSpace(entry.EntryId)
        && !string.IsNullOrWhiteSpace(entry.EventId)
        && !string.IsNullOrWhiteSpace(entry.SessionId)
        && entry.TimestampUtc != default;

    private static async Task<bool> IsOwnLogAsync(string filePath, CancellationToken cancellationToken)
    {
        using StreamReader reader = new(filePath, Encoding.UTF8);
        for (int i = 0; i < OwnershipProbeLines; i++)
        {
            string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                return false;
            }

            if (TryParseEntry(line) is not null)
            {
                return true;
            }
        }

        return false;
    }

    private async Task<EventLogSummary?> GetOrComputeSummaryUnsafeAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        FileInfo info = new(filePath);
        if (!info.Exists)
        {
            _summaryCache.Remove(filePath);
            return null;
        }

        long length = info.Length;
        DateTime lastWrite = info.LastWriteTimeUtc;
        if (_summaryCache.TryGetValue(filePath, out CachedEventSummary? cached)
            && cached.Length == length
            && cached.LastWriteUtc == lastWrite)
        {
            return cached.Summary;
        }

        string eventId = Path.GetFileNameWithoutExtension(filePath);
        (List<AuditLogEntry> entries, _) = await ReadEntriesUnsafeAsync(filePath, cancellationToken).ConfigureAwait(false);
        EventLogSummary? summary = null;
        if (entries.Count > 0)
        {
            string name = entries[^1].EventName;
            DateTimeOffset first = entries.Min(e => e.TimestampUtc);
            DateTimeOffset last = entries.Max(e => e.TimestampUtc);
            int sessions = entries.Select(e => e.SessionId).Distinct(StringComparer.Ordinal).Count();
            summary = new EventLogSummary(eventId, string.IsNullOrWhiteSpace(name) ? eventId : name, first, last, entries.Count(e => e.Kind != AuditEventKind.WindowTrace), sessions);
        }

        _summaryCache[filePath] = new CachedEventSummary(length, lastWrite, summary);
        return summary;
    }

    private static async Task<(List<AuditLogEntry> Entries, int SkippedCorrupted)> ReadEntriesUnsafeAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        List<AuditLogEntry> entries = [];
        int skipped = 0;

        using StreamReader reader = new(filePath, Encoding.UTF8);
        string? line;
        while ((line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (TryParseEntry(line) is { } entry)
            {
                entries.Add(entry);
            }
            else
            {
                skipped++;
            }
        }

        return (entries, skipped);
    }

    private static async Task<Dictionary<string, AuditEntryEvaluation>> ReadEvaluationsUnsafeAsync(
        string evalPath,
        CancellationToken cancellationToken,
        bool preserveCorrupted = false)
    {
        Dictionary<string, AuditEntryEvaluation> result = new(StringComparer.Ordinal);
        if (!File.Exists(evalPath))
        {
            return result;
        }

        try
        {
            string json = await File.ReadAllTextAsync(evalPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            List<AuditEntryEvaluation>? list = JsonSerializer.Deserialize<List<AuditEntryEvaluation>>(json, EvalJsonOptions);
            if (list is not null)
            {
                foreach (AuditEntryEvaluation eval in list)
                {
                    if (!string.IsNullOrWhiteSpace(eval.EntryId))
                    {
                        result[eval.EntryId] = eval;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Avaliações corrompidas não derrubam o relatório; antes de regravar, guarda o original.
            if (preserveCorrupted)
            {
                File.Move(evalPath, $"{evalPath}.corrompido-{DateTime.UtcNow:yyyyMMddHHmmss}", overwrite: true);
            }
        }
        catch (IOException) when (!preserveCorrupted)
        {
            // Leitura indisponível: o relatório continua sem avaliações.
        }

        return result;
    }
}
