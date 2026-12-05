using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Common.Configuration;
using Microsoft.Data.Sqlite;

namespace ShelfCheck;

public sealed record EpisodeTextSettings(Guid[] Libraries, bool Replace = false);
public sealed record EpisodeTextRun([property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] long Id,
    string Mode, string State, DateTime StartedUtc,
    EpisodeTextSettings Settings, int Total = 0, int Done = 0, string? CurrentItem = null, string? Message = null);
public sealed record EpisodeTextRow(Guid Id, string Name, string? Path, string Status, string? BeforeTitle,
    string? BeforeOverview, EpisodeTextValue? Title, EpisodeTextValue? Overview, string Detail,
    Guid SeriesId = default, int? Season = null, int? Number = null, int? NumberEnd = null, string? Identity = null);
public sealed record EpisodeTextReport(EpisodeTextRun? Run, Dictionary<string, int> Counts,
    List<EpisodeTextRow> Items, int Total, int Offset);

public sealed class EpisodeTextStore(IApplicationPaths paths)
{
    private readonly object _gate = new();
    private bool _initialized;

    private SqliteConnection Open()
    {
        var directory = Path.Combine(paths.DataPath, "shelfcheck");
        Directory.CreateDirectory(directory);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "episodes.db"), Pooling = false, DefaultTimeout = 10
        }.ToString());
        try
        {
            db.Open();
            if (!_initialized)
            {
                using var schema = Command(db, """
                    PRAGMA journal_mode=WAL;
                    CREATE TABLE IF NOT EXISTS settings (id INTEGER PRIMARY KEY, json TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS run (id INTEGER PRIMARY KEY, json TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS entries (id TEXT PRIMARY KEY, status TEXT NOT NULL, json TEXT NOT NULL);
                    CREATE INDEX IF NOT EXISTS entries_status ON entries(status);
                    """);
                schema.ExecuteNonQuery();
                using var read = Command(db, "SELECT json FROM run LIMIT 1");
                if (read.ExecuteScalar() is string json && JsonSerializer.Deserialize<EpisodeTextRun>(json) is { State: "Running" or "Waiting" } run)
                    SaveRun(db, run with { State = "Interrupted", Message = "Server während des Laufs beendet. Vorschau erneut starten; bereits gespeicherte Änderungen bleiben erhalten." });
                _initialized = true;
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    public EpisodeTextSettings Settings()
    {
        lock (_gate)
        {
            using var db = Open();
            using var cmd = Command(db, "SELECT json FROM settings WHERE id=1");
            return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<EpisodeTextSettings>(json)! : new([]);
        }
    }

    public void Settings(EpisodeTextSettings settings)
    {
        lock (_gate)
        {
            using var db = Open();
            using var cmd = Command(db, "INSERT OR REPLACE INTO settings VALUES (1,$json)", ("$json", JsonSerializer.Serialize(settings)));
            cmd.ExecuteNonQuery();
        }
    }

    public EpisodeTextRun? Run()
    {
        lock (_gate)
        {
            using var db = Open();
            using var cmd = Command(db, "SELECT json FROM run LIMIT 1");
            return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<EpisodeTextRun>(json) : null;
        }
    }

    public void Run(EpisodeTextRun run, bool clear = false)
    {
        lock (_gate)
        {
            using var db = Open();
            using var transaction = db.BeginTransaction();
            if (clear)
            {
                using var cmd = Command(db, "DELETE FROM entries; DELETE FROM run;");
                cmd.ExecuteNonQuery();
            }
            SaveRun(db, run);
            transaction.Commit();
        }
    }

    public void Row(EpisodeTextRow row)
    {
        lock (_gate)
        {
            using var db = Open();
            using var cmd = Command(db, "INSERT OR REPLACE INTO entries VALUES ($id,$status,$json)",
                ("$id", row.Id.ToString("N")), ("$status", row.Status), ("$json", JsonSerializer.Serialize(row)));
            cmd.ExecuteNonQuery();
        }
    }

    public EpisodeTextReport Report(string? status, int offset, int limit = 50)
    {
        lock (_gate)
        {
            using var db = Open();
            var counts = new Dictionary<string, int>();
            using (var cmd = Command(db, "SELECT status,COUNT(*) FROM entries GROUP BY status"))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) counts[reader.GetString(0)] = reader.GetInt32(1);
            var total = string.IsNullOrWhiteSpace(status) ? counts.Values.Sum() : counts.GetValueOrDefault(status);
            var items = new List<EpisodeTextRow>();
            using (var cmd = Command(db, "SELECT json FROM entries WHERE ($status='' OR status=$status) ORDER BY rowid LIMIT $limit OFFSET $offset",
                ("$status", status ?? ""), ("$limit", limit), ("$offset", Math.Max(0, offset))))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) items.Add(JsonSerializer.Deserialize<EpisodeTextRow>(reader.GetString(0))!);
            return new(Run(), counts, items, total, Math.Max(0, offset));
        }
    }

    private static void SaveRun(SqliteConnection db, EpisodeTextRun run)
    {
        using var cmd = Command(db, "INSERT OR REPLACE INTO run VALUES ($id,$json)",
            ("$id", run.Id), ("$json", JsonSerializer.Serialize(run)));
        cmd.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }
}
