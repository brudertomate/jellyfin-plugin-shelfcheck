using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace ShelfCheck;

public sealed class Plugin(IApplicationPaths paths, IXmlSerializer serializer)
    : BasePlugin<BasePluginConfiguration>(paths, serializer), IHasWebPages
{
    public override string Name => "ShelfCheck";
    public override Guid Id => new("787553a2-52ba-476a-8393-8c5d2fe89ce5");
    public override string Description => "Prüft Medienbestand und Staffelkennungen, gleicht Datumswerte ab und ergänzt Episodentexte.";
    public IEnumerable<PluginPageInfo> GetPages() =>
        [new() { Name = Name, EmbeddedResourcePath = "ShelfCheck.Dashboard.html", EnableInMainMenu = true, MenuIcon = "fact_check" }];
}

public sealed class Services : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddSingleton<ReportStore>().AddSingleton<ScanControl>().AddSingleton<DateRunStore>().AddSingleton<DateSync>()
            .AddSingleton<FindingActions>().AddSingleton<PosterFallback>().AddSingleton<PlaceholderIndex>()
            .AddSingleton<HomeOrderStore>().AddScoped<HomeOrderFilter>()
            .AddSingleton<EpisodeTextStore>().AddSingleton<EpisodeTextSync>()
            .AddSingleton<SeasonIdStore>().AddSingleton<ISeasonIdResolver, SeasonIdProviders>().AddSingleton<SeasonIdAudit>()
            .AddSingleton<SeasonIdOperationGate>().AddSingleton<SeasonRepairStore>().AddSingleton<ISeasonRepairAccess, SeasonRepairAccess>().AddSingleton<SeasonIdRepair>();
        services.Configure<MvcOptions>(options => options.Filters.AddService<HomeOrderFilter>());
    }
}
