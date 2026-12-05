using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ShelfCheck;
using static SeasonIdChecks;

public class FixtureRepairAccess(Dictionary<Guid, Season> seasons) : ISeasonRepairAccess
{
    public bool ScanRunning { get; set; }
    public bool FailFinal { get; set; }
    public int Writes { get; private set; }
    public int Observations { get; private set; }
    public SeasonRepairState Read(Guid id)
    {
        var item=seasons[id];
        return new(item.Id,item.SeriesId,item.Path,item.Name,item.IndexNumber!.Value,item.DateCreated,item.DateLastSaved,item.PremiereDate,item.Overview,
            new(item.ProviderIds,StringComparer.OrdinalIgnoreCase),item.DateCreated.ToString("O")+item.PremiereDate+item.Name+item.Overview);
    }
    public void Commit(SeasonRepairState expected,Dictionary<string,string> desired,Action install)
    {
        Require(SeasonRepairAccess.SameState(expected,Read(expected.Id)),"Fixture CAS missed a concurrent edit.");
        install();
        if(FailFinal && desired.ContainsKey("Tvdb") && desired["Tvdb"]=="1970548")throw new IOException("Simulated commit failure after NFO installation");
        seasons[expected.Id].ProviderIds=new(desired,StringComparer.OrdinalIgnoreCase);Writes++;
    }
    public IDisposable ObserveFile(string path){Observations++;return new Lease(()=>Observations--);}
    private sealed class Lease(Action dispose):IDisposable{public void Dispose()=>dispose();}
}
public class FixtureRepairResolver(Dictionary<Guid, Season> seasons):ISeasonIdResolver
{
    public bool Repairing {get;set;}
    public bool Block {get;set;}
    public bool Disagree {get;set;}
    public TaskCompletionSource Entered {get;private set;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
    public List<Guid> Calls {get;}=[];
    public void BeginRun(){Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);}
    public async Task<SeasonIdEvidence> Resolve(SeasonIdSnapshot item,string provider,CancellationToken token)
    {
        Calls.Add(item.SeriesId);
        if(Repairing)
        {
            Require(!File.Exists(Path.Join(item.Path!,"season.nfo")),"Clean provider fetch still saw the old NFO.");
            Require(!seasons[item.Id].ProviderIds.ContainsKey(provider),"Clean provider fetch still saw the suspect stored ID.");
        }
        Entered.TrySetResult();if(Block)await Task.Delay(Timeout.Infinite,token);
        return new(provider,"Verified",Disagree?"999":provider=="Tvdb"?"1970548":"235574","Fixture proof");
    }
}
public static class SeasonRepairChecks
{
    public static async Task Run(string root)
    {
        var libraryId=Guid.NewGuid();var folder=new CollectionFolder{Id=libraryId,PhysicalFolderIds=[Guid.NewGuid()]};
        var seasons=new Dictionary<Guid,Season>();var entries=new Dictionary<Guid,BaseItem>{{folder.Id,folder}};
        var originals=new Dictionary<Guid,byte[]>();
        for(var number=0;number<2;number++)
        {
            var series=new Series{Id=Guid.NewGuid(),Name="Series "+number,ProviderIds=new(){["Tvdb"]="413215",["Tmdb"]="153312"}};entries[series.Id]=series;
            for(var seasonNumber=1;seasonNumber<=2;seasonNumber++)
            {
                var season=new ReadOnlySeason{Id=Guid.NewGuid(),SeriesId=series.Id,IndexNumber=seasonNumber,Name="Staffel "+seasonNumber,
                    Path=Path.Join(root,"Media",number.ToString(),seasonNumber.ToString()),DateCreated=new DateTime(2001,2,3,4,5,6,DateTimeKind.Utc),DateLastSaved=new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc),
                    PremiereDate=new DateTime(2022,1,1,0,0,0,DateTimeKind.Utc),Overview="Keep plot",ProviderIds=new(){["Tvdb"]="413215",["Tmdb"]="153312",["Imdb"]="keep"}};
                seasons[season.Id]=season;entries[season.Id]=season;Directory.CreateDirectory(season.Path);
                var bytes=Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><season><!--keep--><title>Keep title</title><dateadded>2001-02-03 04:05:06</dateadded><premiered>2022-01-01</premiered><resume><position>42</position></resume><thumb>keep.jpg</thumb><tvdbid>413215</tvdbid><uniqueid type=\"TVDBID\" default=\"true\">413215</uniqueid><tmdbid>153312</tmdbid><uniqueid type=\"tmdb\">153312</uniqueid></season>");
                File.WriteAllBytes(Path.Join(season.Path,"season.nfo"),bytes);originals[season.Id]=bytes;
            }
        }
        var manager=EpisodeProxy.Create<ILibraryManager>((method,args)=>method.Name switch
        {
            "GetVirtualFolders"=>new List<VirtualFolderInfo>{new(){ItemId=libraryId.ToString(),Name="Shows",CollectionType=CollectionTypeOptions.tvshows,Locations=[Path.Join(root,"Media")]}},
            "GetItemById"=>entries.GetValueOrDefault((Guid)args![0]!),
            "GetItemIds"=>Ids((InternalItemsQuery)args![0]!),
            "GetItemList"=>((InternalItemsQuery)args![0]!).ItemIds.Select(id=>entries[id]).ToArray(),
            "get_IsScanRunning"=>false,
            _=>throw new Exception("Unexpected library API / episode access: "+method.Name)
        });
        IReadOnlyList<Guid> Ids(InternalItemsQuery query)
        {Require(query.IncludeItemTypes.SequenceEqual([Jellyfin.Data.Enums.BaseItemKind.Season]),"Repair requested episode enumeration.");return seasons.Keys.ToArray();}
        var paths=EpisodeProxy.Create<IApplicationPaths>((method,args)=>method.Name=="get_DataPath"?Path.Join(root,"Data"):throw new NotSupportedException());
        var lifetime=EpisodeProxy.Create<IHostApplicationLifetime>((method,args)=>method.Name=="get_ApplicationStopping"?CancellationToken.None:throw new NotSupportedException());
        var audits=new SeasonIdStore(paths);var gate=new SeasonIdOperationGate();var resolver=new FixtureRepairResolver(seasons);var access=new FixtureRepairAccess(seasons);
        await using var audit=new SeasonIdAudit(manager,audits,resolver,lifetime,NullLogger<SeasonIdAudit>.Instance,gate);
        var journal=new SeasonRepairStore(paths);
        await using var repair=new SeasonIdRepair(audit,audits,journal,access,resolver,gate,lifetime,NullLogger<SeasonIdRepair>.Instance);
        Require(audit.Configure(new([libraryId],true)) is null && audit.Start() is null,"Repair fixture audit failed.");await Wait(()=>Busy(audit.Status()));
        var auditId=audits.Run()!.Id;
        var preview=repair.Preview(new(auditId,[],true));
        Require(preview.Total==4 && access.Writes==0 && seasons.Values.All(item=>File.ReadAllBytes(Path.Join(item.Path,"season.nfo")).SequenceEqual(originals[item.Id])),"Repair preview modified user data.");
        Require(repair.Start(Guid.NewGuid()) is not null,"Repair accepted an unknown confirmation token.");
        resolver.Calls.Clear();resolver.Repairing=true;
        Require(repair.Start(preview.Run!.Id) is null && audit.Start() is not null,"Repair failed to start or audit overlapped the writer.");await Wait(()=>Busy(repair.Status()));
        var result=journal.Report(preview.Run.Id);
        Require(result.Counts.GetValueOrDefault("Changed")==4,"Repair did not finish: "+string.Join(" | ",result.Items.Select(row=>row.Status+":"+row.Detail)));
        Require(resolver.Calls.Chunk(4).All(chunk=>chunk.Distinct().Count()==1),"Staffels were not processed series by series.");
        foreach(var item in seasons.Values)
        {
            Require(item.ProviderIds["Tvdb"]=="1970548"&&item.ProviderIds["Tmdb"]=="235574"&&item.ProviderIds["Imdb"]=="keep"&&item.DateCreated.Year==2001,"Repair changed unrelated metadata.");
            var document=XDocument.Load(Path.Join(item.Path,"season.nfo"));
            Require(document.Root!.Element("resume")!.Element("position")!.Value=="42"&&document.Root.Element("thumb")!.Value=="keep.jpg"&&document.Root.Element("dateadded")!.Value=="2001-02-03 04:05:06", "NFO regeneration changed protected values.");
            var read=SeasonNfoIds.Read(item.Path);Require(read.Values.All(value=>value.Value==(value.Provider=="Tvdb"?"1970548":"235574")),"Fresh NFO retained a stale ID alias.");
        }
        var undo=repair.PreviewUndo(preview.Run.Id);Require(repair.Start(undo.Run!.Id) is null,"Undo could not start.");await Wait(()=>Busy(repair.Status()));
        Require(journal.Report(undo.Run.Id).Counts.GetValueOrDefault("Restored")==4,"Undo failed.");
        Require(seasons.Values.All(item=>item.ProviderIds["Tvdb"]=="413215"&&File.ReadAllBytes(Path.Join(item.Path,"season.nfo")).SequenceEqual(originals[item.Id])),"Undo did not restore exact NFO bytes and IDs.");

        var one=seasons.Values.First();var plan=repair.Preview(new(auditId,[one.Id]));resolver.Disagree=true;
        Require(repair.Start(plan.Run!.Id) is null,"Failure fixture failed to start.");await Wait(()=>Busy(repair.Status()));resolver.Disagree=false;
        Require(journal.Report(plan.Run.Id).Counts.GetValueOrDefault("Conflict")==1&&one.ProviderIds["Tvdb"]=="413215"&&File.ReadAllBytes(Path.Join(one.Path,"season.nfo")).SequenceEqual(originals[one.Id]),"Provider disagreement did not roll back cleanly.");
        plan=repair.Preview(new(auditId,[one.Id]));access.FailFinal=true;
        Require(repair.Start(plan.Run!.Id) is null,"Commit failure fixture failed.");await Wait(()=>Busy(repair.Status()));access.FailFinal=false;
        Require(one.ProviderIds["Tvdb"]=="413215"&&File.ReadAllBytes(Path.Join(one.Path,"season.nfo")).SequenceEqual(originals[one.Id]),"Failed commit left its new NFO or reset IDs behind.");

        plan=repair.Preview(new(auditId,[one.Id]));resolver.Block=true;Require(repair.Start(plan.Run!.Id) is null,"Pause fixture failed.");
        for(var attempt=0;attempt<400&&one.ProviderIds.ContainsKey("Tvdb");attempt++)await Task.Delay(5);
        repair.Pause();await Wait(()=>Busy(repair.Status()));resolver.Block=false;
        Require(journal.Run(plan.Run.Id)?.State=="Paused"&&one.ProviderIds["Tvdb"]=="413215"&&File.ReadAllBytes(Path.Join(one.Path,"season.nfo")).SequenceEqual(originals[one.Id]),"Pause did not restore an in-flight reset.");
        Require(repair.Start(plan.Run.Id,true) is null,"Repair could not resume after cancellation.");await Wait(()=>Busy(repair.Status()));
        Require(journal.Report(plan.Run.Id).Counts.GetValueOrDefault("Changed")==1,"Resumed repair did not complete.");
        File.AppendAllText(Path.Join(one.Path,"season.nfo")," ");
        try{repair.PreviewUndo(plan.Run.Id);throw new Exception("Undo accepted a foreign NFO edit.");}catch(SeasonRepairConflict){}
        Require(access.Observations==0,"File watcher suppression leaked.");
        var row=journal.Report(plan.Run.Id).Items[0];journal.Row(plan.Run.Id,row with{Status="Writing"});journal.Run(journal.Run(plan.Run.Id)! with{State="Running"});
        var reopened=new SeasonRepairStore(paths);Require(reopened.Run(plan.Run.Id)?.State=="Paused"&&reopened.Report(plan.Run.Id).Counts.GetValueOrDefault("RecoveryRequired")==1,"Server restart trusted an incomplete write as a completed repair.");
        // Simulate a crash after the persisted reset and NFO removal, before the final commit.
        File.Delete(Path.Join(one.Path,"season.nfo"));one.ProviderIds.Remove("Tvdb");one.ProviderIds.Remove("Tmdb");
        var recovery=repair.PreviewUndo(plan.Run.Id);Require(repair.Start(recovery.Run!.Id) is null,"Interrupted reset recovery could not start.");await Wait(()=>Busy(repair.Status()));
        Require(journal.Report(recovery.Run.Id).Counts.GetValueOrDefault("Restored")==1&&one.ProviderIds["Tvdb"]=="413215"&&File.ReadAllBytes(Path.Join(one.Path,"season.nfo")).SequenceEqual(originals[one.Id]),"Interrupted reset did not recover its exact original data.");
        // An interrupted undo must mark the original operation as recoverable as well.
        journal.Row(plan.Run.Id,row with{Status="Changed"});
        var interruptedUndo=new SeasonRepairRun(Guid.NewGuid(),auditId,"Undo","Running",DateTime.UtcNow,DateTime.UtcNow,1,SourceRun:plan.Run.Id);
        journal.Run(interruptedUndo);journal.Row(interruptedUndo.Id,row with{Status="Writing",Phase="UndoWriting"});
        var restarted=new SeasonRepairStore(paths);_ = restarted.History();
        Require(restarted.Row(plan.Run.Id,one.Id)?.Status=="RecoveryRequired","Interrupted undo did not propagate recovery to its original repair.");
        var undoRecovery=repair.PreviewUndo(interruptedUndo.Id);Require(repair.Start(undoRecovery.Run!.Id) is null,"Interrupted undo could not be recovered.");await Wait(()=>Busy(repair.Status()));
        Require(journal.Report(undoRecovery.Run.Id).Counts.GetValueOrDefault("Restored")==1,"Interrupted undo recovery did not complete.");
        SeasonRepairDatabaseChecks.Run(Path.Join(root,"Database"));
        Console.WriteLine("Season repair checks passed: explicit preview, series grouping, reset/fetch/recreate, exact undo, protected values, failures, pause/resume and crash journal.");
    }
    private static bool Busy(object status)=>(bool)status.GetType().GetProperty("Busy")!.GetValue(status)!;
    private static async Task Wait(Func<bool> busy)
    {for(var attempt=0;attempt<1200;attempt++){if(!busy())return;await Task.Delay(5);}throw new TimeoutException("Repair fixture did not finish.");}
}
