using System.Reflection;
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

public class EpisodeProxy : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = (_, _) => throw new NotSupportedException();
    protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args);
    public static T Create<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = Create<T, EpisodeProxy>();
        ((EpisodeProxy)(object)proxy).Handler = handler;
        return proxy;
    }
}

public class TrackingEpisode : Episode
{
    public override LocationType LocationType => LocationType.FileSystem;
    public int Writes { get; private set; }
    public bool FailWrite { get; set; }
    public override Task UpdateToRepositoryAsync(ItemUpdateType updateReason, CancellationToken token)
    {
        if (FailWrite) throw new IOException("Simulated repository failure");
        Writes++;
        return Task.CompletedTask;
    }
}

public static class EpisodeSyncChecks
{
    public static async Task Run(string root)
    {
        var oldManager = BaseItem.LibraryManager;
        var oldSources = BaseItem.MediaSourceManager;
        try
        {
            var libraryId = Guid.NewGuid();
            var collection = new CollectionFolder { Id = libraryId, PhysicalFolderIds = [Guid.NewGuid()] };
            var series = new Series { Id = Guid.NewGuid(), Name = "Show",
                PreferredMetadataLanguage = "de", PreferredMetadataCountryCode = "DE", ProviderIds = new() { ["Tmdb"] = "123" } };
            var season = new Season { Id = Guid.NewGuid(), IndexNumber = 1, SeriesId = series.Id };
            var entries = new Dictionary<Guid, BaseItem> { [collection.Id] = collection, [series.Id] = series, [season.Id] = season };
            var episodes = Enumerable.Range(1,8).Select(number => new TrackingEpisode
            {
                Id = Guid.NewGuid(), Name = "Folge " + number, Path = Path.Join(root, "Shows", "Show", $"S01E{number:00}.mkv"),
                IndexNumber = number, ParentIndexNumber = 1, SeriesId = series.Id, SeasonId = season.Id, ParentId = season.Id,
                PreferredMetadataLanguage = "de", PreferredMetadataCountryCode = "DE"
            }).ToArray();
            foreach (var episode in episodes) entries.Add(episode.Id, episode);
            episodes[1].Name = "Eigener Titel";
            episodes[2].IsLocked = true;
            episodes[3].LockedFields = [MetadataField.Name];
            episodes[7].FailWrite = true;
            var scanRunning = false;
            var overlapping = false;
            var folders = new List<VirtualFolderInfo> { new() { ItemId = libraryId.ToString(), Name = "Shows",
                CollectionType = CollectionTypeOptions.tvshows, Locations = [Path.Join(root, "Shows")] } };
            var manager = EpisodeProxy.Create<ILibraryManager>((method,args) => method.Name switch
            {
                "GetVirtualFolders" => overlapping ? folders.Concat([new VirtualFolderInfo { ItemId = Guid.NewGuid().ToString(), Name = "Excluded", Locations = [Path.Join(root, "Shows")] }]).ToList() : folders,
                "GetItemById" => entries.GetValueOrDefault((Guid)args![0]!),
                "GetItemIds" => episodes.Select(item => item.Id).ToList(),
                "GetLibraryOptions" => new LibraryOptions { PreferredMetadataLanguage = "de", MetadataCountryCode = "DE" },
                "get_IsScanRunning" => scanRunning,
                _ => throw new NotSupportedException(method.Name)
            });
            BaseItem.LibraryManager = manager;
            BaseItem.MediaSourceManager = EpisodeProxy.Create<IMediaSourceManager>((method,args) =>
                method.Name == "GetPathProtocol" ? MediaProtocol.File : throw new NotSupportedException(method.Name));
            var fetches = 0;
            var provider = EpisodeProxy.Create<IRemoteMetadataProvider<Episode, EpisodeInfo>>((method,args) =>
            {
                if (method.Name == "get_Name") return "Test provider";
                if (method.Name != "GetMetadata") throw new NotSupportedException(method.Name);
                fetches++;
                var info = (EpisodeInfo)args![0]!;
                Require(info.SeriesProviderIds.GetValueOrDefault("Tmdb") == "123", "Lookup lost the series identifier.");
                info.SeriesProviderIds["Tmdb"] = "mutated";
                if (info.IndexNumber == 5 && info.MetadataLanguage == "de") episodes[4].Name = "Parallel bearbeitet";
                if (info.IndexNumber == 6) return Task.FromResult(new MetadataResult<Episode>());
                var language = info.MetadataLanguage;
                if (info.IndexNumber == 7 && language != "ja") return Task.FromResult(new MetadataResult<Episode>());
                return Task.FromResult(new MetadataResult<Episode>
                {
                    HasMetadata = true, ResultLanguage = language,
                    Item = new Episode { Name = language == "de" ? "Deutscher Titel" : language == "en" ? "English title" : "日本語タイトル",
                        Overview = language == "de" ? "" : language == "en" ? "English plot" : "日本語あらすじ" }
                });
            });
            var providerManager = new Mock<IProviderManager>(MockBehavior.Strict);
            providerManager.Setup(manager => manager.GetMetadataProviders<Episode>(It.IsAny<BaseItem>(),It.IsAny<LibraryOptions>()))
                .Returns(new IMetadataProvider<Episode>[] {provider});
            var seriesFetches = 0;
            var seriesProvider = new Mock<IRemoteMetadataProvider<Series,SeriesInfo>>(MockBehavior.Strict);
            seriesProvider.SetupGet(provider => provider.Name).Returns("Test series provider");
            seriesProvider.Setup(provider => provider.GetMetadata(It.IsAny<SeriesInfo>(),It.IsAny<CancellationToken>()))
                .Returns((SeriesInfo info,CancellationToken _) =>
                {
                    seriesFetches++;
                    info.ProviderIds["Tmdb"] = "mutated";
                    return Task.FromResult(new MetadataResult<Series> { HasMetadata = true, Item = new Series { OriginalLanguage = "ja" } });
                });
            providerManager.Setup(manager => manager.GetMetadataProviders<Series>(It.IsAny<BaseItem>(),It.IsAny<LibraryOptions>()))
                .Returns(new IMetadataProvider<Series>[] {seriesProvider.Object});
            var lifetime = EpisodeProxy.Create<IHostApplicationLifetime>((method,args) => method.Name switch
            {
                "get_ApplicationStopping" => CancellationToken.None,
                _ => throw new NotSupportedException(method.Name)
            });
            var paths = EpisodeProxy.Create<IApplicationPaths>((method,args) => method.Name == "get_DataPath" ? root : throw new NotSupportedException(method.Name));
            var store = new EpisodeTextStore(paths);
            await using var sync = new EpisodeTextSync(manager,providerManager.Object,store,lifetime,NullLogger<EpisodeTextSync>.Instance);
            Require(sync.Start(false) is not null, "Episode sync started without any enabled libraries.");
            Require(sync.Configure(new([libraryId])) is null && sync.Start(true) is not null, "Apply accepted a missing preview.");
            Require(sync.Start(false) is null && sync.Start(false) is not null, "Concurrent episode runs were allowed.");
            await Finished(sync);
            var preview = store.Report(null,0);
            var rows = preview.Items.ToDictionary(row => row.Id);
            Require(preview.Run is { State: "Completed" } && preview.Items.Count == episodes.Length,
                "Episode preview failed: " + preview.Run?.Message + " / " + string.Join(" | ",preview.Items.Select(row => row.Detail)));
            Require(rows[episodes[0].Id].Title?.Language == "de" && rows[episodes[0].Id].Overview?.Language == "en" &&
                episodes.All(item => item.Writes == 0) && series.ProviderIds["Tmdb"] == "123" && seriesFetches == 1,
                "Preview wrote data, original-language lookup was not cached, or provider mutation escaped its lookup copy: " + System.Text.Json.JsonSerializer.Serialize(rows[episodes[0].Id]));
            Require(rows[episodes[1].Id].Title is null && rows[episodes[3].Id].Title is null &&
                rows[episodes[2].Id].Status == "Skipped" && rows[episodes[5].Id].Status == "Missing" &&
                rows[episodes[6].Id].Title?.Language == "ja", "Existing titles, metadata locks, missing texts or original-language fallback failed.");
            Require(sync.Start(true,preview.Run!.Id + 1) is not null, "Apply accepted the wrong preview id.");
            var fetchesBeforeApply = fetches;
            Require(sync.Start(true,preview.Run.Id) is null, "Apply rejected a completed preview.");
            await Finished(sync);
            rows = store.Report(null,0).Items.ToDictionary(row => row.Id);
            Require(episodes[0].Writes == 1 && episodes[0].Name == "Deutscher Titel" && episodes[0].Overview == "English plot" &&
                episodes[1].Name == "Eigener Titel" && episodes[3].Name == "Folge 4" && fetches == fetchesBeforeApply,
                "Apply changed protected existing values or fetched providers again.");
            Require(rows[episodes[4].Id].Status == "Conflict" && episodes[4].Writes == 0 && episodes[4].Name == "Parallel bearbeitet",
                "A change made during the metadata request was overwritten.");
            Require(rows[episodes[7].Id].Status == "Failed" && episodes[7].Name == "Folge 8" && string.IsNullOrEmpty(episodes[7].Overview),
                "A failed repository write left modified values in memory.");

            episodes[0].Overview = "Manuelle Beschreibung";
            Require(sync.Configure(new([libraryId],true)) is null && sync.Start(false) is null, "Replace mode could not start.");
            await Finished(sync);
            Require(store.Report(null,0).Items.Single(row => row.Id == episodes[1].Id).Title?.Text == "Deutscher Titel",
                "Replace mode did not propose a preferred German replacement.");
            episodes[0].LockedFields = [MetadataField.Name,MetadataField.Overview];
            var replaceId = store.Run()!.Id;
            Require(sync.Start(true,replaceId) is null, "Replace apply could not start.");
            await Finished(sync);
            Require(store.Report(null,0).Items.Single(row => row.Id == episodes[0].Id).Status == "Conflict" && episodes[0].Writes == 1,
                "A metadata lock added after preview was ignored.");

            overlapping = true;
            Require(sync.Start(false) is null, "Overlap preview failed to start.");
            await Finished(sync);
            Require(store.Report(null,0).Items.All(row => row.Status == "Skipped"), "An excluded overlapping library did not protect its episodes.");
            overlapping = false;
            scanRunning = true;
            Require(sync.Start(false) is null, "Waiting run failed to start.");
            await Task.Delay(60);
            Require(store.Run()?.State == "Waiting", "Episode sync did not wait for a library scan.");
            sync.Abort();
            await Finished(sync);
            Require(store.Run()?.State == "Cancelled" && sync.Start(true,store.Run()!.Id) is not null, "Cancelled preview was eligible for apply.");
            Console.WriteLine("Episode sync integration checks passed: preview/apply, existing values, locks, concurrent edits, failures, provider isolation, path exclusions and cancellation.");
        }
        finally { BaseItem.LibraryManager = oldManager; BaseItem.MediaSourceManager = oldSources; }
    }

    private static async Task Finished(EpisodeTextSync sync)
    {
        for (var attempt=0;attempt<400;attempt++)
        {
            if (!JsonBusy(sync.Status())) return;
            await Task.Delay(10);
        }
        throw new TimeoutException("Episode sync did not finish.");
    }
    private static bool JsonBusy(object status) => (bool)status.GetType().GetProperty("Busy")!.GetValue(status)!;
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
