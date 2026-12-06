using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.Data.Sqlite;

namespace ShelfCheck;

public sealed class SeasonRepairStore(IApplicationPaths paths)
{
    private readonly object _gate = new();
    private bool _initialized;
    private string DirectoryPath => Path.Combine(paths.DataPath, "shelfcheck", "season-repairs");
    private SqliteConnection Open()
    {
        Directory.CreateDirectory(DirectoryPath);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(DirectoryPath, "journal.db"), Pooling = false, DefaultTimeout = 10 }.ToString());
        try
        {
            db.Open();
            if (!_initialized)
            {
                using var schema = Command(db, """
                    PRAGMA journal_mode=WAL;
                    CREATE TABLE IF NOT EXISTS runs(id TEXT PRIMARY KEY,started INTEGER NOT NULL,state TEXT NOT NULL,json TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS entries(run TEXT NOT NULL,item TEXT NOT NULL,series TEXT NOT NULL,status TEXT NOT NULL,json TEXT NOT NULL,PRIMARY KEY(run,item));
                    CREATE INDEX IF NOT EXISTS entries_pending ON entries(run,status,series,item);
                    CREATE TABLE IF NOT EXISTS requests(run TEXT NOT NULL,item TEXT NOT NULL,series TEXT NOT NULL,PRIMARY KEY(run,item));
                    CREATE INDEX IF NOT EXISTS requests_series ON requests(run,series,item);
                    CREATE TABLE IF NOT EXISTS events(seq INTEGER PRIMARY KEY,run TEXT NOT NULL,item TEXT NOT NULL,time TEXT NOT NULL,json TEXT NOT NULL);
                    """); schema.ExecuteNonQuery();
                var openRuns = new List<SeasonRepairRun>();
                using (var read = Command(db, "SELECT json FROM runs WHERE state IN ('Running','Waiting')"))
                using (var reader = read.ExecuteReader()) while (reader.Read()) openRuns.Add(JsonSerializer.Deserialize<SeasonRepairRun>(reader.GetString(0))!);
                foreach (var run in openRuns)
                {
                    var rows = new List<SeasonRepairRow>();
                    using (var read = Command(db, "SELECT json FROM entries WHERE run=$run AND status='Writing'", ("$run", run.Id.ToString("N"))))
                    using (var reader = read.ExecuteReader()) while (reader.Read()) rows.Add(JsonSerializer.Deserialize<SeasonRepairRow>(reader.GetString(0))!);
                    foreach (var row in rows)
                    {
                        var interrupted = row with { Status = "RecoveryRequired", Detail = "Schreibschritt beim Serverneustart unterbrochen. Eigene Teiländerung über Rücknahme prüfen." };
                        SaveRow(db, run.Id, interrupted);
                        if (run.Mode == "Undo" && run.SourceRun is { } source) SaveRow(db, source, interrupted);
                    }
                    SaveRun(db, run with { State = "Paused", Message = "Lauf unterbrochen. Unvollständige Schreibschritte zuerst zurücknehmen; sonst fortsetzen." });
                }
                _initialized = true;
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }
    public void Run(SeasonRepairRun run) { lock (_gate) { using var db = Open(); SaveRun(db, run); } }
    public SeasonRepairRun? Run(Guid? id = null)
    {
        lock (_gate)
        {
            using var db = Open(); using var cmd = Command(db, "SELECT json FROM runs WHERE ($id='' OR id=$id) ORDER BY started DESC LIMIT 1", ("$id", id?.ToString("N") ?? ""));
            return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<SeasonRepairRun>(json) : null;
        }
    }
    public List<SeasonRepairRun> History()
    {
        lock (_gate)
        {
            using var db = Open(); using var cmd = Command(db, "SELECT json FROM runs ORDER BY started DESC LIMIT 20");
            using var reader = cmd.ExecuteReader(); var rows = new List<SeasonRepairRun>();
            while (reader.Read()) rows.Add(JsonSerializer.Deserialize<SeasonRepairRun>(reader.GetString(0))!); return rows;
        }
    }
    public void Row(Guid run, SeasonRepairRow row) { lock (_gate) { using var db = Open(); SaveRow(db, run, row); } }
    public void Enqueue(SeasonRepairRun run, IEnumerable<(Guid Id, Guid SeriesId)> targets)
    {
        lock (_gate)
        {
            using var db = Open(); using var transaction = db.BeginTransaction();
            using var cmd = Command(db, "INSERT INTO requests VALUES($run,$item,$series)", ("$run", run.Id.ToString("N")), ("$item", ""), ("$series", ""));
            foreach (var (id, series) in targets)
            {
                cmd.Parameters["$item"].Value = id.ToString("N"); cmd.Parameters["$series"].Value = series.ToString("N"); cmd.ExecuteNonQuery();
            }
            SaveRun(db, run); transaction.Commit();
        }
    }
    public List<(Guid Id, Guid SeriesId, SeasonRepairRow? Row)> WorkBatch(SeasonRepairRun run)
    {
        if (!run.Direct) return Batch(run.Id).Select(row => (row.Id, row.SeriesId, (SeasonRepairRow?)row)).ToList();
        lock (_gate)
        {
            using var db = Open(); using var cmd = Command(db,
                "SELECT q.item,q.series,e.json FROM requests q LEFT JOIN entries e ON e.run=q.run AND e.item=q.item " +
                "WHERE q.run=$run AND (e.status IS NULL OR e.status='Pending') ORDER BY q.series,q.item LIMIT 100", ("$run", run.Id.ToString("N")));
            using var reader = cmd.ExecuteReader(); var result = new List<(Guid, Guid, SeasonRepairRow?)>();
            while (reader.Read()) result.Add((Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.IsDBNull(2) ? null : JsonSerializer.Deserialize<SeasonRepairRow>(reader.GetString(2))));
            return result;
        }
    }
    public SeasonRepairRow? Row(Guid run, Guid item)
    {
        lock (_gate)
        {
            using var db = Open(); using var cmd = Command(db, "SELECT json FROM entries WHERE run=$run AND item=$item", ("$run", run.ToString("N")), ("$item", item.ToString("N")));
            return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<SeasonRepairRow>(json) : null;
        }
    }
    public List<SeasonRepairRow> Batch(Guid run)
    {
        lock (_gate)
        {
            using var db = Open(); using var cmd = Command(db, "SELECT json FROM entries WHERE run=$run AND status='Pending' ORDER BY series,item LIMIT 100", ("$run", run.ToString("N")));
            using var reader = cmd.ExecuteReader(); var rows = new List<SeasonRepairRow>();
            while (reader.Read()) rows.Add(JsonSerializer.Deserialize<SeasonRepairRow>(reader.GetString(0))!); return rows;
        }
    }
    public SeasonRepairReport Report(Guid? id = null, int offset = 0, int limit = 50)
    {
        lock (_gate)
        {
            var run = Run(id); var counts = new Dictionary<string, int>(); var rows = new List<SeasonRepairRow>();
            if (run is null) return new(null, counts, rows, 0, 0);
            using var db = Open();
            using (var cmd = Command(db, "SELECT status,COUNT(*) FROM entries WHERE run=$run GROUP BY status", ("$run", run.Id.ToString("N"))))
            using (var reader = cmd.ExecuteReader()) while (reader.Read()) counts[reader.GetString(0)] = reader.GetInt32(1);
            using (var cmd = Command(db, "SELECT json FROM entries WHERE run=$run ORDER BY series,item LIMIT $limit OFFSET $offset", ("$run", run.Id.ToString("N")), ("$limit", limit), ("$offset", Math.Max(0, offset))))
            using (var reader = cmd.ExecuteReader()) while (reader.Read()) rows.Add(JsonSerializer.Deserialize<SeasonRepairRow>(reader.GetString(0))!);
            var total = counts.Values.Sum();
            if (run.Direct)
            {
                using var pending = Command(db, "SELECT COUNT(*) FROM requests q WHERE q.run=$run AND NOT EXISTS(SELECT 1 FROM entries e WHERE e.run=q.run AND e.item=q.item)", ("$run", run.Id.ToString("N")));
                var queued = Convert.ToInt32(pending.ExecuteScalar()); if (queued > 0) counts["Queued"] = queued;
            }
            return new(run, counts, rows, total, Math.Max(0, offset));
        }
    }
    public string BackupPath(SeasonRepairRow row, bool after = false) => Path.Combine(DirectoryPath, row.BackupRun.ToString("N"), row.Id.ToString("N") + (after ? ".new.nfo" : ".original.nfo"));
    public void Backup(SeasonRepairRow row, byte[]? original, byte[] fresh)
    {
        var directory = Path.GetDirectoryName(BackupPath(row))!; Directory.CreateDirectory(directory);
        Save(BackupPath(row), original); Save(BackupPath(row, true), fresh);
        static void Save(string path, byte[]? bytes)
        {
            if (bytes is null) return;
            if (File.Exists(path))
            {
                if (SeasonRepairFiles.Hash(SeasonRepairFiles.Read(path)) != SeasonRepairFiles.Hash(bytes)) throw new SeasonRepairConflict("Sicherungsdatei hat unerwarteten Inhalt.");
            }
            else SeasonRepairFiles.WriteNew(path, bytes);
        }
    }
    public byte[]? Original(SeasonRepairRow row)
    {
        var bytes = row.OriginalHash == "Missing" ? null : SeasonRepairFiles.Read(BackupPath(row));
        if (SeasonRepairFiles.Hash(bytes) != row.OriginalHash) throw new SeasonRepairConflict("Originalsicherung fehlt oder wurde verändert.");
        return bytes;
    }
    public byte[] New(SeasonRepairRow row)
    {
        var bytes = SeasonRepairFiles.Read(BackupPath(row, true));
        if (bytes is null || SeasonRepairFiles.Hash(bytes) != row.NewHash) throw new SeasonRepairConflict("Sicherung der neuen NFO fehlt oder wurde verändert.");
        return bytes;
    }
    private static void SaveRun(SqliteConnection db, SeasonRepairRun run)
    {
        using var cmd = Command(db, "INSERT OR REPLACE INTO runs VALUES($id,$started,$state,$json)", ("$id", run.Id.ToString("N")), ("$started", run.CreatedUtc.Ticks), ("$state", run.State), ("$json", JsonSerializer.Serialize(run))); cmd.ExecuteNonQuery();
    }
    private static void SaveRow(SqliteConnection db, Guid run, SeasonRepairRow row)
    {
        using var transaction = db.BeginTransaction();
        using (var cmd = Command(db, "INSERT OR REPLACE INTO entries VALUES($run,$item,$series,$status,$json)", ("$run", run.ToString("N")), ("$item", row.Id.ToString("N")),
            ("$series", row.SeriesId.ToString("N")), ("$status", row.Status), ("$json", JsonSerializer.Serialize(row)))) cmd.ExecuteNonQuery();
        using (var cmd = Command(db, "INSERT INTO events(run,item,time,json) VALUES($run,$item,$time,$json)", ("$run", run.ToString("N")), ("$item", row.Id.ToString("N")),
            ("$time", DateTime.UtcNow.ToString("O")), ("$json", JsonSerializer.Serialize(row)))) cmd.ExecuteNonQuery();
        transaction.Commit();
    }
    private static SqliteCommand Command(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        var cmd = db.CreateCommand(); cmd.CommandText = sql; foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value); return cmd;
    }
}
