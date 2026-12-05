using System.Diagnostics;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ShelfCheck;

public static class EpisodeBulkChecks
{
    public static async Task Run(string root)
    {
        var oldManager = BaseItem.LibraryManager; var oldSources = BaseItem.MediaSourceManager;
        try
        {
            var folder = new CollectionFolder { Id = Guid.NewGuid(), PhysicalFolderIds = [Guid.NewGuid()] };
            var series = new Series { Id = Guid.NewGuid(), Name = "Show", OriginalLanguage = "en" };
            var episodes = Enumerable.Range(1, 12000).Select(n => new TrackingEpisode
            {
                Id = Guid.NewGuid(), Name = "Titel " + n, Overview = "Vorhandene Beschreibung", IndexNumber = n,
                ParentIndexNumber = 1, SeriesId = series.Id, Path = Path.Join(root, "Shows", n + ".mkv")
            }).ToArray();
            var entries = episodes.ToDictionary(item => item.Id, item => (BaseItem)item);
            entries.Add(series.Id, series); entries.Add(folder.Id, folder);
            var folderReads = 0; var batchReads = 0; var episodeReads = 0; var queries = 0;
            var manager = EpisodeProxy.Create<ILibraryManager>((method, args) => method.Name switch
            {
                "GetVirtualFolders" => Folders(),
                "GetItemIds" => Ids((InternalItemsQuery)args![0]!),
                "GetItemList" => Batch((InternalItemsQuery)args![0]!),
                "GetItemById" => Item((Guid)args![0]!),
                "get_IsScanRunning" => false,
                _ => throw new InvalidOperationException("Unexpected bulk library call: " + method.Name)
            });
            List<VirtualFolderInfo> Folders()
            {
                Interlocked.Increment(ref folderReads);
                return [new() { ItemId = folder.Id.ToString(), Name = "Shows", CollectionType = CollectionTypeOptions.tvshows, Locations = [Path.Join(root, "Shows")] }];
            }
            List<Guid> Ids(InternalItemsQuery query)
            {
                queries++;
                Require(query.IncludeItemTypes.SequenceEqual([BaseItemKind.Episode]) && query.TopParentIds.SequenceEqual(folder.PhysicalFolderIds), "Bulk query escaped selected episode scope.");
                return episodes.Select(item => item.Id).ToList();
            }
            List<BaseItem> Batch(InternalItemsQuery query)
            {
                batchReads++; Require(query.ItemIds.Length <= 128, "Bulk query exceeded 128 episodes.");
                return query.ItemIds.Select(id => entries[id]).ToList();
            }
            BaseItem? Item(Guid id)
            {
                if (entries.GetValueOrDefault(id) is Episode) Interlocked.Increment(ref episodeReads);
                return entries.GetValueOrDefault(id);
            }
            BaseItem.LibraryManager = manager;
            BaseItem.MediaSourceManager = EpisodeProxy.Create<IMediaSourceManager>((method, _) => method.Name == "GetPathProtocol" ? MediaProtocol.File : throw new NotSupportedException(method.Name));
            var providers = new Mock<IProviderManager>(MockBehavior.Strict);
            var lifetime = EpisodeProxy.Create<IHostApplicationLifetime>((method, _) => method.Name == "get_ApplicationStopping" ? CancellationToken.None : throw new NotSupportedException(method.Name));
            var paths = EpisodeProxy.Create<IApplicationPaths>((method, _) => method.Name == "get_DataPath" ? root : throw new NotSupportedException(method.Name));
            var store = new EpisodeTextStore(paths);
            await using var sync = new EpisodeTextSync(manager, providers.Object, store, lifetime, NullLogger<EpisodeTextSync>.Instance);
            Require(sync.Configure(new([folder.Id])) is null, "Bulk settings rejected.");
            // A cancelled legacy preview is deliberately discarded on the first direct start.
            store.Run(new(1, "Preview", "Cancelled", DateTime.UtcNow, new([folder.Id])), true);
            store.Row(new(Guid.NewGuid(), "Alter Vorschlag", null, "Proposed", null, null, new("Alt", "de", "Provider"), null, ""));
            var watch = Stopwatch.StartNew();
            await new EpisodeTextTask(sync).ExecuteAsync(new BulkProgress(), CancellationToken.None);
            watch.Stop();
            var report = store.Report(null, 0);
            Require(report.Run is { Mode: "Sync", State: "Completed", Done: 12000, Total: 12000 } && report.Counts.GetValueOrDefault("Unchanged") == 12000 &&
                !report.Counts.ContainsKey("Proposed") && episodes.All(item => item.Writes == 0), "Bulk run lost work or reused legacy suggestions.");
            Require(queries == 1 && batchReads == 94 && episodeReads == 0 && folderReads < 110, "Bulk run performed per-episode library/database queries.");
            providers.VerifyNoOtherCalls();
            var reads = Stopwatch.StartNew();
            for (var n = 0; n < 100; n++) Require(store.Report("Unchanged", 11950).Items.Count == 50, "Large report pagination failed.");
            reads.Stop();
            Console.WriteLine($"Episode bulk checks passed: 12,000 unchanged episodes in {watch.Elapsed.TotalSeconds:F2}s, {batchReads} batches, no provider calls or individual episode reads; 100 paged report reads in {reads.Elapsed.TotalSeconds:F2}s.");
        }
        finally { BaseItem.LibraryManager = oldManager; BaseItem.MediaSourceManager = oldSources; }
    }
    private sealed class BulkProgress : IProgress<double>
    {
        public void Report(double value) => Require(value is >= 0 and <= 100, "Invalid task progress.");
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
