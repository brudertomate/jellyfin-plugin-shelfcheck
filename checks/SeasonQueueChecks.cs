using System.Diagnostics;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ShelfCheck;
using static SeasonIdChecks;

public static class SeasonQueueChecks
{
    public static async Task Run(string root)
    {
        var folder = new CollectionFolder { Id = Guid.NewGuid(), PhysicalFolderIds = [Guid.NewGuid()] };
        var manager = EpisodeProxy.Create<ILibraryManager>((method, args) => method.Name switch
        {
            "GetVirtualFolders" => new List<VirtualFolderInfo> { new() { ItemId = folder.Id.ToString(), Name = "Shows", CollectionType = CollectionTypeOptions.tvshows, Locations = [Path.Join(root, "Media")] } },
            "GetItemById" => (Guid)args![0]! == folder.Id ? folder : throw new Exception("Start inspected a season before returning."),
            "GetItemIds" => Array.Empty<Guid>(), "get_IsScanRunning" => false, _ => throw new NotSupportedException(method.Name)
        });
        var paths = EpisodeProxy.Create<IApplicationPaths>((method, _) => method.Name == "get_DataPath" ? root : throw new NotSupportedException());
        var lifetime = EpisodeProxy.Create<IHostApplicationLifetime>((method, _) => method.Name == "get_ApplicationStopping" ? CancellationToken.None : throw new NotSupportedException());
        var source = new SeasonIdStore(paths); var journal = new SeasonRepairStore(paths); var gate = new SeasonIdOperationGate();
        var resolver = new Mock<ISeasonIdResolver>(MockBehavior.Strict); resolver.Setup(value => value.BeginRun());
        var access = new Mock<ISeasonRepairAccess>(MockBehavior.Strict); access.SetupGet(value => value.ScanRunning).Returns(true);
        await using var audit = new SeasonIdAudit(manager, source, resolver.Object, lifetime, NullLogger<SeasonIdAudit>.Instance, gate);
        await using var repair = new SeasonIdRepair(audit, source, journal, access.Object, resolver.Object, gate, lifetime, NullLogger<SeasonIdRepair>.Instance);
        Require(audit.Configure(new([folder.Id])) is null && audit.Start() is null, "Queue fixture could not capture a compatible scope.");
        for (var n = 0; n < 1000 && Busy(audit.Status()); n++) await Task.Delay(5);
        var run = source.Run()!; Require(run.State == "Completed", "Queue fixture did not finish setup.");
        var series = Enumerable.Range(0, 1000).Select(_ => Guid.NewGuid()).ToArray();
        var items = Enumerable.Range(0, 5000).Select(n => new SeasonIdSnapshot(Guid.NewGuid(), series[n / 5], "Serie " + n / 5, "Staffel " + n % 5,
            n % 5, Path.Join(root, "Media", n.ToString()), null, new() { ["Tvdb"] = "101" }, new() { ["Tvdb"] = "101" }, null, null, false)).ToArray();
        source.Enqueue(run, items.Select(item => item.Id), CancellationToken.None);
        source.Capture(run.Id, items);
        source.Complete(run.Id, items.Select(item => SeasonIdRules.Classify(item, "Tvdb", false, false, new("Tvdb", "Verified", "1001", "Synthetic proof"))));
        source.Run(run with { Total = 5000, Captured = 5000, Done = 5000, Phase = "Verifying" });
        Require(source.Counts(run.Id) == (5000,5000,5000), "Bulk persistence did not checkpoint all source rows.");
        Require(source.RepairTargets(run.Id, items.Take(3).Select(item => item.Id).ToArray(), null).Count == 3 &&
            source.RepairTargets(run.Id, null, "Serie 999 ").Count == 5, "Direct selection or series/path filter escaped its scope.");
        var watch = Stopwatch.StartNew();
        Require(repair.StartDirect(new(run.Id, [], true)) is null, "5,000 direct repair targets could not start."); watch.Stop();
        var direct = journal.Run()!;
        Require(direct.Direct && direct.Total == 5000 && journal.WorkBatch(direct).Count == 100, "Direct queue was incomplete or unbounded.");
        repair.Pause();
        for (var n = 0; n < 1000 && Busy(repair.Status()); n++) await Task.Delay(5);
        Require(journal.Run(direct.Id)?.State == "Paused" && journal.Report(direct.Id).Counts.GetValueOrDefault("Queued") == 5000, "Pausing discarded unprepared targets.");
        access.Verify(value => value.Read(It.IsAny<Guid>()), Times.Never);
        access.Verify(value => value.Commit(It.IsAny<SeasonRepairState>(), It.IsAny<Dictionary<string,string>>(), It.IsAny<Action>()), Times.Never);
        resolver.Verify(value => value.Resolve(It.IsAny<SeasonIdSnapshot>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Console.WriteLine($"Season queue checks passed: 5,000 confirmed targets queued in {watch.Elapsed.TotalSeconds:F2}s without season/NFO inspection, metadata writes or provider calls; paged processing, scoped selection and durable pause.");
    }
    private static bool Busy(object status) => (bool)status.GetType().GetProperty("Busy")!.GetValue(status)!;
}
