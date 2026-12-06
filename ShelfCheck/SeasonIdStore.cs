using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.Data.Sqlite;

namespace ShelfCheck;

public sealed class SeasonIdStore(IApplicationPaths paths)
{
    private readonly object _gate = new();
    private bool _initialized;
    private SqliteConnection Open()
    {
        var directory = Path.Combine(paths.DataPath, "shelfcheck");
        Directory.CreateDirectory(directory);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = Path.Combine(directory, "season-ids.db"), Pooling = false, DefaultTimeout = 10 }.ToString());
        try
        {
            db.Open();
            if (!_initialized)
            {
                using var schema = Command(db, """
                    PRAGMA journal_mode=WAL;
                    CREATE TABLE IF NOT EXISTS settings(id INTEGER PRIMARY KEY,json TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS runs(id TEXT PRIMARY KEY,started INTEGER NOT NULL,state TEXT NOT NULL,json TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS work(run TEXT NOT NULL,item TEXT NOT NULL,snapshot TEXT,captured INTEGER NOT NULL DEFAULT 0,done INTEGER NOT NULL DEFAULT 0,series TEXT NOT NULL DEFAULT '',number INTEGER,PRIMARY KEY(run,item));
                    CREATE INDEX IF NOT EXISTS work_pending ON work(run,done);
                    CREATE INDEX IF NOT EXISTS work_capture ON work(run,captured);
                    CREATE INDEX IF NOT EXISTS work_verify ON work(run,done,series,number,item);
                    CREATE INDEX IF NOT EXISTS work_nfo ON work(run,lower(json_extract(snapshot,'$.Nfo.Path')));
                    CREATE TABLE IF NOT EXISTS seen(run TEXT NOT NULL,item TEXT NOT NULL,series TEXT NOT NULL,number INTEGER,provider TEXT NOT NULL,value TEXT NOT NULL);
                    CREATE INDEX IF NOT EXISTS seen_ids ON seen(run,series,provider,value);
                    CREATE INDEX IF NOT EXISTS seen_item ON seen(run,item,provider);
                    CREATE TABLE IF NOT EXISTS results(run TEXT NOT NULL,item TEXT NOT NULL,provider TEXT NOT NULL,status TEXT NOT NULL,search TEXT NOT NULL,json TEXT NOT NULL,PRIMARY KEY(run,item,provider));
                    CREATE INDEX IF NOT EXISTS results_status ON results(run,status,provider);
                    """);
                schema.ExecuteNonQuery();
                var interrupted = new List<SeasonIdRun>();
                using (var read = Command(db, "SELECT json FROM runs WHERE state IN ('Running','Waiting')"))
                using (var reader = read.ExecuteReader())
                    while (reader.Read()) interrupted.Add(JsonSerializer.Deserialize<SeasonIdRun>(reader.GetString(0))!);
                foreach (var run in interrupted) SaveRun(db, run with { State = "Paused", Message = "Server während der Prüfung beendet. Arbeitsliste kann fortgesetzt werden." });
                _initialized = true;
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    public SeasonIdSettings Settings()
    {
        lock (_gate)
        {
            using var db = Open(); using var cmd = Command(db, "SELECT json FROM settings WHERE id=1");
            return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<SeasonIdSettings>(json)! : new([]);
        }
    }
    public void Settings(SeasonIdSettings settings)
    {
        lock (_gate)
        {
            using var db = Open(); using var cmd = Command(db, "INSERT OR REPLACE INTO settings VALUES(1,$json)", ("$json", JsonSerializer.Serialize(settings)));
            cmd.ExecuteNonQuery();
        }
    }
    public SeasonIdRun? Run(Guid? id = null)
    {
        lock (_gate)
        {
            using var db = Open(); using var cmd = Command(db, "SELECT json FROM runs WHERE ($id='' OR id=$id) ORDER BY started DESC LIMIT 1", ("$id", id?.ToString("N") ?? ""));
            return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<SeasonIdRun>(json) : null;
        }
    }
    public List<SeasonIdRun> History()
    {
        lock (_gate)
        {
            using var db = Open(); using var cmd = Command(db, "SELECT json FROM runs ORDER BY started DESC LIMIT 20");
            using var reader = cmd.ExecuteReader(); var runs = new List<SeasonIdRun>();
            while (reader.Read()) runs.Add(JsonSerializer.Deserialize<SeasonIdRun>(reader.GetString(0))!);
            return runs;
        }
    }
    public void Run(SeasonIdRun run) { lock (_gate) { using var db = Open(); SaveRun(db, run); } }
    public void Enqueue(SeasonIdRun run, IEnumerable<Guid> items, CancellationToken token)
    {
        lock (_gate)
        {
            using var db = Open(); using var transaction = db.BeginTransaction();
            using var cmd = Command(db, "INSERT OR IGNORE INTO work(run,item) VALUES($run,$item)", ("$run", run.Id.ToString("N")), ("$item", ""));
            foreach (var item in items) { token.ThrowIfCancellationRequested(); cmd.Parameters["$item"].Value = item.ToString("N"); cmd.ExecuteNonQuery(); }
            SaveRun(db, run with { Phase = "Collecting" }); transaction.Commit();
        }
    }
    public List<(Guid Id, SeasonIdSnapshot? Snapshot)> Batch(Guid run, bool collecting)
    {
        lock (_gate)
        {
            using var db = Open(); using var cmd = Command(db, collecting
                ? "SELECT item,snapshot FROM work WHERE run=$run AND captured=0 ORDER BY rowid LIMIT 100"
                : "SELECT item,snapshot FROM work WHERE run=$run AND done=0 ORDER BY series,number,item LIMIT 100", ("$run", run.ToString("N")));
            using var reader = cmd.ExecuteReader(); var items = new List<(Guid, SeasonIdSnapshot?)>();
            while (reader.Read()) items.Add((Guid.Parse(reader.GetString(0)), reader.IsDBNull(1) ? null : JsonSerializer.Deserialize<SeasonIdSnapshot>(reader.GetString(1))));
            return items;
        }
    }
    public void Capture(Guid run, SeasonIdSnapshot item)
        => Capture(run, [item]);
    public void Capture(Guid run, IEnumerable<SeasonIdSnapshot> items)
    {
        lock (_gate)
        {
            using var db = Open(); using var transaction = db.BeginTransaction();
            foreach (var item in items)
            {
                using (var cmd = Command(db, "UPDATE work SET snapshot=$json,captured=1,series=$series,number=$number WHERE run=$run AND item=$item",
                    ("$json", JsonSerializer.Serialize(item)), ("$run", run.ToString("N")), ("$item", item.Id.ToString("N")),
                    ("$series", item.SeriesId.ToString("N")), ("$number", (object?)item.Number ?? DBNull.Value))) cmd.ExecuteNonQuery();
                using (var delete = Command(db, "DELETE FROM seen WHERE run=$run AND item=$item", ("$run", run.ToString("N")), ("$item", item.Id.ToString("N")))) delete.ExecuteNonQuery();
                foreach (var provider in SeasonIdRules.Providers)
                {
                    var values = (item.Nfo?.Values.Where(value => value.Provider == provider).Select(value => value.Value) ?? [])
                        .Append(SeasonIdRules.GetId(item.SeasonIds, provider)).Select(SeasonIdRules.Id).OfType<string>().Distinct();
                    foreach (var value in values)
                    {
                        using var cmd = Command(db, "INSERT INTO seen VALUES($run,$item,$series,$number,$provider,$value)",
                            ("$run", run.ToString("N")), ("$item", item.Id.ToString("N")), ("$series", item.SeriesId.ToString("N")),
                            ("$number", (object?)item.Number ?? DBNull.Value), ("$provider", provider), ("$value", value));
                        cmd.ExecuteNonQuery();
                    }
                }
            }
            transaction.Commit();
        }
    }
    public bool Duplicate(Guid run, SeasonIdSnapshot item, string provider)
    {
        lock (_gate)
        {
            using var db = Open(); using var cmd = Command(db, """
                SELECT EXISTS(SELECT 1 FROM seen mine JOIN seen other
                  ON mine.run=other.run AND mine.series=other.series AND mine.provider=other.provider AND mine.value=other.value
                  WHERE mine.run=$run AND mine.item=$item AND mine.provider=$provider AND mine.number<>other.number)
                """, ("$run", run.ToString("N")), ("$item", item.Id.ToString("N")), ("$provider", provider));
            return Convert.ToInt32(cmd.ExecuteScalar()) != 0;
        }
    }
    public void Complete(Guid run, IEnumerable<SeasonIdRow> rows)
    {
        var results = rows.ToArray();
        lock (_gate)
        {
            using var db = Open(); using var transaction = db.BeginTransaction();
            foreach (var row in results)
            {
                using var cmd = Command(db, "INSERT OR REPLACE INTO results VALUES($run,$item,$provider,$status,$search,$json)",
                    ("$run", run.ToString("N")), ("$item", row.Id.ToString("N")), ("$provider", row.Provider), ("$status", row.Status),
                    ("$search", row.SeriesName + " " + row.Name + " " + row.Path), ("$json", JsonSerializer.Serialize(row)));
                cmd.ExecuteNonQuery();
            }
            foreach (var id in results.Select(row => row.Id).Distinct())
            {
                using var cmd = Command(db, "UPDATE work SET done=1 WHERE run=$run AND item=$item", ("$run", run.ToString("N")), ("$item", id.ToString("N")));
                cmd.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }
    public (int Total, int Captured, int Done) Counts(Guid run)
    {
        lock (_gate)
        {
            using var db = Open(); using var cmd = Command(db, "SELECT COUNT(*),COUNT(snapshot),COALESCE(SUM(done),0) FROM work WHERE run=$run", ("$run", run.ToString("N")));
            using var reader = cmd.ExecuteReader(); reader.Read(); return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
        }
    }
    public SeasonIdReport Report(Guid? runId, string? status, string? provider, string? search, int offset, int limit = 50)
    {
        lock (_gate)
        {
            var run = Run(runId); var counts = new Dictionary<string, int>(); var rows = new List<SeasonIdRow>();
            if (run is null) return new(null, counts, rows, 0, 0);
            using var db = Open();
            const string filter = "run=$run AND ($provider='' OR provider=$provider) AND ($search='' OR instr(lower(search),lower($search))>0)";
            (string, object)[] parameters = [("$run", run.Id.ToString("N")), ("$provider", provider ?? ""), ("$search", search ?? "")];
            using (var cmd = Command(db, "SELECT status,COUNT(*) FROM results WHERE " + filter + " GROUP BY status", parameters))
            using (var reader = cmd.ExecuteReader()) while (reader.Read()) counts[reader.GetString(0)] = reader.GetInt32(1);
            using (var cmd = Command(db, "SELECT json FROM results WHERE " + filter + " AND ($status='' OR status=$status) ORDER BY rowid LIMIT $limit OFFSET $offset",
                parameters.Concat(new (string, object)[] { ("$status", status ?? ""), ("$limit", limit), ("$offset", Math.Max(0, offset)) }).ToArray()))
            using (var reader = cmd.ExecuteReader()) while (reader.Read()) rows.Add(JsonSerializer.Deserialize<SeasonIdRow>(reader.GetString(0))!);
            return new(run, counts, rows, string.IsNullOrEmpty(status) ? counts.Values.Sum() : counts.GetValueOrDefault(status), Math.Max(0, offset));
        }
    }
    public SeasonIdSnapshot? Snapshot(Guid run, Guid item)
    {
        lock (_gate)
        {
            using var db = Open(); using var cmd = Command(db, "SELECT snapshot FROM work WHERE run=$run AND item=$item", ("$run", run.ToString("N")), ("$item", item.ToString("N")));
            return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<SeasonIdSnapshot>(json) : null;
        }
    }
    public bool SharedNfo(Guid run, string path)
    {
        lock (_gate)
        {
            using var db = Open(); using var cmd = Command(db, "SELECT COUNT(*) FROM work WHERE run=$run AND lower(json_extract(snapshot,'$.Nfo.Path'))=lower($path)",
                ("$run", run.ToString("N")), ("$path", path)); return Convert.ToInt32(cmd.ExecuteScalar()) > 1;
        }
    }
    public List<SeasonIdRow> Rows(Guid run, Guid item)
    {
        lock (_gate)
        {
            using var db = Open(); using var cmd = Command(db, "SELECT json FROM results WHERE run=$run AND item=$item", ("$run", run.ToString("N")), ("$item", item.ToString("N")));
            using var reader = cmd.ExecuteReader(); var rows = new List<SeasonIdRow>();
            while (reader.Read()) rows.Add(JsonSerializer.Deserialize<SeasonIdRow>(reader.GetString(0))!);
            return rows;
        }
    }
    public List<(Guid Id, Guid SeriesId)> RepairTargets(Guid run, Guid[]? selected, string? search)
    {
        lock (_gate)
        {
            using var db = Open();
            var parameters = new List<(string, object)> { ("$run", run.ToString("N")), ("$search", search ?? "") };
            var selection = "";
            if (selected is not null)
            {
                if (selected.Length == 0) return [];
                var names = selected.Select((id, index) => { var name = "$id" + index; parameters.Add((name, id.ToString("N"))); return name; });
                selection = " AND r.item IN (" + string.Join(',', names) + ")";
            }
            using var cmd = Command(db, "SELECT DISTINCT r.item,w.series FROM results r JOIN work w ON w.run=r.run AND w.item=r.item " +
                "WHERE r.run=$run AND r.status='VerifiedWrong' AND ($search='' OR instr(lower(r.search),lower($search))>0)" + selection + " ORDER BY w.series,r.item LIMIT 5001", parameters.ToArray());
            using var reader = cmd.ExecuteReader(); var result = new List<(Guid, Guid)>();
            while (reader.Read()) result.Add((Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1))));
            return result;
        }
    }
    private static void SaveRun(SqliteConnection db, SeasonIdRun run)
    {
        using var cmd = Command(db, "INSERT OR REPLACE INTO runs VALUES($id,$started,$state,$json)", ("$id", run.Id.ToString("N")),
            ("$started", run.StartedUtc.Ticks), ("$state", run.State), ("$json", JsonSerializer.Serialize(run)));
        cmd.ExecuteNonQuery();
    }
    private static SqliteCommand Command(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        var cmd = db.CreateCommand(); cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }
}
