using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ShelfCheck;

public sealed class SeasonIdRepair(SeasonIdAudit audit, SeasonIdStore audits, SeasonRepairStore store,
    ISeasonRepairAccess access, ISeasonIdResolver resolver, SeasonIdOperationGate operations,
    IHostApplicationLifetime lifetime, ILogger<SeasonIdRepair> logger) : IAsyncDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource? _cancel;
    private Task _worker = Task.CompletedTask;
    private bool _disposed, _abort;
    private int _active;
    public object Status() { lock (_gate) return new { Busy = _cancel is not null, Run = store.Run(), History = store.History(), Workers = 5, ActiveWorkers = Volatile.Read(ref _active) }; }

    public string? StartDirect(SeasonRepairRequest request)
    {
        lock (_gate)
        {
            if (_disposed || _cancel is not null || lifetime.ApplicationStopping.IsCancellationRequested) return "Ein Reparaturlauf läuft bereits oder der Server wird beendet.";
            if (store.Run() is { State: "Paused" }) return "Beende zuerst den pausierten Reparaturlauf oder setze ihn fort.";
            using var guard = new LaunchGuard(operations.Acquire("Repair"));
            if (guard.Lease is null) return "Eine andere Staffel-ID-Aktion läuft bereits.";
            var source = audits.Run(request.AuditRun);
            if (source is null || source.State != "Completed" || !audit.Compatible(source)) return "Eine abgeschlossene Prüfung mit dem aktuellen Bibliotheksumfang und Anbieterversionen ist erforderlich.";
            var selected = (request.Ids ?? []).Distinct().ToArray();
            if (!request.AllMatching && selected.Length is 0 or > 5000) return "Wähle zwischen einer und 5.000 bestätigten Staffeln aus.";
            var targets = audits.RepairTargets(source.Id, request.AllMatching ? null : selected, request.AllMatching ? request.Search : null);
            if (targets.Count is 0 or > 5000) return "Wähle zwischen einer und 5.000 bestätigten Staffeln aus; größere Auswahlen nach Serie oder Pfad eingrenzen.";
            if (!request.AllMatching && targets.Count != selected.Length) return "Die Auswahl enthält Staffeln ohne bestätigten Fehler.";
            var run = new SeasonRepairRun(Guid.NewGuid(), source.Id, "Repair", "Running", DateTime.UtcNow, DateTime.UtcNow, targets.Count, Direct: true);
            store.Enqueue(run, targets); Launch(run, guard.Transfer()); return null;
        }
    }
    private sealed class LaunchGuard(IDisposable? lease) : IDisposable
    {
        public IDisposable? Lease { get; private set; } = lease;
        public IDisposable Transfer() { var result = Lease!; Lease = null; return result; }
        public void Dispose() => Lease?.Dispose();
    }
    private void Launch(SeasonRepairRun run, IDisposable lease)
    {
        _abort = false; var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping); _cancel = cancel;
        _worker = Task.Run(async () => { try { await Work(run, cancel); } finally { lease.Dispose(); } });
    }

    private SeasonRepairRow Candidate(SeasonRepairRun run, Guid id)
    {
        var snapshot = audits.Snapshot(run.AuditRun, id) ?? throw new SeasonRepairConflict("Gespeicherte Bestandsaufnahme fehlt.");
        var confirmed = audits.Rows(run.AuditRun, id).Where(row => row.Status == "VerifiedWrong" && SeasonIdRules.Id(row.ExpectedId) is not null).ToArray();
        if (confirmed.Length == 0) throw new SeasonRepairConflict("Kein bestätigter Fehler mehr vorhanden.");
        // Queued rows contain audit values for display only. They cannot enter the writer before Prepare succeeds.
        var before = new SeasonRepairState(id, snapshot.SeriesId, snapshot.Path ?? "", snapshot.Name, snapshot.Number ?? -1,
            default, default, null, null, new(snapshot.SeasonIds, StringComparer.OrdinalIgnoreCase), "");
        return new(id, snapshot.SeriesId, snapshot.SeriesName, snapshot.Name, "Pending", snapshot, before,
            confirmed.ToDictionary(row => row.Provider, row => row.ExpectedId!, StringComparer.OrdinalIgnoreCase), snapshot.Nfo?.Path ?? "", snapshot.Nfo?.Hash ?? "Missing", Phase: "Queued", BackupRun: run.Id);
    }
    private SeasonRepairRow Prepare(SeasonRepairRun run, SeasonRepairRow row)
    {
        var snapshot = row.Snapshot;
        if (snapshot.Fingerprint != audit.Inspect(row.Id).Fingerprint) throw new SeasonRepairConflict("Staffel oder NFO seit der Prüfung verändert. Neu prüfen.");
        var before = access.Read(row.Id);
        if (!SeasonRepairAccess.SameIds(before.Ids, snapshot.SeasonIds)) throw new SeasonRepairConflict("Gespeicherte und geladene Staffelkennungen widersprechen sich.");
        if (snapshot.Nfo is null || snapshot.Nfo.Error is not null || snapshot.Rejection is not null) throw new SeasonRepairConflict("NFO oder Pfad ist nicht sicher reparierbar.");
        if (audits.SharedNfo(run.AuditRun, snapshot.Nfo.Path)) throw new SeasonRepairConflict("Mehrere Staffeln teilen denselben NFO-Pfad.");
        var relative = Path.GetRelativePath(before.Path, store.BackupPath(row));
        if (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative))
            throw new SeasonRepairConflict("Sicherungsverzeichnis liegt im Staffelordner.");
        return row with { Before = before, Phase = "Pending" };
    }

    public SeasonRepairReport Preview(SeasonRepairRequest request)
    {
        lock (_gate)
        {
            using var lease = operations.Acquire("Preview") ?? throw new SeasonRepairConflict("Eine Staffel-ID-Aktion läuft bereits.");
            if (store.Run() is { State: "Paused" }) throw new SeasonRepairConflict("Beende zuerst den pausierten Reparaturlauf.");
            var source = audits.Run(request.AuditRun) ?? throw new SeasonRepairConflict("Prüfbericht nicht gefunden.");
            if (source.State != "Completed" || !audit.Compatible(source)) throw new SeasonRepairConflict("Vollständige Prüfung mit dem aktuellen Bibliotheksumfang und Anbieterversionen erforderlich.");
            var ids = (request.Ids ?? []).Distinct().ToList();
            if (request.AllMatching)
            {
                ids.Clear();
                for (var offset = 0; ; offset += 500)
                {
                    var page = audits.Report(source.Id, "VerifiedWrong", null, request.Search, offset, 500);
                    ids.AddRange(page.Items.Select(row => row.Id)); if (offset + page.Items.Count >= page.Total) break;
                    if (ids.Distinct().Count() > 5000) throw new SeasonRepairConflict("Höchstens 5.000 Staffeln pro Reparaturlauf. Auswahl nach Serie oder Pfad eingrenzen.");
                }
            }
            ids = ids.Distinct().ToList();
            if (ids.Count is 0 or > 5000) throw new SeasonRepairConflict("Wähle zwischen einer und 5.000 bestätigten Staffeln aus.");
            var run = new SeasonRepairRun(Guid.NewGuid(), source.Id, "Repair", "Preview", DateTime.UtcNow, DateTime.UtcNow, ids.Count);
            var prepared = new List<SeasonRepairRow>();
            foreach (var id in ids)
            {
                var rows = audits.Rows(source.Id, id);
                var confirmed = rows.Where(row => row.Status == "VerifiedWrong" && SeasonIdRules.Id(row.ExpectedId) is not null).ToArray();
                if (confirmed.Length == 0) throw new SeasonRepairConflict("Auswahl enthält eine Staffel ohne bestätigten Fehler.");
                var snapshot = audits.Snapshot(source.Id, id) ?? throw new SeasonRepairConflict("Gespeicherte Bestandsaufnahme fehlt.");
                if (snapshot.Fingerprint != audit.Inspect(id).Fingerprint) throw new SeasonRepairConflict("„" + snapshot.SeriesName + " / " + snapshot.Name + "“ wurde seit der Prüfung verändert. Neu prüfen.");
                var before = access.Read(id);
                if (!SeasonRepairAccess.SameIds(before.Ids, snapshot.SeasonIds)) throw new SeasonRepairConflict("Gespeicherte und geladene Staffelkennungen widersprechen sich.");
                if (snapshot.Nfo is null || snapshot.Nfo.Error is not null || snapshot.Rejection is not null) throw new SeasonRepairConflict("NFO oder Pfad ist nicht sicher reparierbar.");
                if (audits.SharedNfo(source.Id, snapshot.Nfo.Path)) throw new SeasonRepairConflict("Mehrere Staffeln teilen denselben NFO-Pfad.");
                var expected = confirmed.ToDictionary(row => row.Provider, row => row.ExpectedId!, StringComparer.OrdinalIgnoreCase);
                prepared.Add(new(id, snapshot.SeriesId, snapshot.SeriesName, snapshot.Name, "Pending", snapshot, before, expected,
                    snapshot.Nfo.Path, snapshot.Nfo.Hash, BackupRun: run.Id));
                var backupRelative = Path.GetRelativePath(before.Path, store.BackupPath(prepared[^1]));
                if (backupRelative != ".." && !backupRelative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(backupRelative))
                    throw new SeasonRepairConflict("Sicherungsverzeichnis liegt im betroffenen Staffelordner.");
            }
            if (prepared.GroupBy(row => row.NfoPath, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
                throw new SeasonRepairConflict("Mehrere Staffeln teilen denselben NFO-Pfad. Keine automatische Reparatur möglich.");
            // Validate all selected rows before publishing a reviewable plan.
            store.Run(run); foreach (var row in prepared) store.Row(run.Id, row);
            return store.Report(run.Id, 0, 5000);
        }
    }
    public SeasonRepairReport PreviewUndo(Guid id)
    {
        lock (_gate)
        {
            using var lease = operations.Acquire("Preview") ?? throw new SeasonRepairConflict("Eine Staffel-ID-Aktion läuft bereits.");
            var source = store.Run(id) ?? throw new SeasonRepairConflict("Reparaturlauf nicht gefunden.");
            if (source.Mode == "Undo") source = store.Run(source.SourceRun) ?? throw new SeasonRepairConflict("Ursprünglicher Reparaturlauf fehlt.");
            var run = new SeasonRepairRun(Guid.NewGuid(), source.AuditRun, "Undo", "Preview", DateTime.UtcNow, DateTime.UtcNow, 0, SourceRun: source.Id);
            var rows = new List<SeasonRepairRow>();
            for (var offset = 0; ; offset += 100)
            {
                var page = store.Report(source.Id, offset, 100);
                foreach (var row in page.Items.Where(row => row.Status is "Changed" or "RecoveryRequired"))
                {
                    CheckRestore(row, row.Status == "RecoveryRequired"); store.Original(row);
                    rows.Add(row with { Status = "Pending", Detail = row.Status == "RecoveryRequired" ? "Eigene unvollständige Änderung wiederherstellen." : "Eigene Änderung zurücknehmen.", Phase = row.Status == "RecoveryRequired" ? "Recovery" : "Pending" });
                }
                if (offset + page.Items.Count >= page.Total) break;
            }
            if (rows.Count == 0) throw new SeasonRepairConflict("Keine eigenen Änderungen zur Rücknahme vorhanden.");
            run = run with { Total = rows.Count }; store.Run(run); foreach (var row in rows) store.Row(run.Id, row);
            return store.Report(run.Id, 0, 5000);
        }
    }
    public string? Start(Guid id, bool resume = false)
    {
        lock (_gate)
        {
            if (_disposed || _cancel is not null || lifetime.ApplicationStopping.IsCancellationRequested) return "Ein Reparaturlauf läuft bereits oder der Server wird beendet.";
            var run = store.Run(id);
            if (run is null || (resume ? run.State != "Paused" : run.State != "Preview")) return "Keine passende Vorschau bzw. pausierter Lauf vorhanden.";
            if (!resume && DateTime.UtcNow - run.CreatedUtc > TimeSpan.FromMinutes(30)) return "Vorschau abgelaufen. Reparaturvorschau erneut erstellen.";
            if (!run.Direct && store.Report(id, 0, 0).Total != run.Total) return "Vorschau ist unvollständig. Erneut erstellen.";
            if (store.Report(id, 0, 0).Counts.GetValueOrDefault("RecoveryRequired") > 0) return "Unvollständige Schreibschritte zuerst über Rücknahme wiederherstellen.";
            var source = audits.Run(run.AuditRun);
            if (source is null || !audit.Compatible(source)) return "Bibliotheksumfang oder Anbieterversionen haben sich geändert. Neue Prüfung erforderlich.";
            var lease = operations.Acquire("Repair"); if (lease is null) return "Eine andere Staffel-ID-Aktion läuft bereits.";
            try { store.Run(run with { State = "Running", Message = null }); } catch { lease.Dispose(); throw; }
            Launch(run with { State = "Running" }, lease); return null;
        }
    }
    public void Pause() { lock (_gate) _cancel?.Cancel(); }
    public void Abort()
    {
        lock (_gate)
        {
            if (_cancel is not null) { _abort = true; _cancel.Cancel(); }
            else if (store.Run() is { State: "Paused" } run) store.Run(run with { State = "Stopped", Message = "Lauf beendet. Eigene Änderungen und Sicherungen bleiben erhalten." });
        }
    }
    private async Task Work(SeasonRepairRun initial, CancellationTokenSource cancellation)
    {
        var run = initial; var token = cancellation.Token; var progressGate = new object(); var nextSave = DateTime.MinValue;
        try
        {
            resolver.BeginRun();
            var counts = store.Report(run.Id, 0, 0).Counts;
            run = run with { Done = counts.Where(pair => pair.Key is "Changed" or "Restored" or "Failed" or "Conflict").Sum(pair => pair.Value) };
            while (true)
            {
                var batch = store.WorkBatch(run); if (batch.Count == 0) break;
                await Parallel.ForEachAsync(batch.GroupBy(item => item.SeriesId), new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = token }, async (group, ct) =>
                {
                    Interlocked.Increment(ref _active);
                    try
                    {
                        foreach (var pending in group)
                        {
                            ct.ThrowIfCancellationRequested();
                            var row = pending.Row ?? Candidate(run, pending.Id);
                            while (access.ScanRunning)
                            {
                                Save("Waiting", row.SeriesName, force: false); await Task.Delay(1000, ct);
                            }
                            Save("Running", row.SeriesName + " · " + row.Name, force: false);
                            SeasonRepairRow result;
                            try
                            {
                                if (row.Phase == "Queued")
                                {
                                    ct.ThrowIfCancellationRequested(); row = Prepare(run, row); store.Row(run.Id, row);
                                }
                                if (run.Mode == "Undo")
                                {
                                    CheckRestore(row, row.Phase == "Recovery");
                                    store.Row(run.Id, row with { Status = "Writing", Phase = "UndoWriting" });
                                    Restore(row, row.Phase == "Recovery");
                                    result = row with { Status = "Restored", Phase = "Complete", Detail = "Eigene Staffelkennungen und Original-NFO wiederhergestellt." };
                                    store.Row(run.SourceRun!.Value, result);
                                }
                                else result = await Repair(run, row, ct);
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                            catch (Exception ex)
                            {
                                logger.LogWarning("ShelfCheck: Staffelreparatur für {ItemId} fehlgeschlagen ({Error}).", row.Id, ex.GetType().Name);
                                result = row with { Status = ex is SeasonRepairConflict ? "Conflict" : "Failed", Detail = SafeError(ex) };
                                if (run.Mode == "Undo" && store.Row(run.Id, row.Id)?.Status == "Writing")
                                {
                                    result = result with { Status = "RecoveryRequired", Phase = "UndoWriting" };
                                    store.Row(run.SourceRun!.Value, result);
                                }
                            }
                            store.Row(run.Id, result);
                            lock (progressGate) { run = run with { Done = run.Done + 1 }; Save("Running", run.Current, force: false); }
                            if (result.Status == "RecoveryRequired") throw new SeasonRepairConflict("Teiländerung benötigt Rücknahme.");
                        }
                    }
                    finally { Interlocked.Decrement(ref _active); }
                });
                Save("Running", run.Current);
            }
            Save("Completed", null, "Lauf abgeschlossen. Ergebnisse und Sicherungen bleiben gespeichert.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { Save(_abort ? "Stopped" : "Paused", null, "Fortschritt gespeichert. Bereits abgeschlossene Aktionen bleiben erhalten."); }
        catch (Exception ex) { Save("Paused", null, SafeError(ex)); }
        finally { lock (_gate) { _cancel = null; cancellation.Dispose(); } }
        void Save(string state, string? current, string? message = null, bool force = true)
        {
            lock (progressGate)
            {
                run = run with { State = state, Current = current, Message = message, UpdatedUtc = DateTime.UtcNow };
                if (!force && DateTime.UtcNow < nextSave) return;
                store.Run(run); nextSave = DateTime.UtcNow.AddSeconds(1);
            }
        }
    }
    private async Task<SeasonRepairRow> Repair(SeasonRepairRun run, SeasonRepairRow row, CancellationToken token)
    {
        if (audit.Inspect(row.Id).Fingerprint != row.Snapshot.Fingerprint || !SeasonRepairAccess.SameState(row.Before, access.Read(row.Id)))
            throw new SeasonRepairConflict("Staffel oder NFO seit der Vorschau verändert. Neu prüfen.");
        var original = SeasonRepairFiles.Read(row.NfoPath);
        if (SeasonRepairFiles.Hash(original) != row.OriginalHash) throw new SeasonRepairConflict("NFO seit der Vorschau verändert.");
        var fresh = SeasonRepairFiles.Fresh(original, row.Before, row.Expected);
        row = row with { NewHash = SeasonRepairFiles.Hash(fresh), Status = "Writing", Phase = "Prepared" };
        store.Backup(row, original, fresh); store.Row(run.Id, row);
        var cleared = new Dictionary<string, string>(row.Before.Ids, StringComparer.OrdinalIgnoreCase);
        foreach (var key in row.Expected.Keys) cleared.Remove(key);
        using var observation = access.ObserveFile(row.NfoPath);
        try
        {
            // Reset only confirmed season provider IDs; no recursive refresh and no episode access.
            access.Commit(row.Before, cleared, () => SeasonRepairFiles.Remove(row.NfoPath, row.OriginalHash));
            store.Row(run.Id, row with { Phase = "Cleared" });
            foreach (var (provider, expected) in row.Expected)
            {
                token.ThrowIfCancellationRequested();
                var evidence = await resolver.Resolve(row.Snapshot, provider, token);
                if (evidence.Status != "Verified" || evidence.ExpectedId != expected) throw new SeasonRepairConflict("Neuer Anbieterabruf bestätigt den Vorschlag nicht mehr: " + evidence.Detail);
            }
            ValidateScope(row);
            var desired = Desired(row);
            store.Row(run.Id, row with { Phase = "Installing" });
            access.Commit(row.Before with { Ids = cleared }, desired, () => SeasonRepairFiles.Install(row.NfoPath, fresh));
            SeasonRepairFiles.Check(row.NfoPath, row.NewHash!);
            if (!SeasonRepairAccess.SameState(row.Before with { Ids = desired }, access.Read(row.Id))) throw new SeasonRepairConflict("Nachprüfung der Kennungen oder geschützten Metadaten fehlgeschlagen.");
            return row with { Status = "Changed", Phase = "Complete", Detail = "NFO gesichert, aus dem Ordner genommen und neu erstellt; bestätigte Staffelkennungen über bereinigten Anbieterabruf erneuert. Andere Metadaten unverändert." };
        }
        catch (Exception ex)
        {
            try
            {
                Restore(row, true);
                store.Row(run.Id, row with { Status = token.IsCancellationRequested ? "Pending" : "Failed", Phase = "Pending", Detail = "Aktion zurückgerollt: " + SafeError(ex) });
            }
            catch (Exception recovery)
            {
                var failed = row with { Status = "RecoveryRequired", Detail = "Teiländerung gesichert; Wiederherstellung benötigt Rücknahme: " + SafeError(recovery) };
                store.Row(run.Id, failed);
                if (!token.IsCancellationRequested) return failed;
            }
            throw;
        }
    }
    private void ValidateScope(SeasonRepairRow row)
    {
        var current = audit.Inspect(row.Id);
        if (current.Rejection is not null || current.Path != row.Snapshot.Path || current.SeriesId != row.SeriesId || current.Number != row.Snapshot.Number ||
            current.Order != row.Snapshot.Order || !SeasonRepairAccess.SameIds(current.SeriesIds, row.Snapshot.SeriesIds))
            throw new SeasonRepairConflict("Bibliotheksfreigabe oder Serienzuordnung verändert.");
    }
    private SeasonRepairState CheckRestore(SeasonRepairRow row, bool partial)
    {
        ValidateScope(row); var current = access.Read(row.Id);
        if (!SeasonRepairAccess.SameState(row.Before with { Ids = current.Ids }, current)) throw new SeasonRepairConflict("Metadaten seit der eigenen Änderung verändert; keine automatische Rücknahme.");
        var hash = SeasonRepairFiles.Hash(SeasonRepairFiles.Read(row.NfoPath));
        var desired = Desired(row); var cleared = new Dictionary<string, string>(row.Before.Ids, StringComparer.OrdinalIgnoreCase);
        foreach (var key in row.Expected.Keys) cleared.Remove(key);
        if (partial)
        {
            if (!new[] { "Missing", row.OriginalHash, row.NewHash }.Contains(hash) ||
                !new[] { row.Before.Ids, desired, cleared }.Any(ids => SeasonRepairAccess.SameIds(ids, current.Ids)))
                throw new SeasonRepairConflict("NFO oder Kennungen enthalten fremde Änderungen. Sicherung bleibt erhalten.");
        }
        else if (hash != row.NewHash || !SeasonRepairAccess.SameIds(desired, current.Ids)) throw new SeasonRepairConflict("Eigene Änderungen wurden inzwischen verändert.");
        return current;
    }
    private void Restore(SeasonRepairRow row, bool partial)
    {
        var current = CheckRestore(row, partial); var original = store.Original(row);
        using var observation = access.ObserveFile(row.NfoPath);
        access.Commit(current, row.Before.Ids, () =>
        {
            var hash = SeasonRepairFiles.Hash(SeasonRepairFiles.Read(row.NfoPath));
            if (hash == row.OriginalHash) return;
            if (hash != "Missing") SeasonRepairFiles.Remove(row.NfoPath, row.NewHash!);
            SeasonRepairFiles.Install(row.NfoPath, original);
        });
        SeasonRepairFiles.Check(row.NfoPath, row.OriginalHash);
    }
    private static Dictionary<string, string> Desired(SeasonRepairRow row)
    {
        var ids = new Dictionary<string, string>(row.Before.Ids, StringComparer.OrdinalIgnoreCase); foreach (var (key, value) in row.Expected) ids[key] = value; return ids;
    }
    private static string SafeError(Exception ex) => ex is SeasonRepairConflict ? ex.Message : ex.GetType().Name;
    public async ValueTask DisposeAsync() { Task worker; lock (_gate) { _disposed = true; _cancel?.Cancel(); worker = _worker; } await worker; }
}
