using System.Security.Cryptography;
using System.Text.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ShelfCheck;

public sealed class SeasonIdAudit(ILibraryManager libraries, SeasonIdStore store, ISeasonIdResolver resolver,
    IHostApplicationLifetime lifetime, ILogger<SeasonIdAudit> logger, SeasonIdOperationGate operations) : IAsyncDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource? _cancel;
    private Task _worker = Task.CompletedTask;
    private bool _disposed, _abort;
    private int _active;
    private sealed record Scope(DateLibrary[] All, DateLibrary[] Included, string Key);

    public object Status()
    {
        lock (_gate) return new
        {
            Libraries = GetLibraries().Where(library => library.Eligible),
            Settings = store.Settings(),
            Run = store.Run(),
            Busy = _cancel is not null,
            History = store.History(),
            ReadOnly = true,
            Environment = EnvironmentInfo(),
            ExternalBusy = operations.Owner is not null && operations.Owner != "Audit",
            Workers = 5,
            ActiveWorkers = Volatile.Read(ref _active)
        };
    }
    public string? Configure(SeasonIdSettings settings)
    {
        lock (_gate)
        {
            if (operations.Owner is not null || store.Run() is { State: "Paused" }) return "Beende zuerst die laufende oder pausierte Staffel-ID-Aktion.";
            if (settings.Libraries is null || settings.Libraries.Except(GetLibraries().Where(library => library.Eligible).Select(library => library.Id)).Any())
                return "Mindestens eine Bibliothek ist nicht für diese Prüfung verfügbar.";
            store.Settings(settings with { Libraries = settings.Libraries.Distinct().Order().ToArray() }); return null;
        }
    }
    public string? Start(bool resume = false)
    {
        lock (_gate)
        {
            if (_disposed || _cancel is not null || lifetime.ApplicationStopping.IsCancellationRequested) return "Eine Staffel-ID-Prüfung läuft bereits oder der Server wird beendet.";
            var settings = store.Settings(); var scope = GetScope(settings); var previous = store.Run();
            if (scope.Included.Length == 0) return "Wähle zuerst ausdrücklich mindestens eine Serienbibliothek aus.";
            SeasonIdRun run;
            if (resume)
            {
                if (previous is not { State: "Paused" }) return "Es gibt keine pausierte Prüfung.";
                if (previous.Scope != scope.Key || !SameProviders(previous.Environment, EnvironmentInfo())) return "Bibliotheksumfang oder Anbieterversionen haben sich geändert. Alten Lauf beenden und neu prüfen.";
                run = previous with { State = "Running", Message = null };
            }
            else
            {
                if (previous is { State: "Paused" }) return "Setze die pausierte Prüfung fort oder beende sie.";
                run = new(Guid.NewGuid(), "Running", "Preparing", DateTime.UtcNow, DateTime.UtcNow, settings, scope.Key, EnvironmentInfo());
            }
            var lease = operations.Acquire("Audit");
            if (lease is null) return "Eine andere Staffel-ID-Aktion läuft bereits.";
            try { store.Run(run); } catch { lease.Dispose(); throw; }
            _abort = false;
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping); _cancel = cancel;
            _worker = Task.Run(async () => { try { await Work(run, scope, cancel); } finally { lease.Dispose(); } }); return null;
        }
    }
    public void Pause() { lock (_gate) _cancel?.Cancel(); }
    public void Abort()
    {
        lock (_gate)
        {
            if (_cancel is not null) { _abort = true; _cancel.Cancel(); }
            else if (store.Run() is { State: "Paused" } run) store.Run(run with { State = "Stopped", Message = "Prüfung beendet. Gespeicherte Ergebnisse bleiben im Verlauf." });
        }
    }
    private async Task Work(SeasonIdRun initial, Scope scope, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token; var run = initial;
        var progressGate = new object(); var nextSave = DateTime.MinValue;
        try
        {
            resolver.BeginRun();
            var savedCounts = store.Counts(run.Id);
            run = run with { Total = savedCounts.Total, Captured = savedCounts.Captured, Done = savedCounts.Done };
            await Wait();
            if (run.Phase == "Preparing")
            {
                var ids = libraries.GetItemIds(new InternalItemsQuery
                {
                    IncludeItemTypes = [BaseItemKind.Season],
                    IsVirtualItem = false,
                    EnableTotalRecordCount = false,
                    TopParentIds = scope.Included.SelectMany(library => library.PhysicalIds).Distinct().ToArray()
                });
                store.Enqueue(run, ids, token); run = run with { Phase = "Collecting", Total = ids.Count }; Save();
            }
            if (run.Phase == "Collecting")
            {
                while (true)
                {
                    await Wait(); var batch = store.Batch(run.Id, true); if (batch.Count == 0) break;
                    var items = libraries.GetItemList(new InternalItemsQuery { ItemIds = batch.Select(item => item.Id).ToArray(), EnableTotalRecordCount = false }).ToDictionary(item => item.Id);
                    var captured = new System.Collections.Concurrent.ConcurrentBag<SeasonIdSnapshot>();
                    try
                    {
                        Parallel.ForEach(batch, new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = token }, pending =>
                        {
                            Interlocked.Increment(ref _active);
                            try
                            {
                                var snapshot = Capture(pending.Id, items.GetValueOrDefault(pending.Id) as Season, scope);
                                captured.Add(snapshot);
                                lock (progressGate) { run = run with { Captured = run.Captured + 1, Current = snapshot.SeriesName + " · " + snapshot.Name }; Save(false); }
                            }
                            finally { Interlocked.Decrement(ref _active); }
                        });
                    }
                    finally { store.Capture(run.Id, captured); Save(); }
                }
                run = run with { Phase = "Verifying" }; Save();
            }
            while (true)
            {
                await Wait(); var batch = store.Batch(run.Id, false); if (batch.Count == 0) break;
                var buffered = new List<SeasonIdRow>(); var bufferGate = new object(); var lastFlush = DateTime.UtcNow;
                try
                {
                    await Parallel.ForEachAsync(batch.GroupBy(item => item.Snapshot!.SeriesId), new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = token }, async (group, ct) =>
                    {
                        Interlocked.Increment(ref _active);
                        try
                        {
                            foreach (var (id, snapshot) in group)
                            {
                                await Wait(false, ct);
                                var item = snapshot!;
                                lock (progressGate) { run = run with { Current = item.SeriesName + " · " + item.Name }; Save(false); }
                                var current = Capture(id, libraries.GetItemById(id) as Season, scope);
                                var rows = new List<SeasonIdRow>();
                                foreach (var provider in SeasonIdRules.Providers)
                                {
                                    ct.ThrowIfCancellationRequested();
                                    var duplicate = store.Duplicate(run.Id, item, provider);
                                    var row = SeasonIdRules.Classify(item, provider, duplicate, run.Settings.VerifyAll);
                                    if (current.Fingerprint != item.Fingerprint) row = row with { Status = "Conflict", Detail = "Eintrag oder NFO seit der Bestandsaufnahme verändert. Neue Prüfung erforderlich." };
                                    else if (item.Rejection is null && item.Nfo?.Error is null && (row.Status == "Suspect" || run.Settings.VerifyAll))
                                    {
                                        SeasonIdEvidence evidence;
                                        try { evidence = await resolver.Resolve(item, provider, ct); }
                                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                                        catch (Exception ex)
                                        {
                                            logger.LogWarning("ShelfCheck: Staffel-ID-Anbieterprüfung für {ItemId} fehlgeschlagen ({Error}).", id, ex.GetType().Name);
                                            evidence = new(provider, "ProviderError", null, "Anbieterprüfung fehlgeschlagen (" + ex.GetType().Name + ").");
                                        }
                                        row = SeasonIdRules.Classify(item, provider, duplicate, run.Settings.VerifyAll, evidence);
                                        if (evidence.RelatedSeriesProvider is { } related && evidence.RelatedSeriesId is { } external &&
                                        SeasonIdRules.Id(SeasonIdRules.GetId(item.SeriesIds, related)) is { } stored && external != stored)
                                        {
                                            row = row with { Status = "Unclear", Detail = "Anbieterübergreifende Serienkennungen widersprechen sich. Keine gesicherte Staffelzuordnung." };
                                            for (var index = 0; index < rows.Count; index++) rows[index] = rows[index] with { Status = "Unclear", Detail = row.Detail };
                                        }
                                    }
                                    rows.Add(row);
                                }
                                var after = Capture(id, libraries.GetItemById(id) as Season, scope);
                                if (after.Fingerprint != item.Fingerprint) rows = rows.Select(row => row with { Status = "Conflict", Detail = "Eintrag oder NFO während der Prüfung verändert. Neue Prüfung erforderlich." }).ToList();
                                lock (bufferGate)
                                {
                                    buffered.AddRange(rows);
                                    lock (progressGate) run = run with { Done = run.Done + 1 };
                                    if (buffered.Count >= 64 || DateTime.UtcNow - lastFlush > TimeSpan.FromSeconds(1)) Flush();
                                }
                            }
                        }
                        finally { Interlocked.Decrement(ref _active); }
                    });
                }
                finally { lock (bufferGate) Flush(); }
                void Flush() { if (buffered.Count > 0) { store.Complete(run.Id, buffered); buffered.Clear(); } Save(); lastFlush = DateTime.UtcNow; }
            }
            run = run with { State = "Completed", Current = null, Message = "Rein lesende Prüfung abgeschlossen. Es wurden keine Kennungen oder NFO-Dateien geändert." };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            run = run with { State = _abort ? "Stopped" : "Paused", Message = _abort ? "Prüfung abgebrochen. Ergebnisse bleiben gespeichert." : "Arbeitsliste gespeichert. Prüfung kann fortgesetzt werden." };
        }
        catch (Exception ex)
        {
            logger.LogWarning("ShelfCheck: Staffel-ID-Prüfung unterbrochen ({Error}).", ex.GetType().Name);
            run = run with { State = "Paused", Message = "Prüfung unterbrochen (" + ex.GetType().Name + "). Fortschritt gespeichert." };
        }
        finally
        {
            try { Save(); }
            finally { lock (_gate) { _cancel = null; cancellation.Dispose(); } }
        }
        void Save(bool force = true)
        {
            lock (progressGate)
            {
                if (!force && DateTime.UtcNow < nextSave) return;
                run = run with { UpdatedUtc = DateTime.UtcNow }; store.Run(run); nextSave = DateTime.UtcNow.AddSeconds(1);
            }
        }
        async Task Wait(bool checkScope = true, CancellationToken ct = default)
        {
            if (ct == default) ct = token;
            ct.ThrowIfCancellationRequested();
            while (libraries.IsScanRunning)
            {
                lock (progressGate) { run = run with { State = "Waiting" }; Save(false); }
                await Task.Delay(1000, ct);
            }
            if (checkScope && GetScope(run.Settings).Key != run.Scope) throw new InvalidOperationException("Bibliotheksumfang geändert.");
            lock (progressGate) run = run with { State = "Running" };
        }
    }

    private SeasonIdSnapshot Capture(Guid id, Season? season, Scope scope)
    {
        var series = season is null ? null : libraries.GetItemById(season.SeriesId) as Series;
        var rejection = season is null ? "Staffel nicht mehr vorhanden." : season.IsVirtualItem ? "Virtuelle Staffel." :
            series is null ? "Keine eindeutige Serienzuordnung." : season.IndexNumber is null or < 0 ? "Staffelnummer fehlt oder ist ungültig." : RejectPath(season.Path, scope);
        SeasonNfoSnapshot? nfo = null;
        if (rejection is null)
        {
            try
            {
                var directory = new DirectoryInfo(season!.Path);
                while (directory is not null && scope.Included.Any(library => library.Paths.Any(root => Inside(root, directory.FullName))))
                {
                    if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) { rejection = "Verknüpfter Staffelpfad wird nicht gelesen."; break; }
                    directory = directory.Parent;
                }
                if (rejection is null) nfo = SeasonNfoIds.Read(season!.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { rejection = "Staffelpfad nicht vollständig lesbar (" + ex.GetType().Name + ")."; }
        }
        var snapshot = new SeasonIdSnapshot(id, series?.Id ?? Guid.Empty, series?.Name ?? "Unbekannte Serie", season?.Name ?? id.ToString(),
            season?.IndexNumber, season?.Path, series?.DisplayOrder, Sorted(series?.ProviderIds), Sorted(season?.ProviderIds), nfo, rejection, season?.IsLocked ?? false);
        return snapshot with { Fingerprint = SeasonIdRules.Fingerprint(snapshot) };
    }
    public SeasonIdSnapshot Inspect(Guid id) => Capture(id, libraries.GetItemById(id) as Season, GetScope(store.Settings()));
    public bool Compatible(SeasonIdRun run) => GetScope(store.Settings()).Key == run.Scope &&
        SameProviders(run.Environment, EnvironmentInfo());
    private static bool SameProviders(string first, string second) => string.Join('|', first.Split('|').Skip(1)) == string.Join('|', second.Split('|').Skip(1));
    private static Dictionary<string, string> Sorted(Dictionary<string, string>? values) => (values ?? []).OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
    private static string? RejectPath(string? path, Scope scope)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return "Kein absoluter lokaler Staffelpfad.";
        if (scope.All.Where(library => !scope.Included.Any(included => included.Id == library.Id)).Any(library => library.Paths.Any(root => Inside(root, path))))
            return "Pfad gehört auch zu einer nicht ausgewählten Bibliothek.";
        return scope.Included.Any(library => library.Paths.Any(root => Inside(root, path))) ? null : "Pfad liegt außerhalb der ausgewählten Bibliotheken.";
    }
    private DateLibrary[] GetLibraries() => libraries.GetVirtualFolders(false).Where(folder => Guid.TryParse(folder.ItemId, out _)).Select(folder =>
    {
        var id = Guid.Parse(folder.ItemId); var physical = (libraries.GetItemById(id) as CollectionFolder)?.PhysicalFolderIds ?? [];
        return new DateLibrary(id, folder.Name, folder.Locations.Where(Path.IsPathFullyQualified).Select(Path.GetFullPath).Order().ToArray(), physical,
            physical.Length > 0 && folder.CollectionType is null or CollectionTypeOptions.mixed or CollectionTypeOptions.tvshows, folder.CollectionType?.ToString() ?? "mixed");
    }).OrderBy(library => library.Id).ToArray();
    private Scope GetScope(SeasonIdSettings settings)
    {
        var all = GetLibraries(); var included = all.Where(library => library.Eligible && settings.Libraries.Contains(library.Id)).ToArray();
        var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { settings.VerifyAll, Selected = settings.Libraries.Order(), Libraries = all })));
        return new(all, included, key);
    }
    private static bool Inside(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }
    private static string EnvironmentInfo() => "ShelfCheck " + typeof(SeasonIdAudit).Assembly.GetName().Version + " | " +
        string.Join(" | ", AppDomain.CurrentDomain.GetAssemblies().Where(assembly => assembly.GetName().Name is "MediaBrowser.Controller" or "MediaBrowser.Providers" or "Jellyfin.Plugin.Tvdb")
            .OrderBy(assembly => assembly.GetName().Name).Select(assembly => assembly.GetName().Name + " " + assembly.GetName().Version));
    public async ValueTask DisposeAsync()
    {
        Task worker; lock (_gate) { _disposed = true; _cancel?.Cancel(); worker = _worker; }
        await worker;
    }
}
