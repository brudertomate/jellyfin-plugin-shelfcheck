using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Common.Configuration;
using Microsoft.Data.Sqlite;

namespace ShelfCheck;

public sealed record EpisodeTextSettings(Guid[] Libraries, bool Replace = false);
public sealed record EpisodeTextRun([property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] long Id,
    string Mode, string State, DateTime StartedUtc,
    EpisodeTextSettings Settings, int Total = 0, int Done = 0, string? CurrentItem = null, string? Message = null,
    string Phase = "Preparing", string? Scope = null, DateTime UpdatedUtc = default);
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
                    CREATE TABLE IF NOT EXISTS counts(status TEXT PRIMARY KEY,amount INTEGER NOT NULL);
                    CREATE TABLE IF NOT EXISTS work(item TEXT PRIMARY KEY,done INTEGER NOT NULL DEFAULT 0);
                    CREATE INDEX IF NOT EXISTS work_pending ON work(done);
                    INSERT INTO counts SELECT status,COUNT(*) FROM entries GROUP BY status
                      ON CONFLICT(status) DO NOTHING;
                    """);
                schema.ExecuteNonQuery();
                using var read = Command(db, "SELECT json FROM run LIMIT 1");
                if (read.ExecuteScalar() is string json && JsonSerializer.Deserialize<EpisodeTextRun>(json) is { State: "Running" or "Waiting" } run)
                    SaveRun(db, run with { State = run.Mode == "Sync" ? "Paused" : "Interrupted", Message = run.Mode == "Sync"
                        ? "Server während des Abgleichs beendet. Arbeitsliste kann fortgesetzt werden."
                        : "Alter Vorschau-Lauf unterbrochen. Starte den neuen direkten Episodentext-Abgleich." });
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
                using var cmd = Command(db, "DELETE FROM entries; DELETE FROM counts; DELETE FROM work; DELETE FROM run;");
                cmd.ExecuteNonQuery();
            }
            SaveRun(db, run);
            transaction.Commit();
        }
    }

    public void Row(EpisodeTextRow row)
        => Rows([row]);

    public void Rows(IEnumerable<EpisodeTextRow> rows)
    {
        lock (_gate)
        {
            using var db = Open(); using var transaction = db.BeginTransaction();
            using var previous = Command(db, "SELECT status FROM entries WHERE id=$id", ("$id", ""));
            using var save = Command(db, "INSERT OR REPLACE INTO entries VALUES($id,$status,$json)", ("$id", ""), ("$status", ""), ("$json", ""));
            using var count = Command(db, "INSERT INTO counts VALUES($status,$amount) ON CONFLICT(status) DO UPDATE SET amount=amount+$amount", ("$status", ""), ("$amount", 0));
            using var done = Command(db, "UPDATE work SET done=$done WHERE item=$id", ("$id", ""), ("$done", 0));
            foreach (var row in rows)
            {
                var id = row.Id.ToString("N"); previous.Parameters["$id"].Value = id;
                var old = previous.ExecuteScalar() as string;
                if (old != row.Status)
                {
                    if (old is not null) { count.Parameters["$status"].Value = old; count.Parameters["$amount"].Value = -1; count.ExecuteNonQuery(); }
                    count.Parameters["$status"].Value = row.Status; count.Parameters["$amount"].Value = 1; count.ExecuteNonQuery();
                }
                save.Parameters["$id"].Value = id; save.Parameters["$status"].Value = row.Status; save.Parameters["$json"].Value = JsonSerializer.Serialize(row); save.ExecuteNonQuery();
                done.Parameters["$id"].Value = id; done.Parameters["$done"].Value = row.Status == "Writing" ? 0 : 1; done.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }
    public void Prepare(EpisodeTextRun run, IEnumerable<Guid> ids, CancellationToken token)
    {
        lock (_gate)
        {
            using var db = Open(); using var transaction = db.BeginTransaction();
            using var insert = Command(db, "INSERT OR IGNORE INTO work(item) VALUES($id)", ("$id", ""));
            foreach (var id in ids) { token.ThrowIfCancellationRequested(); insert.Parameters["$id"].Value = id.ToString("N"); insert.ExecuteNonQuery(); }
            SaveRun(db, run with { Phase = "Processing" }); transaction.Commit();
        }
    }
    public List<(Guid Id, EpisodeTextRow? Writing)> Batch(int limit = 128)
    {
        lock (_gate)
        {
            using var db = Open(); using var cmd = Command(db,
                "SELECT w.item,e.json FROM work w LEFT JOIN entries e ON e.id=w.item AND e.status='Writing' WHERE w.done=0 ORDER BY w.rowid LIMIT $limit", ("$limit", limit));
            using var reader = cmd.ExecuteReader(); var batch = new List<(Guid, EpisodeTextRow?)>();
            while (reader.Read()) batch.Add((Guid.Parse(reader.GetString(0)), reader.IsDBNull(1) ? null : JsonSerializer.Deserialize<EpisodeTextRow>(reader.GetString(1))));
            return batch;
        }
    }
    public (int Total, int Done) WorkCounts()
    {
        lock (_gate)
        {
            using var db = Open(); using var cmd = Command(db, "SELECT COUNT(*),COALESCE(SUM(done),0) FROM work");
            using var reader = cmd.ExecuteReader(); reader.Read(); return (reader.GetInt32(0), reader.GetInt32(1));
        }
    }
    public Dictionary<string, int> Counts()
    {
        lock (_gate) { using var db = Open(); return Counts(db); }
    }
    private static Dictionary<string, int> Counts(SqliteConnection db)
    {
        var counts = new Dictionary<string, int>();
        using var cmd = Command(db, "SELECT status,amount FROM counts WHERE amount>0"); using var reader = cmd.ExecuteReader();
        while (reader.Read()) counts[reader.GetString(0)] = reader.GetInt32(1); return counts;
    }

    public EpisodeTextReport Report(string? status, int offset, int limit = 50)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(status)) status = null;
            using var db = Open();
            var counts = Counts(db);
            var total = string.IsNullOrWhiteSpace(status) ? counts.Values.Sum() : counts.GetValueOrDefault(status);
            var items = new List<EpisodeTextRow>();
            using (var cmd = Command(db, "SELECT json FROM entries " + (string.IsNullOrEmpty(status) ? "" : "WHERE status=$status ") + "ORDER BY rowid LIMIT $limit OFFSET $offset",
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
