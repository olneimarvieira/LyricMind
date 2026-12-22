using System.Globalization;
using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Alignment;
using Microsoft.Data.Sqlite;

namespace AgenteMultimidia.Infrastructure.Persistence;

/// <summary>
/// Banco de dados local embarcado em SQLite (<c>%AppData%/LyricMind/lyricmind.db</c>) em modo WAL
/// com permissões restritas (<c>0700</c>/<c>0600</c> em sistemas Unix/macOS).
/// Armazena a memória incremental de transições de slides por música para acelerar retornos
/// frequentes da igreja (Refrão, Ponte, Início, Repetição de final) com 5 travas determinísticas.
/// </summary>
public sealed class SqliteSongTransitionStore : ISongTransitionMemoryStore
{
    private readonly SemaphoreSlim _dbGate = new(1, 1);
    private readonly string _connectionString;
    private bool _schemaInitialized;

    public SqliteSongTransitionStore(string? databasePath = null)
    {
        if (!string.IsNullOrWhiteSpace(databasePath))
        {
            DatabasePath = Path.GetFullPath(databasePath);
        }
        else
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            DatabasePath = Path.Combine(appData, "LyricMind", "lyricmind.db");
        }

        SqliteConnectionStringBuilder csb = new()
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        };
        _connectionString = csb.ToString();
    }

    public string DatabasePath { get; }

    public async Task<IReadOnlyDictionary<(int FromIndex, int ToIndex), double>> GetTransitionPriorsAsync(
        string songSignature,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(songSignature))
        {
            return new Dictionary<(int, int), double>();
        }

        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(DatabasePath))
            {
                return new Dictionary<(int, int), double>();
            }

            await using SqliteConnection conn = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT from_slide, to_slide, auto_hits, manual_hits, penalties, last_seen_utc
                FROM song_transitions
                WHERE song_signature = $sig;
                """;
            cmd.Parameters.AddWithValue("$sig", songSignature);

            DateTimeOffset referenceNow = nowUtc ?? DateTimeOffset.UtcNow;
            Dictionary<(int, int), double> result = [];
            await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                int from = reader.GetInt32(0);
                int to = reader.GetInt32(1);
                double autoHits = reader.GetDouble(2);
                double manualHits = reader.GetDouble(3);
                double penalties = reader.GetDouble(4);
                string lastSeenRaw = reader.GetString(5);

                DateTimeOffset lastSeen = DateTimeOffset.TryParse(
                    lastSeenRaw,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out DateTimeOffset parsed)
                    ? parsed
                    : referenceNow;

                double bonus = SongTransitionWeights.ComputeDecayedBonus(
                    autoHits,
                    manualHits,
                    penalties,
                    lastSeen,
                    referenceNow);

                if (bonus > 0.0)
                {
                    result[(from, to)] = bonus;
                }
            }

            return result;
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task RecordTransitionAsync(
        string songSignature,
        string songTitle,
        int fromIndex,
        int toIndex,
        bool isManual,
        DateTimeOffset? timestampUtc = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(songSignature) || fromIndex < 0 || toIndex < 0 || fromIndex == toIndex)
        {
            return;
        }

        string nowIso = (timestampUtc ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        string safeTitle = string.IsNullOrWhiteSpace(songTitle) ? "Sem título" : songTitle.Trim();

        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO song_transitions (song_signature, song_title, from_slide, to_slide, auto_hits, manual_hits, penalties, last_seen_utc)
                VALUES ($sig, $title, $from, $to, $auto, $manual, 0.0, $now)
                ON CONFLICT(song_signature, from_slide, to_slide) DO UPDATE SET
                    song_title = excluded.song_title,
                    auto_hits = song_transitions.auto_hits + excluded.auto_hits,
                    manual_hits = song_transitions.manual_hits + excluded.manual_hits,
                    last_seen_utc = excluded.last_seen_utc;
                """;
            cmd.Parameters.AddWithValue("$sig", songSignature);
            cmd.Parameters.AddWithValue("$title", safeTitle);
            cmd.Parameters.AddWithValue("$from", fromIndex);
            cmd.Parameters.AddWithValue("$to", toIndex);
            cmd.Parameters.AddWithValue("$auto", isManual ? 0.0 : 1.0);
            cmd.Parameters.AddWithValue("$manual", isManual ? 1.0 : 0.0);
            cmd.Parameters.AddWithValue("$now", nowIso);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task RecordCorrectionPenaltyAsync(
        string songSignature,
        string songTitle,
        int wrongFromIndex,
        int wrongToIndex,
        int correctedToIndex,
        DateTimeOffset? timestampUtc = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(songSignature) || wrongFromIndex < 0 || wrongToIndex < 0)
        {
            return;
        }

        string nowIso = (timestampUtc ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        string safeTitle = string.IsNullOrWhiteSpace(songTitle) ? "Sem título" : songTitle.Trim();

        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            // 1. Penaliza a transição automática que o operador corrigiu imediatamente
            await using (SqliteCommand penaltyCmd = conn.CreateCommand())
            {
                penaltyCmd.Transaction = tx;
                penaltyCmd.CommandText = """
                    INSERT INTO song_transitions (song_signature, song_title, from_slide, to_slide, auto_hits, manual_hits, penalties, last_seen_utc)
                    VALUES ($sig, $title, $from, $wrongTo, 0.0, 0.0, 1.0, $now)
                    ON CONFLICT(song_signature, from_slide, to_slide) DO UPDATE SET
                        song_title = excluded.song_title,
                        penalties = song_transitions.penalties + 1.0,
                        last_seen_utc = excluded.last_seen_utc;
                    """;
                penaltyCmd.Parameters.AddWithValue("$sig", songSignature);
                penaltyCmd.Parameters.AddWithValue("$title", safeTitle);
                penaltyCmd.Parameters.AddWithValue("$from", wrongFromIndex);
                penaltyCmd.Parameters.AddWithValue("$wrongTo", wrongToIndex);
                penaltyCmd.Parameters.AddWithValue("$now", nowIso);
                await penaltyCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // 2. Reforça o destino real escolhido manualmente pelo operador (se diferente da origem)
            if (correctedToIndex >= 0 && correctedToIndex != wrongFromIndex)
            {
                await using SqliteCommand rewardCmd = conn.CreateCommand();
                rewardCmd.Transaction = tx;
                rewardCmd.CommandText = """
                    INSERT INTO song_transitions (song_signature, song_title, from_slide, to_slide, auto_hits, manual_hits, penalties, last_seen_utc)
                    VALUES ($sig, $title, $from, $rightTo, 0.0, 1.0, 0.0, $now)
                    ON CONFLICT(song_signature, from_slide, to_slide) DO UPDATE SET
                        song_title = excluded.song_title,
                        manual_hits = song_transitions.manual_hits + 1.0,
                        last_seen_utc = excluded.last_seen_utc;
                    """;
                rewardCmd.Parameters.AddWithValue("$sig", songSignature);
                rewardCmd.Parameters.AddWithValue("$title", safeTitle);
                rewardCmd.Parameters.AddWithValue("$from", wrongFromIndex);
                rewardCmd.Parameters.AddWithValue("$rightTo", correctedToIndex);
                rewardCmd.Parameters.AddWithValue("$now", nowIso);
                await rewardCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task<SongTransitionMemoryStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(DatabasePath))
            {
                return new SongTransitionMemoryStats(0, 0, 0, DatabasePath);
            }

            await using SqliteConnection conn = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT
                    COUNT(DISTINCT song_signature),
                    COUNT(*),
                    COALESCE(CAST(SUM(auto_hits + manual_hits) AS INTEGER), 0)
                FROM song_transitions;
                """;

            await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return new SongTransitionMemoryStats(
                    reader.GetInt32(0),
                    reader.GetInt32(1),
                    reader.GetInt64(2),
                    DatabasePath);
            }

            return new SongTransitionMemoryStats(0, 0, 0, DatabasePath);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task ClearSongAsync(string songSignature, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(songSignature))
        {
            return;
        }

        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(DatabasePath))
            {
                return;
            }

            await using SqliteConnection conn = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM song_transitions WHERE song_signature = $sig;";
            cmd.Parameters.AddWithValue("$sig", songSignature);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task ClearAllAsync(CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(DatabasePath))
            {
                return;
            }

            await using SqliteConnection conn = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM song_transitions;";
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    private async Task<SqliteConnection> OpenInitializedConnectionAsync(CancellationToken cancellationToken)
    {
        string? dir = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            JsonSettingsStore.EnsureRestrictiveDirectory(dir);
        }

        SqliteConnection conn = new(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        if (!_schemaInitialized)
        {
            await using SqliteCommand init = conn.CreateCommand();
            init.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA busy_timeout = 3000;

                CREATE TABLE IF NOT EXISTS schema_meta (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );

                INSERT OR IGNORE INTO schema_meta (key, value) VALUES ('version', '1');

                CREATE TABLE IF NOT EXISTS song_transitions (
                    song_signature TEXT NOT NULL,
                    song_title TEXT NOT NULL,
                    from_slide INTEGER NOT NULL,
                    to_slide INTEGER NOT NULL,
                    auto_hits REAL NOT NULL DEFAULT 0.0,
                    manual_hits REAL NOT NULL DEFAULT 0.0,
                    penalties REAL NOT NULL DEFAULT 0.0,
                    last_seen_utc TEXT NOT NULL,
                    PRIMARY KEY (song_signature, from_slide, to_slide)
                );

                CREATE INDEX IF NOT EXISTS idx_song_transitions_sig
                    ON song_transitions (song_signature);
                """;
            await init.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            _schemaInitialized = true;

            if (!OperatingSystem.IsWindows() && File.Exists(DatabasePath))
            {
                JsonSettingsStore.TryApplyUnixOwnerReadWrite(DatabasePath);
            }
        }

        return conn;
    }
}
