using System.Text.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using Moq;
using ShelfCheck;

public static class SeasonIdChecks
{
    public static async Task Run(string root)
    {
        Directory.CreateDirectory(root);
        var path = Path.Join(root,"season.nfo");
        var xml = "<?xml version=\"1.0\"?><season><title>Keep me</title><tvdbid>413215</tvdbid><uniqueid type=\"tvdb\">413215</uniqueid><tmdbid>153312</tmdbid><uniqueid type=\"tmdb\">153312</uniqueid><dateadded>2001-02-03</dateadded></season>";
        File.WriteAllText(path,xml);
        var nfo = SeasonNfoIds.Read(root);
        Require(nfo.Error is null && nfo.Values.Length == 4 && nfo.Values.Count(value=>value.Provider=="Tvdb")==2 && File.ReadAllText(path)==xml,"NFO audit lost an ID representation or changed file bytes.");
        var snapshot = new SeasonIdSnapshot(Guid.NewGuid(),Guid.NewGuid(),"Tulsa King","Staffel 1",1,root,null,
            new() { ["Tvdb"]="413215",["Tmdb"]="153312" },new() { ["Tvdb"]="413215",["Tmdb"]="153312" },nfo,null,false);
        snapshot = snapshot with {Fingerprint=SeasonIdRules.Fingerprint(snapshot)};
        Require(SeasonIdRules.Classify(snapshot,"Tvdb",false,false).Status=="Suspect","Equal series and season identifiers were not treated as suspicion.");
        var correct = new SeasonIdEvidence("Tvdb","Verified","1970548","Exact parent/number/order proof");
        Require(SeasonIdRules.Classify(snapshot,"Tvdb",false,false,correct).Status=="VerifiedWrong","Provider-confirmed mismatch was not exposed.");
        Require(SeasonIdRules.Classify(snapshot,"Tvdb",false,false,correct with {ExpectedId="413215"}).Status=="Correct","A valid numeric series/season collision was incorrectly condemned.");
        var unavailable=correct with {Status="Unavailable",ExpectedId=null,Detail="404"};
        Require(SeasonIdRules.Classify(snapshot,"Tvdb",false,false,unavailable).Status=="Unavailable","404 alone became proof of an invalid ID.");
        var ordinary=snapshot with {SeasonIds=new(){["Tvdb"]="1970548"},Nfo=null};
        Require(SeasonIdRules.Classify(ordinary,"Tvdb",false,false).Status=="NotChecked" && SeasonIdRules.Classify(ordinary,"Tvdb",true,false).Status=="Suspect","Unchecked and duplicate IDs were misclassified.");
        Require(SeasonIdRules.Classify(ordinary,"Tmdb",false,true,correct with {Provider="Tmdb",ExpectedId="235574"}).Status=="Missing","Missing identifiers were offered as proven wrong identifiers.");
        File.WriteAllText(path,"<season><tvdbid>1970548</tvdbid><uniqueid type=\"tvdb\">413215</uniqueid></season>");
        var mixed=SeasonNfoIds.Read(root);
        Require(SeasonIdRules.Classify(ordinary with {Nfo=mixed},"Tvdb",false,false).Status=="Suspect","Conflicting legacy and uniqueid tags were ignored.");
        Require(SeasonIdRules.Fingerprint(snapshot with {Nfo=mixed})!=snapshot.Fingerprint,"NFO edits did not invalidate the snapshot fingerprint.");
        File.WriteAllText(path,"<season><uniqueid type=\"TVDBID\">413215</uniqueid><uniqueid type=\"tmdbid\">153312</uniqueid></season>");
        Require(SeasonNfoIds.Read(root).Values.Length==2,"Provider id aliases in uniqueid tags were ignored.");
        foreach(var invalid in new[]{"<season>","<!DOCTYPE season [<!ENTITY x SYSTEM 'file:///etc/passwd'>]><season><tvdbid>&x;</tvdbid></season>","<season><id>123</id></season>","<season><tvdbid><id>123</id></tvdbid></season>"})
        {
            File.WriteAllText(path,invalid);Require(SeasonNfoIds.Read(root).Error is not null,"Unsafe or ambiguous NFO XML was accepted.");
        }
        File.WriteAllText(path,new string('x',4*1024*1024+1));Require(SeasonNfoIds.Read(root).Error is not null,"Oversized NFO was read.");
        File.Delete(path);Require(!SeasonNfoIds.Read(root).Exists,"Missing NFO was not distinguished from XML failure.");
        Require(SeasonNfoIds.Read(Path.Join(root,"missing")).Error is not null,"Inaccessible/missing directory was reported as an ordinary absent NFO.");
        File.WriteAllText(path,xml);

        var paths=EpisodeProxy.Create<IApplicationPaths>((method,args)=>method.Name=="get_DataPath"?Path.Join(root,"Data"):throw new NotSupportedException(method.Name));
        var store=new SeasonIdStore(paths);Require(store.Settings().Libraries.Length==0 && store.Run() is null,"Season auditing enabled libraries by default.");
        var settings=new SeasonIdSettings([Guid.NewGuid()],true);store.Settings(settings);
        var run=new SeasonIdRun(Guid.NewGuid(),"Running","Preparing",DateTime.UtcNow,DateTime.UtcNow,settings,"scope","test");store.Run(run);
        var ids=Enumerable.Range(0,105).Select(_=>Guid.NewGuid()).ToArray();store.Enqueue(run,ids,CancellationToken.None);
        Require(store.Batch(run.Id,true).Count==100,"Season work reads were not bounded at 100.");
        foreach(var (id,index) in ids.Select((id,index)=>(id,index)))store.Capture(run.Id,snapshot with {Id=id,Number=index,Name="Staffel "+index});
        Require(store.Duplicate(run.Id,snapshot with {Id=ids[0]},"Tvdb") && store.Counts(run.Id)==(105,105,0),"Cross-season duplicate detection or collection counters failed.");
        foreach(var id in ids)store.Complete(run.Id,[SeasonIdRules.Classify(snapshot with {Id=id},"Tvdb",true,false,correct)]);
        Require(store.Counts(run.Id)==(105,105,105) && store.Report(run.Id,"VerifiedWrong","Tvdb","Tulsa",100).Items.Count==5,"Season result persistence, filtering or pagination failed.");
        var reopened=new SeasonIdStore(paths);
        Require(reopened.Run()?.State=="Paused" && reopened.Settings().VerifyAll && reopened.Batch(run.Id,false).Count==0,"Server restart lost queued/completed season work.");
        var next=run with {Id=Guid.NewGuid(),StartedUtc=DateTime.UtcNow.AddSeconds(1),State="Completed"};reopened.Run(next);
        Require(reopened.History().Count==2 && reopened.Report(run.Id,null,null,null,0).Total==105,"A new run replaced prior season proof.");

        await ProviderChecks(snapshot);
        await SeasonIdAuditChecks.Run(Path.Join(root,"Integration"));
        Console.WriteLine("Season ID checks passed: NFO safety, identifier evidence, native client adapters, bounded/resumable journals and read-only integration.");
    }

    private static async Task ProviderChecks(SeasonIdSnapshot snapshot)
    {
        var lookup=SeasonIdProviders.CreateLookup(snapshot);
        Require(lookup.ProviderIds.Count==0 && lookup.SeriesProviderIds["Tvdb"]=="413215","Metadata lookup retained the suspect season identifiers.");
        lookup.SeriesProviderIds.Clear();
        Require(snapshot.SeriesIds.Count==2 && SeasonIdProviders.CreateLookup(snapshot).SeriesProviderIds.Count==2,"Provider lookup shares or reuses the saved series identifier dictionary.");
        var reader=new SeasonIdProviders(Mock.Of<ILibraryManager>(),Mock.Of<IProviderManager>(),Mock.Of<IServiceProvider>());
        var client=new FakeTvdbSeasonClient();
        var evidence=await reader.Tvdb(client,snapshot,413215,CancellationToken.None);
        Require(evidence is {Status:"Verified",ExpectedId:"1970548"},"TVDB raw parent/number/order proof failed.");
        reader.BeginRun();client.Duplicate=true;
        Require((await reader.Tvdb(client,snapshot,413215,CancellationToken.None)).Status=="Unclear","Ambiguous TVDB matches were silently reduced to the first match.");
        reader.BeginRun();client.Duplicate=false;client.WrongParent=true;
        Require((await reader.Tvdb(client,snapshot,413215,CancellationToken.None)).Status=="Unclear","TVDB season belonging to another series was accepted.");
        reader.BeginRun();client.WrongParent=false;
        Require((await reader.Tvdb(client,snapshot with {Number=0,Order="dvd"},413215,CancellationToken.None)).Status=="Verified","DVD specials were treated as a missing number or defaulted to aired order.");
        var tmdb=new FakeTmdbSeasonClient();reader.BeginRun();
        Require((await reader.Tmdb(tmdb,snapshot,153312,CancellationToken.None)) is {Status:"Verified",ExpectedId:"235574"},"TMDB series-scoped season verification failed.");
        reader.BeginRun();tmdb.WrongExternalSeries=true;
        Require((await reader.Tmdb(tmdb,snapshot,153312,CancellationToken.None)).Status=="Unclear","Conflicting cross-provider series identity was accepted.");
        var requests=tmdb.Requests;
        Require((await reader.Tmdb(tmdb,snapshot with {Order="dvd"},153312,CancellationToken.None)).Status=="Unclear" && tmdb.Requests==requests,"Alternative TMDB order was verified as a regular season.");
        using var cancel=new CancellationTokenSource();cancel.Cancel();reader.BeginRun();
        try{await reader.Tvdb(client,snapshot,413215,cancel.Token);throw new Exception("Season provider cancellation ignored.");}
        catch(OperationCanceledException) when(cancel.IsCancellationRequested){}
        var retries=0;
        var retryReader=new SeasonIdProviders(Mock.Of<ILibraryManager>(),Mock.Of<IProviderManager>(),Mock.Of<IServiceProvider>());
        var retried=await retryReader.Request(()=>++retries<3?throw new FakeSeasonRateLimitException():Task.FromResult<object?>("done"),CancellationToken.None);
        Require(retries==3 && (string?)retried=="done","429 Retry-After was not retried within the configured attempt bound.");
        retries=0;
        try{await retryReader.Request(()=>{retries++;throw new HttpRequestException("Not found",null,System.Net.HttpStatusCode.NotFound);},CancellationToken.None);}
        catch(HttpRequestException){}
        Require(retries==1,"404 was retried like a transient provider error.");
    }
    public static void Require(bool condition,string message){if(!condition)throw new InvalidOperationException(message);}
}

public class FakeSeasonRateLimitException : Exception
{
    public int StatusCode=>429;
    public Dictionary<string,IEnumerable<string>> Headers=>new(){["Retry-After"]=["0"]};
}

public class FakeTvdbSeasonClient
{
    public bool Duplicate {get;set;}
    public bool WrongParent {get;set;}
    public Task<object> GetSeriesExtendedByIdAsync(int id,string language,CancellationToken token,object? meta,bool small)
    {
        object season=new {Id=1970548,Number=1,Type=new{Type="official"}};
        return Task.FromResult<object>(new{Id=id,Seasons=Duplicate?new[]{season,season}:new[]{season,new{Id=1970549,Number=0,Type=new{Type="dvd"}}}});
    }
    public Task<object> GetSeasonByIdAsync(int id,string language,CancellationToken token)=>Task.FromResult<object>(new
    {Id=id,SeriesId=WrongParent?123:413215,Number=id==1970549?0:1,Type=new{Type=id==1970549?"dvd":"official"}});
}
public class FakeTmdbSeasonClient
{
    public bool WrongExternalSeries {get;set;}
    public int Requests {get;private set;}
    public Task<object> GetSeriesAsync(int id,string language,string? images,string country,CancellationToken token)
    {
        Requests++;return Task.FromResult<object>(new{Id=id,ExternalIds=new{TvdbId=WrongExternalSeries?123:413215},Seasons=new[]{new{Id=235574,SeasonNumber=1}}});
    }
    public Task<object> GetSeasonAsync(int id,int number,string language,string? images,string country,CancellationToken token)
    {Requests++;return Task.FromResult<object>(new{Id=235574,SeasonNumber=number});}
}
