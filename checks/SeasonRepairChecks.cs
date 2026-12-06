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
    private int _writes, _observations;
    private readonly object _commit = new();
    public int Writes => Volatile.Read(ref _writes);
    public int Observations => Volatile.Read(ref _observations);
    public SeasonRepairState Read(Guid id)
    {
        var item=seasons[id];
        return new(item.Id,item.SeriesId,item.Path,item.Name,item.IndexNumber!.Value,item.DateCreated,item.DateLastSaved,item.PremiereDate,item.Overview,
            new(item.ProviderIds,StringComparer.OrdinalIgnoreCase),item.DateCreated.ToString("O")+item.PremiereDate+item.Name+item.Overview);
    }
    public void Commit(SeasonRepairState expected,Dictionary<string,string> desired,Action install)
    {
        lock (_commit)
        {
        Require(SeasonRepairAccess.SameState(expected,Read(expected.Id)),"Fixture CAS missed a concurrent edit.");
        install();
        if(FailFinal && desired.ContainsKey("Tvdb") && desired["Tvdb"]=="1970548")throw new IOException("Simulated commit failure after NFO installation");
        seasons[expected.Id].ProviderIds=new(desired,StringComparer.OrdinalIgnoreCase);Interlocked.Increment(ref _writes);
        }
    }
    public IDisposable ObserveFile(string path){Interlocked.Increment(ref _observations);return new Lease(()=>Interlocked.Decrement(ref _observations));}
    private sealed class Lease(Action dispose):IDisposable{public void Dispose()=>dispose();}
}
public class FixtureRepairResolver(Dictionary<Guid, Season> seasons):ISeasonIdResolver
{
    public bool Repairing {get;set;}
    public bool Block {get;set;}
    public bool Disagree {get;set;}
    public int DelayMilliseconds { get; set; }
    private int _active, _maxActive;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> _series = new();
    public int MaxActive => Volatile.Read(ref _maxActive);
    public TaskCompletionSource Entered {get;private set;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
    public List<Guid> Calls {get;}=[];
    public void BeginRun(){Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);_maxActive=0;_series.Clear();}
    public async Task<SeasonIdEvidence> Resolve(SeasonIdSnapshot item,string provider,CancellationToken token)
    {
        lock (Calls) Calls.Add(item.SeriesId);
        if(Repairing)
        {
            Require(!File.Exists(Path.Join(item.Path!,"season.nfo")),"Clean provider fetch still saw the old NFO.");
            Require(!seasons[item.Id].ProviderIds.ContainsKey(provider),"Clean provider fetch still saw the suspect stored ID.");
        }
        var active=Interlocked.Increment(ref _active);
        int previous;do{previous=_maxActive;if(previous>=active)break;}while(Interlocked.CompareExchange(ref _maxActive,active,previous)!=previous);
        Require(_series.AddOrUpdate(item.SeriesId,1,(_,count)=>count+1)==1,"Two jobs entered the same series concurrently.");
        try
        {
            Entered.TrySetResult();if(Block)await Task.Delay(Timeout.Infinite,token);
            if(DelayMilliseconds>0)await Task.Delay(DelayMilliseconds,token);
            return new(provider,"Verified",Disagree?"999":provider=="Tvdb"?"1970548":"235574","Fixture proof");
        }
        finally{_series.AddOrUpdate(item.SeriesId,0,(_,count)=>count-1);Interlocked.Decrement(ref _active);}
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
        Require(resolver.Calls.GroupBy(id=>id).All(group=>group.Count()==4),"Series jobs did not process exactly their selected seasons/providers.");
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

        Require(repair.StartDirect(new(Guid.NewGuid(),[],true)) is not null && repair.StartDirect(new(auditId,[])) is not null &&
            repair.StartDirect(new(auditId,[Guid.NewGuid()])) is not null,"Direct repair accepted an invalid audit or selection.");
        access.ScanRunning=true;
        Require(repair.StartDirect(new(auditId,[],true)) is null,"Direct repair could not enqueue confirmed targets.");
        var direct=journal.Run()!;
        Require(direct.Direct&&direct.Total==4&&journal.WorkBatch(direct).Count==4&&audit.Start() is not null,"Direct repair failed to create a durable bounded queue or allowed a competing audit.");
        repair.Pause();await Wait(()=>Busy(repair.Status()));
        Require(journal.Run(direct.Id)?.State=="Paused"&&journal.Report(direct.Id).Counts.GetValueOrDefault("Queued")==4,"Pause lost unprepared direct targets.");
        access.ScanRunning=false;resolver.DelayMilliseconds=60;
        Require(repair.Start(direct.Id,true) is null,"Unprepared direct queue could not resume.");await Wait(()=>Busy(repair.Status()));
        Require(journal.Report(direct.Id).Counts.GetValueOrDefault("Changed")==4&&journal.Run(direct.Id)?.Done==4&&resolver.MaxActive==2,
            "Direct repair did not use independent parallel series jobs or lost completion counts.");
        resolver.DelayMilliseconds=0;
        var directUndo=repair.PreviewUndo(direct.Id);Require(repair.Start(directUndo.Run!.Id) is null,"Direct repair undo could not start.");await Wait(()=>Busy(repair.Status()));
        Require(seasons.Values.All(item=>File.ReadAllBytes(Path.Join(item.Path,"season.nfo")).SequenceEqual(originals[item.Id])),"Direct repair did not retain byte-exact undo.");

        var stale=seasons.Values.First();File.AppendAllText(Path.Join(stale.Path,"season.nfo")," ");var writes=access.Writes;
        Require(repair.StartDirect(new(auditId,[stale.Id])) is null,"Stale direct candidate could not be queued.");
        var staleRun=journal.Run()!.Id;await Wait(()=>Busy(repair.Status()));
        Require(journal.Report(staleRun).Counts.GetValueOrDefault("Conflict")==1&&access.Writes==writes&&File.ReadAllText(Path.Join(stale.Path,"season.nfo")).EndsWith(' '),
            "Direct repair failed to detect a stale NFO before writing.");
        File.WriteAllBytes(Path.Join(stale.Path,"season.nfo"),originals[stale.Id]);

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
