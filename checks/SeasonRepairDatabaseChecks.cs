using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Interfaces;
using Jellyfin.Database.Implementations.Locking;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ShelfCheck;
using static SeasonIdChecks;

public sealed class RepairFixtureContext(DbContextOptions<JellyfinDbContext> options,IEntityFrameworkCoreLockingBehavior locking)
    :JellyfinDbContext(options,NullLogger<JellyfinDbContext>.Instance,Mock.Of<IJellyfinDatabaseProvider>(),locking)
{
    protected override void OnModelCreating(ModelBuilder builder)
    {
        foreach(var type in builder.Model.GetEntityTypes().ToArray())builder.Ignore(type.ClrType);
        var item=builder.Entity<BaseItemEntity>();item.HasKey(value=>value.Id);
        var columns=new[]{"Id","Path","DateCreated","DateLastSaved","IsLocked"};
        foreach(var property in typeof(BaseItemEntity).GetProperties().Where(property=>!columns.Contains(property.Name)))item.Ignore(property.Name);
        var providers=builder.Entity<BaseItemProvider>();providers.HasKey(value=>new{value.ItemId,value.ProviderId});providers.Ignore(value=>value.Item);
    }
}
public static class SeasonRepairDatabaseChecks
{
    public static void Run(string root)
    {
        Directory.CreateDirectory(root);
        var options=new DbContextOptionsBuilder<JellyfinDbContext>().UseSqlite("Pooling=False;Data Source="+Path.Join(root,"fixture.db")).Options;
        var locking=new Mock<IEntityFrameworkCoreLockingBehavior>();
        locking.Setup(value=>value.OnSaveChanges(It.IsAny<JellyfinDbContext>(),It.IsAny<Action>())).Callback<JellyfinDbContext,Action>((_,save)=>save());
        var factory=new Mock<IDbContextFactory<JellyfinDbContext>>();factory.Setup(value=>value.CreateDbContext()).Returns(()=>new RepairFixtureContext(options,locking.Object));
        var id=Guid.NewGuid();var seriesId=Guid.NewGuid();var created=new DateTime(2001,2,3,4,5,6,DateTimeKind.Utc);var saved=new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc);
        using(var db=factory.Object.CreateDbContext())
        {
            db.Database.EnsureCreated();
            db.BaseItems.Add(new BaseItemEntity{Id=id,Type="Season",Path=root,DateCreated=created,DateLastSaved=saved});
            db.BaseItemProviders.AddRange(new BaseItemProvider{ItemId=id,Item=null!,ProviderId="Tvdb",ProviderValue="413215"},
                new BaseItemProvider{ItemId=id,Item=null!,ProviderId="Imdb",ProviderValue="keep"});db.SaveChanges();
        }
        var repository=new Mock<IItemRepository>();
        repository.Setup(value=>value.RetrieveItem(id)).Returns(()=>
        {
            using var db=factory.Object.CreateDbContext();var item=db.BaseItems.Single(value=>value.Id==id);
            return new Season{Id=id,SeriesId=seriesId,Path=root,Name="Keep",IndexNumber=1,DateCreated=item.DateCreated!.Value,DateLastSaved=item.DateLastSaved!.Value,
                ProviderIds=db.BaseItemProviders.Where(value=>value.ItemId==id).ToDictionary(value=>value.ProviderId,value=>value.ProviderValue)};
        });
        var manager=new Mock<ILibraryManager>();var access=new SeasonRepairAccess(repository.Object,manager.Object,factory.Object,Mock.Of<ILibraryMonitor>());
        var before=access.Read(id);var desired=new Dictionary<string,string>(before.Ids){["Tvdb"]="1970548"};
        access.Commit(before,desired,()=>{});
        using(var db=factory.Object.CreateDbContext())
        {
            var item=db.BaseItems.Single(value=>value.Id==id);
            Require(item.DateCreated==created&&item.DateLastSaved==saved&&db.BaseItemProviders.Single(value=>value.ProviderId=="Imdb").ProviderValue=="keep", "Database writer modified dates or unrelated provider rows.");
        }
        var after=access.Read(id);Require(after.Ids["Tvdb"]=="1970548","Database writer did not update the selected provider row.");
        try{access.Commit(before,before.Ids,()=>{});throw new Exception("Stale provider IDs passed CAS.");}catch(SeasonRepairConflict){}
        try{access.Commit(after,before.Ids,()=>throw new IOException("NFO installation failed"));throw new Exception("Commit ignored the NFO failure.");}catch(IOException){}
        Require(access.Read(id).Ids["Tvdb"]=="1970548","File installation failure did not roll back the database transaction.");
        access.Commit(after,before.Ids,()=>{});Require(access.Read(id).Ids["Tvdb"]=="413215","Targeted database undo failed.");
    }
}
