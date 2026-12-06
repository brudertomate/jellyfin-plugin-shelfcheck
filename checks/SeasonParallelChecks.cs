using System.Collections.Concurrent;
using System.Diagnostics;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ShelfCheck;
using static SeasonIdChecks;

public static class SeasonParallelChecks
{
    public static async Task Run(string root)
    {
        var folder = new CollectionFolder { Id = Guid.NewGuid(), PhysicalFolderIds = [Guid.NewGuid()] };
        var entries = new Dictionary<Guid, BaseItem> { [folder.Id] = folder };
        var seasons = new Dictionary<Guid, Season>(); var originals = new Dictionary<Guid, byte[]>();
        for (var n = 0; n < 6; n++)
        {
            var series = new Series { Id = Guid.NewGuid(), Name = "Serie " + n, ProviderIds = new() { ["Tvdb"] = "101", ["Tmdb"] = "201" } };
            entries.Add(series.Id, series);
            for (var number = 1; number <= 2; number++)
            {
                var season = new ReadOnlySeason { Id = Guid.NewGuid(), SeriesId = series.Id, IndexNumber = number, Name = "Staffel " + number,
                    Path = Path.Join(root, "Media", n.ToString(), number.ToString()), DateCreated = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    ProviderIds = new() { ["Tvdb"] = "101", ["Tmdb"] = "201" } };
                Directory.CreateDirectory(season.Path);
                File.WriteAllText(Path.Join(season.Path, "season.nfo"), "<season><title>Keep</title><tvdbid>101</tvdbid><tmdbid>201</tmdbid></season>");
                originals[season.Id] = File.ReadAllBytes(Path.Join(season.Path, "season.nfo")); entries.Add(season.Id, season); seasons.Add(season.Id, season);
            }
        }
        var folderReads = 0;
        var manager = EpisodeProxy.Create<ILibraryManager>((method, args) => method.Name switch
        {
            "GetVirtualFolders" => Folders(), "GetItemById" => entries.GetValueOrDefault((Guid)args![0]!),
            "GetItemIds" => Ids((InternalItemsQuery)args![0]!),
            "GetItemList" => ((InternalItemsQuery)args![0]!).ItemIds.Select(id => entries[id]).ToArray(),
            "get_IsScanRunning" => false, _ => throw new Exception("Unexpected episode/write access: " + method.Name)
        });
        List<VirtualFolderInfo> Folders()
        {
            Interlocked.Increment(ref folderReads);
            return [new() { ItemId = folder.Id.ToString(), Name = "Media", CollectionType = CollectionTypeOptions.tvshows, Locations = [Path.Join(root, "Media")] }];
        }
        Guid[] Ids(InternalItemsQuery query)
        {
            Require(query.IncludeItemTypes.SequenceEqual([BaseItemKind.Season]), "Parallel audit enumerated episodes."); return seasons.Keys.ToArray();
        }
        var paths = EpisodeProxy.Create<IApplicationPaths>((method, _) => method.Name == "get_DataPath" ? Path.Join(root, "Data") : throw new NotSupportedException());
        var lifetime = EpisodeProxy.Create<IHostApplicationLifetime>((method, _) => method.Name == "get_ApplicationStopping" ? CancellationToken.None : throw new NotSupportedException());
        var audits = new SeasonIdStore(paths); var journal = new SeasonRepairStore(paths); var gate = new SeasonIdOperationGate();
        var resolver = new BarrierResolver(seasons); var access = new FixtureRepairAccess(seasons);
        await using var audit = new SeasonIdAudit(manager, audits, resolver, lifetime, NullLogger<SeasonIdAudit>.Instance, gate);
        await using var repair = new SeasonIdRepair(audit, audits, journal, access, resolver, gate, lifetime, NullLogger<SeasonIdRepair>.Instance);
        Require(audit.Configure(new([folder.Id], true)) is null && audit.Start() is null, "Parallel audit could not start.");
        var statusReads = 0;
        await Finished(() => { statusReads++; return Busy(audit.Status()); });
        var source = audits.Run()!;
        Require(source is { State: "Completed", Done: 12, Captured: 12 } && resolver.MaxActive == 5 && audits.Report(source.Id, "VerifiedWrong", null, null, 0).Total == 24,
            "Audit did not execute five independent series workers: " + source.Message);
        var auditFolderReads = folderReads - statusReads;
        Require(auditFolderReads <= 10 && access.Writes == 0, "Audit repeated library enumeration per season or wrote metadata.");
        resolver.Repairing = true;
        var watch = Stopwatch.StartNew();
        Require(repair.StartDirect(new(source.Id, [], true)) is null, "Parallel direct repair failed to start.");
        var repairId = journal.Run()!.Id;
        await Finished(() => Busy(repair.Status())); watch.Stop();
        Require(journal.Report(repairId).Counts.GetValueOrDefault("Changed") == 12 && journal.Run(repairId)?.Done == 12 && resolver.MaxActive == 5 && access.Observations == 0,
            "Repair did not execute five workers safely: " + string.Join(" | ", journal.Report(repairId).Items.Select(row => row.Status + ": " + row.Detail)));
        var undo = repair.PreviewUndo(repairId); Require(repair.Start(undo.Run!.Id) is null, "Parallel undo failed to start."); await Finished(() => Busy(repair.Status()));
        Original();

        // All five active resets must be restored before Pause finishes.
        resolver.Block = true;
        Require(repair.StartDirect(new(source.Id, [], true)) is null, "Parallel pause fixture could not start.");
        var pausedId = journal.Run()!.Id;
        for (var n = 0; n < 1000 && resolver.MaxActive != 5; n++) await Task.Delay(5);
        Require(resolver.MaxActive == 5, "Five repair jobs never entered the in-flight provider stage.");
        repair.Pause(); await Finished(() => Busy(repair.Status())); Original();
        Require(journal.Run(pausedId)?.State == "Paused" && journal.Report(pausedId).Counts.GetValueOrDefault("RecoveryRequired") == 0 && access.Observations == 0,
            "Parallel pause left incomplete resets or watcher suppression behind.");
        resolver.Block = false;
        Require(repair.Start(pausedId, true) is null, "Parallel paused repair could not resume."); await Finished(() => Busy(repair.Status()));
        Require(journal.Run(pausedId) is { State: "Completed", Done: 12 }, "Parallel resume lost targets or completion counts.");

        // Pending IDs survive a process restart even before a first candidate is prepared.
        var queued = new SeasonRepairRun(Guid.NewGuid(), source.Id, "Repair", "Running", DateTime.UtcNow, DateTime.UtcNow, 12, Direct: true);
        journal.Enqueue(queued, seasons.Values.Select(item => (item.Id, item.SeriesId)));
        var restarted = new SeasonRepairStore(paths);
        Require(restarted.Run(queued.Id)?.State == "Paused" && restarted.WorkBatch(queued).Count == 12 && restarted.Report(queued.Id).Counts.GetValueOrDefault("Queued") == 12,
            "Restart lost unprepared direct repair targets.");
        Console.WriteLine($"Season parallel checks passed: five audit/repair workers, serialized seasons, {auditFolderReads} audit library reads, 12 repairs in {watch.Elapsed.TotalSeconds:F2}s, five-way rollback/resume and durable direct-start queue.");
        void Original() => Require(seasons.Values.All(item => item.ProviderIds["Tvdb"] == "101" && File.ReadAllBytes(Path.Join(item.Path, "season.nfo")).SequenceEqual(originals[item.Id])), "Parallel operation did not restore original IDs/NFO bytes.");
    }
    private static bool Busy(object status) => (bool)status.GetType().GetProperty("Busy")!.GetValue(status)!;
    private static async Task Finished(Func<bool> busy)
    {
        for (var n = 0; n < 4000; n++) { if (!busy()) return; await Task.Delay(5); }
        throw new TimeoutException("Parallel season jobs did not finish.");
    }
    private sealed class BarrierResolver(Dictionary<Guid, Season> seasons) : ISeasonIdResolver
    {
        private readonly ConcurrentDictionary<Guid, int> _series = new();
        private TaskCompletionSource _barrier = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _active, _max, _started;
        public bool Repairing { get; set; }
        public bool Block { get; set; }
        public int MaxActive => Volatile.Read(ref _max);
        public void BeginRun() { _series.Clear(); _max = _started = 0; _barrier = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        public async Task<SeasonIdEvidence> Resolve(SeasonIdSnapshot item, string provider, CancellationToken token)
        {
            Require(_series.AddOrUpdate(item.SeriesId, 1, (_, value) => value + 1) == 1, "Same-series provider requests overlapped.");
            var active = Interlocked.Increment(ref _active);
            int previous; do { previous = _max; if (previous >= active) break; } while (Interlocked.CompareExchange(ref _max, active, previous) != previous);
            try
            {
                if (Repairing) Require(!File.Exists(Path.Join(item.Path!, "season.nfo")) && !seasons[item.Id].ProviderIds.ContainsKey(provider), "Provider saw stale NFO/IDs.");
                if (Interlocked.Increment(ref _started) >= 5) _barrier.TrySetResult();
                await _barrier.Task.WaitAsync(token);
                await Task.Delay(Block ? Timeout.Infinite : 20, token);
                return new(provider, "Verified", ((provider == "Tvdb" ? 1000 : 2000) + item.Number).ToString(), "Synthetic series/number proof");
            }
            finally { _series.AddOrUpdate(item.SeriesId, 0, (_, value) => value - 1); Interlocked.Decrement(ref _active); }
        }
    }
}
