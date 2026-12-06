using System.Security.Cryptography;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ShelfCheck;
using static SeasonIdChecks;

public class ReadOnlySeason : Season
{
    public override Task UpdateToRepositoryAsync(ItemUpdateType type,CancellationToken token)=>throw new Exception("A read-only audit attempted to update a Jellyfin item.");
}
public class FakeSeasonResolver : ISeasonIdResolver
{
    public int Calls {get;private set;}
    public bool Block {get;set;}
    public bool ChangeNfo {get;set;}
    public TaskCompletionSource Entered {get;private set;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void BeginRun(){Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);}
    public async Task<SeasonIdEvidence> Resolve(SeasonIdSnapshot item,string provider,CancellationToken token)
    {
        Calls++;Entered.TrySetResult();
        if(Block)await Task.Delay(Timeout.Infinite,token);
        if(ChangeNfo && item.Number==1 && provider=="Tvdb")File.AppendAllText(Path.Join(item.Path!,"season.nfo")," ");
        if(item.Number==2 && provider=="Tvdb")throw new HttpRequestException("Simulated provider failure");
        return new(provider,"Verified",(provider=="Tvdb"?1970548+item.Number-1:235574+item.Number-1)?.ToString(),"Fixture confirms exact series/number/order.");
    }
}

public static class SeasonIdAuditChecks
{
    public static async Task Run(string root)
    {
        var libraryId=Guid.NewGuid();var excludedId=Guid.NewGuid();var physicalId=Guid.NewGuid();
        var collection=new CollectionFolder{Id=libraryId,PhysicalFolderIds=[physicalId]};
        var series=new Series{Id=Guid.NewGuid(),Name="Tulsa King",Path=Path.Join(root,"Shows","Tulsa"),ProviderIds=new(){["Tvdb"]="413215",["Tmdb"]="153312"}};
        var seasons=Enumerable.Range(0,4).Select(number=>new ReadOnlySeason
        {
            Id=Guid.NewGuid(),SeriesId=series.Id,Name=number==0?"Specials":"Staffel "+number,IndexNumber=number,
            Path=Path.Join(series.Path,"Season "+number),DateCreated=new DateTime(2001,2,3,4,5,6,DateTimeKind.Utc),PremiereDate=new DateTime(2020,1,1,0,0,0,DateTimeKind.Utc),
            ProviderIds=number==0?new():number==3?new(){["Tvdb"]="1970550",["Tmdb"]="235576"}:new(){["Tvdb"]="413215",["Tmdb"]="153312"}
        }).ToArray();
        foreach(var season in seasons)
        {
            Directory.CreateDirectory(season.Path);
            if(season.IndexNumber>0)File.WriteAllText(Path.Join(season.Path,"season.nfo"),"<season><title>Keep</title><tvdbid>"+season.ProviderIds["Tvdb"]+"</tvdbid><tmdbid>"+season.ProviderIds["Tmdb"]+"</tmdbid></season>");
        }
        var originals=seasons.Select(item=>(item.Id,item.DateCreated,item.PremiereDate,Ids:Json(item.ProviderIds),Bytes:NfoHash(item.Path))).ToArray();
        var entries=seasons.Cast<BaseItem>().Concat([collection,series]).ToDictionary(item=>item.Id);
        var overlap=false;var scan=false;var forbiddenCalls=0;
        var manager=EpisodeProxy.Create<ILibraryManager>((method,args)=>method.Name switch
        {
            "GetVirtualFolders"=>new List<VirtualFolderInfo>{new(){ItemId=libraryId.ToString(),Name="Shows",CollectionType=CollectionTypeOptions.tvshows,Locations=[Path.Join(root,"Shows")]}}
                .Concat(overlap?[new VirtualFolderInfo{ItemId=excludedId.ToString(),Name="Excluded",Locations=[Path.Join(root,"Shows")]}]:Array.Empty<VirtualFolderInfo>()).ToList(),
            "GetItemById"=>entries.GetValueOrDefault((Guid)args![0]!),
            "GetItemIds"=>seasons.Select(item=>item.Id).ToArray(),
            "GetItemList"=>Items((InternalItemsQuery)args![0]!),
            "get_IsScanRunning"=>scan,
            _=>Forbidden(method.Name)
        });
        object? Forbidden(string name){forbiddenCalls++;throw new Exception("Unexpected library mutation or API: "+name);}
        IReadOnlyList<BaseItem> Items(InternalItemsQuery query)
        {
            Require(query.ItemIds.Length<=100,"Season audit loaded an unbounded item batch.");
            return query.ItemIds.Select(id=>entries[id]).ToArray();
        }
        var paths=EpisodeProxy.Create<IApplicationPaths>((method,args)=>method.Name=="get_DataPath"?Path.Join(root,"Data"):throw new NotSupportedException(method.Name));
        var lifetime=EpisodeProxy.Create<IHostApplicationLifetime>((method,args)=>method.Name=="get_ApplicationStopping"?CancellationToken.None:throw new NotSupportedException(method.Name));
        var store=new SeasonIdStore(paths);var resolver=new FakeSeasonResolver();
        await using var audit=new SeasonIdAudit(manager,store,resolver,lifetime,NullLogger<SeasonIdAudit>.Instance,new SeasonIdOperationGate());
        Require(audit.Start() is not null,"Audit started without explicit library selection.");
        Require(audit.Configure(new([libraryId],true)) is null && audit.Start() is null,"Selected audit could not start.");
        Require(audit.Start() is not null && audit.Configure(new([])) is not null,"Concurrent audit/configuration was allowed.");
        await Finished(audit);
        var report=store.Report(null,null,null,null,0);
        Require(report.Run is {State:"Completed",Captured:4,Done:4} && report.Total==8,"Audit did not finish its durable season work: "+report.Run?.Message);
        Require(report.Items.Single(row=>row.Number==1&&row.Provider=="Tvdb").Status=="VerifiedWrong" &&
            report.Items.Single(row=>row.Number==2&&row.Provider=="Tvdb").Status=="ProviderError" &&
            report.Items.Where(row=>row.Number==3).All(row=>row.Status=="Correct") && report.Items.Where(row=>row.Number==0).All(row=>row.Status=="Missing"),
            "Read-only provider proof, special/missing IDs, correct IDs or per-provider isolation failed.");
        foreach(var original in originals)
        {
            var season=seasons.Single(item=>item.Id==original.Id);
            Require(season.DateCreated==original.DateCreated && season.PremiereDate==original.PremiereDate && Json(season.ProviderIds)==original.Ids && NfoHash(season.Path)==original.Bytes,
                "Read-only season audit changed identifiers, dates or NFO bytes.");
        }
        Require(forbiddenCalls==0,"Audit called a write API.");
        var previousId=store.Run()!.Id;
        resolver.Block=true;Require(audit.Start() is null,"Pause fixture failed to start.");
        // BeginRun replaces this signal in the worker; wait for its first provider request.
        for(var attempt=0;attempt<400&&store.Run()?.Phase!="Verifying";attempt++)await Task.Delay(5);
        await resolver.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        audit.Pause();await Finished(audit);
        Require(store.Run()?.State=="Paused" && audit.Configure(new([])) is not null,"Paused audit discarded its configuration lock.");
        store.Run(store.Run()! with { Environment = "ShelfCheck 1.14.0.0 |" + string.Join('|',store.Run()!.Environment.Split('|').Skip(1)) });
        resolver.Block=false;Require(audit.Start(true) is null,"Saved audit did not resume.");await Finished(audit);
        Require(store.Run()?.State=="Completed" && store.Report(previousId,null,null,null,0).Total==8,"Resume lost work or previous results.");

        resolver.ChangeNfo=true;Require(audit.Start() is null,"Conflict fixture failed to start.");await Finished(audit);
        Require(store.Report(null,null,null,null,0).Items.Where(row=>row.Number==1).All(row=>row.Status=="Conflict"),"Concurrent NFO edits were accepted as current evidence.");
        resolver.ChangeNfo=false;overlap=true;var requests=resolver.Calls;
        Require(audit.Start() is null,"Excluded-path fixture failed to start.");await Finished(audit);
        Require(store.Report(null,null,null,null,0).Items.All(row=>row.Status=="Skipped") && resolver.Calls==requests,"Overlapping excluded library was processed.");
        overlap=false;scan=true;Require(audit.Start() is null,"Waiting fixture failed to start.");
        for(var attempt=0;attempt<100&&store.Run()?.State!="Waiting";attempt++)await Task.Delay(5);
        Require(store.Run()?.State=="Waiting","Audit did not wait for an existing library scan.");
        audit.Abort();await Finished(audit);Require(store.Run()?.State=="Stopped" && audit.Start(true) is not null,"Aborted audit was silently resumed.");
        Require(typeof(SeasonIdAudit).GetMethods().All(method=>!new[]{"Apply","Repair","Undo"}.Contains(method.Name)),"Read-only audit acquired implicit repair actions.");
    }
    private static async Task Finished(SeasonIdAudit audit)
    {
        for(var attempt=0;attempt<800;attempt++)
        {
            if(!(bool)audit.Status().GetType().GetProperty("Busy")!.GetValue(audit.Status())!)return;
            await Task.Delay(5);
        }
        throw new TimeoutException("Season audit did not finish.");
    }
    private static string NfoHash(string directory)=>File.Exists(Path.Join(directory,"season.nfo"))?Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Join(directory,"season.nfo")))):"Missing";
    private static string Json(object value)=>System.Text.Json.JsonSerializer.Serialize(value);
}
