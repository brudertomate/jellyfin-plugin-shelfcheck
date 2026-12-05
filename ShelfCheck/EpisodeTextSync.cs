using System.Text.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ShelfCheck;

public sealed class EpisodeTextSync(ILibraryManager libraries, IProviderManager providers, EpisodeTextStore store,
    IHostApplicationLifetime lifetime, ILogger<EpisodeTextSync> logger) : IAsyncDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource? _cancel;
    private Task _worker = Task.CompletedTask;
    private bool _disposed;

    public object Status()
    {
        lock (_gate) return new { Libraries = GetLibraries().Where(l => l.Eligible), Settings = store.Settings(), Run = store.Run(), Busy = _cancel is not null };
    }

    public string? Configure(EpisodeTextSettings settings)
    {
        lock (_gate)
        {
            if (_cancel is not null) return "Warte auf das Ende des laufenden Episodenabgleichs.";
            if (settings.Libraries.Except(GetLibraries().Where(l => l.Eligible).Select(l => l.Id)).Any())
                return "Mindestens eine Bibliothek ist nicht mehr verfügbar.";
            store.Settings(settings with { Libraries = settings.Libraries.Distinct().Order().ToArray() });
            return null;
        }
    }

    public string? Start(bool apply, long? previewId = null)
    {
        lock (_gate)
        {
            if (_cancel is not null || _disposed || lifetime.ApplicationStopping.IsCancellationRequested)
                return "Ein Episodenabgleich läuft bereits oder der Server wird beendet.";
            var settings = store.Settings();
            if (!GetLibraries().Any(l => l.Eligible && settings.Libraries.Contains(l.Id)))
                return "Wähle zuerst mindestens eine Serienbibliothek aus.";
            var run = store.Run();
            if (apply && (run is not { Mode: "Preview", State: "Completed" } || run.Id != previewId ||
                !SameSettings(settings, run.Settings))) return "Erstelle zuerst eine vollständige Vorschau mit den aktuellen Einstellungen.";
            run = apply ? run! with { Mode = "Apply", State = "Running", Done = 0, CurrentItem = null, Message = null,
                Total = store.Report("Proposed", 0, 0).Total } :
                new(DateTime.UtcNow.Ticks, "Preview", "Running", DateTime.UtcNow, settings);
            store.Run(run, !apply);
            _cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
            var cancellation = _cancel;
            _worker = Task.Run(() => Work(run, cancellation));
            return null;
        }
    }

    public void Abort() { lock (_gate) _cancel?.Cancel(); }

    private async Task Work(EpisodeTextRun initial, CancellationTokenSource cancellation)
    {
        var run = initial;
        var token = cancellation.Token;
        var originalLanguages = new Dictionary<Guid, string?>();
        try
        {
            await WaitForScan();
            if (run.Mode == "Preview")
            {
                var ids = libraries.GetItemIds(new InternalItemsQuery
                {
                    IncludeItemTypes = [BaseItemKind.Episode], IsVirtualItem = false, EnableTotalRecordCount = false,
                    TopParentIds = GetLibraries().Where(l => l.Eligible && run.Settings.Libraries.Contains(l.Id))
                        .SelectMany(l => l.PhysicalIds).Distinct().ToArray()
                });
                run = run with { Total = ids.Count };
                store.Run(run);
                foreach (var id in ids)
                {
                    await WaitForScan();
                    var item = libraries.GetItemById(id) as Episode;
                    run = run with { CurrentItem = item is null ? id.ToString() : Label(item) };
                    store.Run(run);
                    EpisodeTextRow row;
                    try { row = await Preview(id, item, run.Settings, originalLanguages, token); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "ShelfCheck: Episodenvorschau für {ItemId} fehlgeschlagen.", id);
                        row = Empty(id, item, "Failed", EpisodeTextSearch.Brief(ex));
                    }
                    store.Row(row);
                    run = run with { Done = run.Done + 1 };
                    store.Run(run);
                    await Task.Delay(100, token);
                }
            }
            else
            {
                while (true)
                {
                    var batch = store.Report("Proposed", 0).Items;
                    if (batch.Count == 0) break;
                    foreach (var row in batch)
                    {
                        await WaitForScan();
                        run = run with { CurrentItem = row.Name };
                        store.Run(run);
                        EpisodeTextRow result;
                        try { result = await Apply(row, run.Settings, token); }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch (Exception ex) { result = row with { Status = "Failed", Detail = row.Detail + " | " + EpisodeTextSearch.Brief(ex) }; }
                        store.Row(result);
                        run = run with { Done = run.Done + 1 };
                        store.Run(run);
                        await Task.Delay(100, token);
                    }
                }
            }
            run = run with { State = "Completed", CurrentItem = null };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            run = run with { State = "Cancelled", Message = "Abgebrochen. Bereits gespeicherte Änderungen bleiben erhalten. Für weitere Änderungen eine neue Vorschau starten." };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "ShelfCheck: Episodenabgleich fehlgeschlagen.");
            run = run with { State = "Failed", Message = EpisodeTextSearch.Brief(ex) };
        }
        finally
        {
            try { store.Run(run); }
            finally { lock (_gate) { _cancel = null; cancellation.Dispose(); } }
        }

        async Task WaitForScan()
        {
            token.ThrowIfCancellationRequested();
            while (libraries.IsScanRunning)
            {
                run = run with { State = "Waiting" };
                store.Run(run);
                await Task.Delay(1000, token);
            }
            run = run with { State = "Running" };
        }
    }

    private async Task<EpisodeTextRow> Preview(Guid id, Episode? item, EpisodeTextSettings settings,
        Dictionary<Guid, string?> originalLanguages, CancellationToken token)
    {
        var rejection = Rejection(item, settings);
        if (rejection is not null) return Empty(id, item, "Skipped", rejection);
        var episode = item!;
        var before = new EpisodeTextRow(id, Label(episode), episode.Path, "Proposed", episode.Name, episode.Overview, null, null, "",
            episode.SeriesId, episode.ParentIndexNumber, episode.IndexNumber, episode.IndexNumberEnd, Identity(episode));
        var titleNeeded = !episode.LockedFields.Contains(MetadataField.Name) && (settings.Replace || EpisodeTextSearch.MissingTitle(episode.Name, episode.Path));
        var overviewNeeded = !episode.LockedFields.Contains(MetadataField.Overview) && (settings.Replace || string.IsNullOrWhiteSpace(episode.Overview));
        if (!titleNeeded && !overviewNeeded) return Empty(id, item, "Unchanged", "Titel und Beschreibung vorhanden oder die betreffenden Felder gesperrt.");
        var notes = new List<string>();
        var sources = providers.GetMetadataProviders<Episode>(episode, libraries.GetLibraryOptions(episode))
            .OfType<IRemoteMetadataProvider<Episode, EpisodeInfo>>()
            .Select(provider => new EpisodeTextSource(provider.Name, async (language, ct) =>
            {
                // Fresh lookup data per call: providers may mutate it while resolving identifiers.
                var info = episode.GetLookupInfo();
                info.ProviderIds = new(info.ProviderIds, StringComparer.OrdinalIgnoreCase);
                info.SeriesProviderIds = new(info.SeriesProviderIds, StringComparer.OrdinalIgnoreCase);
                info.SeasonProviderIds = new(info.SeasonProviderIds, StringComparer.OrdinalIgnoreCase);
                info.MetadataLanguage = language;
                info.MetadataCountryCode = language.StartsWith("de", StringComparison.OrdinalIgnoreCase) ? "DE" : null;
                var result = await provider.GetMetadata(info, ct);
                return result is { HasMetadata: true, Item: not null } ?
                    new EpisodeText(result.Item.Name, result.Item.Overview, result.ResultLanguage) : null;
            }));
        var result = await EpisodeTextSearch.Run(sources, async ct =>
        {
            var series = episode.Series;
            var language = EpisodeTextSearch.NormalizeLanguage(series?.OriginalLanguage);
            if (language is not null || series is null) return language;
            if (originalLanguages.TryGetValue(series.Id, out language)) return language;
            foreach (var provider in providers.GetMetadataProviders<Series>(series, libraries.GetLibraryOptions(series))
                .OfType<IRemoteMetadataProvider<Series, SeriesInfo>>())
            {
                try
                {
                    var info = series.GetLookupInfo();
                    info.ProviderIds = new(info.ProviderIds, StringComparer.OrdinalIgnoreCase);
                    info.MetadataLanguage = "de";
                    var metadata = await provider.GetMetadata(info, ct);
                    language = metadata is { HasMetadata: true, Item: not null } ?
                        EpisodeTextSearch.NormalizeLanguage(metadata.Item.OriginalLanguage) : null;
                    if (language is not null) break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { notes.Add("Originalsprache / " + provider.Name + ": " + EpisodeTextSearch.Brief(ex)); }
            }
            originalLanguages[series.Id] = language;
            return language;
        }, titleNeeded, overviewNeeded, token);
        var providerErrors = result.HasErrors || notes.Count > 0;
        notes.AddRange(result.Notes);
        if (titleNeeded && result.Title is null) notes.Add("Kein Episodentitel gefunden; vorhandener Wert bleibt erhalten.");
        if (overviewNeeded && result.Overview is null) notes.Add("Keine Episodenbeschreibung gefunden; vorhandener Wert bleibt erhalten.");
        var title = result.Title?.Text != before.BeforeTitle ? result.Title : null;
        var overview = result.Overview?.Text != before.BeforeOverview ? result.Overview : null;
        var found = (!titleNeeded || result.Title is not null) && (!overviewNeeded || result.Overview is not null);
        return before with
        {
            Status = title is not null || overview is not null ? "Proposed" : found ? "Unchanged" : providerErrors ? "Failed" : "Missing",
            Title = title, Overview = overview, Detail = string.Join(" | ", notes)
        };
    }

    private async Task<EpisodeTextRow> Apply(EpisodeTextRow row, EpisodeTextSettings settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var episode = libraries.GetItemById(row.Id) as Episode;
        var rejection = Rejection(episode, settings);
        if (rejection is not null) return row with { Status = "Skipped", Detail = rejection };
        if (episode!.Path != row.Path || episode.SeriesId != row.SeriesId || episode.ParentIndexNumber != row.Season ||
            episode.IndexNumber != row.Number || episode.IndexNumberEnd != row.NumberEnd || Identity(episode) != row.Identity ||
            episode.Name != row.BeforeTitle || episode.Overview != row.BeforeOverview ||
            (row.Title is not null && episode.LockedFields.Contains(MetadataField.Name)) ||
            (row.Overview is not null && episode.LockedFields.Contains(MetadataField.Overview)))
            return row with { Status = "Conflict", Detail = "Eintrag oder Metadatensperren seit der Vorschau geändert. Neue Vorschau erforderlich." };
        if (row.Title is not null) episode.Name = row.Title.Text;
        if (row.Overview is not null) episode.Overview = row.Overview.Text;
        try { await episode.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None); }
        catch
        {
            episode.Name = row.BeforeTitle;
            episode.Overview = row.BeforeOverview;
            throw;
        }
        return row with { Status = "Changed" };
    }

    private string? Rejection(Episode? item, EpisodeTextSettings settings)
    {
        if (item is null) return "Episode nicht mehr vorhanden.";
        if (item.IsVirtualItem || !item.IsFileProtocol || string.IsNullOrWhiteSpace(item.Path) || !Path.IsPathFullyQualified(item.Path))
            return "Keine lokale, vorhandene Episode mit absolutem Dateisystempfad.";
        if (item.IsLocked) return "Metadaten dieser Episode sind gesperrt.";
        if (item.IndexNumber is null || item.ParentIndexNumber is null || item.Series is null)
            return "Serienzuordnung, Staffelnummer oder Episodennummer fehlt. Zuerst in Jellyfin zuordnen.";
        var all = GetLibraries();
        if (all.Where(l => !settings.Libraries.Contains(l.Id)).Any(l => l.Paths.Any(root => Contains(root, item.Path))))
            return "Pfad gehört auch zu einer nicht freigegebenen Bibliothek.";
        if (!all.Where(l => l.Eligible && settings.Libraries.Contains(l.Id)).Any(l => l.Paths.Any(root => Contains(root, item.Path))))
            return "Episode liegt außerhalb der freigegebenen Bibliotheken.";
        return null;
    }

    private DateLibrary[] GetLibraries() => libraries.GetVirtualFolders(false).Where(f => Guid.TryParse(f.ItemId, out _)).Select(f =>
    {
        var id = Guid.Parse(f.ItemId);
        var physical = (libraries.GetItemById(id) as CollectionFolder)?.PhysicalFolderIds ?? [];
        return new DateLibrary(id, f.Name, f.Locations.Where(Path.IsPathFullyQualified).ToArray(), physical,
            physical.Length > 0 && f.CollectionType is null or CollectionTypeOptions.mixed or CollectionTypeOptions.tvshows,
            f.CollectionType?.ToString() ?? "mixed");
    }).ToArray();

    private static bool Contains(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    private static string Identity(Episode item) => JsonSerializer.Serialize(new
    {
        Episode = item.ProviderIds.OrderBy(pair => pair.Key), Series = item.Series?.ProviderIds.OrderBy(pair => pair.Key),
        Order = item.Series?.DisplayOrder, item.ParentId, item.SeasonId, ResolvedSeriesId = item.Series?.Id
    });
    private static string Label(Episode item) => $"{item.SeriesName ?? item.Series?.Name} · S{item.ParentIndexNumber:00}E{item.IndexNumber:00} · {item.Name}";
    private static EpisodeTextRow Empty(Guid id, Episode? item, string status, string detail) =>
        new(id, item is null ? id.ToString() : Label(item), item?.Path, status, item?.Name, item?.Overview, null, null, detail);
    public static bool SameSettings(EpisodeTextSettings first, EpisodeTextSettings second) =>
        first.Replace == second.Replace && first.Libraries.Order().SequenceEqual(second.Libraries.Order());

    public async ValueTask DisposeAsync()
    {
        Task worker;
        lock (_gate) { _disposed = true; _cancel?.Cancel(); worker = _worker; }
        await worker;
    }
}
