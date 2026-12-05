using System.Text.Json;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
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
    private EpisodeTextRun? _run;
    private bool _abort;
    private readonly EpisodeProviderThrottle _providers = new();
    private readonly SemaphoreSlim _writes = new(1);
    private DateTime _nextWrite;
    private DateTime _nextTaskProgress;
    private sealed record Scope(DateLibrary[] All, DateLibrary[] Included, string Key);
    private sealed class ScopeChanged : Exception;

    public object Status()
    {
        lock (_gate)
        {
            var run = _cancel is not null ? _run : store.Run();
            return new { Libraries = GetLibraries().Where(l => l.Eligible), Settings = store.Settings(), Run = run, Busy = _cancel is not null,
                CanResume = run is { Mode: "Sync", State: "Paused" or "Cancelled" } };
        }
    }

    public string? Configure(EpisodeTextSettings settings)
    {
        lock (_gate)
        {
            if (_cancel is not null || store.Run() is { Mode: "Sync", State: "Paused" }) return "Beende zuerst den laufenden oder pausierten Episodenabgleich.";
            if (settings.Libraries.Except(GetLibraries().Where(l => l.Eligible).Select(l => l.Id)).Any())
                return "Mindestens eine Bibliothek ist nicht mehr verfügbar.";
            store.Settings(settings with { Libraries = settings.Libraries.Distinct().Order().ToArray() });
            return null;
        }
    }

    public string? Start(bool resume = false)
    {
        lock (_gate) return StartCore(resume, null, CancellationToken.None);
    }
    private string? StartCore(bool resume, IProgress<double>? progress, CancellationToken token)
    {
        if (_cancel is not null || _disposed || lifetime.ApplicationStopping.IsCancellationRequested) return "Ein Episodenabgleich läuft bereits oder der Server wird beendet.";
        var settings = store.Settings(); var scope = GetScope(settings); var previous = store.Run();
        if (scope.Included.Length == 0) return "Wähle zuerst mindestens eine Serienbibliothek aus.";
        EpisodeTextRun run;
        if (resume)
        {
            if (previous is not { Mode: "Sync", State: "Paused" or "Cancelled" }) return "Kein fortsetzbarer direkter Abgleich vorhanden.";
            if (!SameSettings(settings, previous.Settings) || previous.Scope != scope.Key) return "Bibliotheksumfang oder Einstellungen geändert. Starte einen neuen Abgleich.";
            run = previous with { State = "Running", CurrentItem = null, Message = null, UpdatedUtc = DateTime.UtcNow };
        }
        else
        {
            if (previous is { Mode: "Sync", State: "Paused" }) return "Setze den pausierten Abgleich fort oder beende ihn zuerst.";
            run = new(DateTime.UtcNow.Ticks, "Sync", "Running", DateTime.UtcNow, settings, Scope: scope.Key, UpdatedUtc: DateTime.UtcNow);
        }
        token.ThrowIfCancellationRequested();
        store.Run(run, !resume); _run = run; _abort = false; _nextTaskProgress = DateTime.MinValue;
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.ApplicationStopping); _cancel = cancel;
        _worker = Task.Run(() => Work(scope, cancel, progress)); return null;
    }
    public void Pause() { lock (_gate) _cancel?.Cancel(); }
    public void Abort()
    {
        lock (_gate)
        {
            _abort = true;
            if (_cancel is not null) _cancel.Cancel();
            else if (store.Run() is { Mode: "Sync", State: "Paused" } run) store.Run(run with { State = "Cancelled", Message = "Lauf beendet. Gespeicherte Änderungen bleiben erhalten; Fortsetzen oder neu starten ist möglich." });
        }
    }
    public async Task RunScheduledAsync(IProgress<double> progress, CancellationToken token)
    {
        Task worker;
        lock (_gate)
        {
            var error = StartCore(store.Run() is { Mode: "Sync", State: "Paused" or "Cancelled" }, progress, token);
            if (error is not null) throw new InvalidOperationException(error);
            worker = _worker;
        }
        await worker;
        token.ThrowIfCancellationRequested();
    }
    private void Progress(string? item = null, bool completed = false)
    {
        lock (_gate) _run = _run! with { CurrentItem = item ?? _run.CurrentItem, Done = _run.Done + (completed ? 1 : 0), UpdatedUtc = DateTime.UtcNow };
    }
    private void Save(string? state = null, string? message = null)
    {
        lock (_gate)
        {
            _run = _run! with { State = state ?? _run.State, Message = message, UpdatedUtc = DateTime.UtcNow };
            store.Run(_run);
        }
    }
    private void ReportProgress(IProgress<double>? progress)
    {
        if (progress is null) return;
        lock (_gate)
        {
            if (DateTime.UtcNow < _nextTaskProgress) return;
            _nextTaskProgress = DateTime.UtcNow.AddSeconds(1);
            progress.Report(_run!.Total == 0 ? 0 : 100d * _run.Done / _run.Total);
        }
    }
    private async Task Work(Scope initialScope, CancellationTokenSource cancellation, IProgress<double>? progress)
    {
        var token = cancellation.Token;
        var originalLanguages = new ConcurrentDictionary<Guid, Lazy<Task<string?>>>();
        try
        {
            await WaitForScan(token);
            if (_run!.Phase == "Preparing")
            {
                var ids = libraries.GetItemIds(new InternalItemsQuery
                {
                    IncludeItemTypes = [BaseItemKind.Episode], IsVirtualItem = false, EnableTotalRecordCount = false,
                    TopParentIds = initialScope.Included
                        .SelectMany(l => l.PhysicalIds).Distinct().ToArray()
                });
                store.Prepare(_run with { Total = ids.Count }, ids, token);
                lock (_gate) _run = _run with { Total = ids.Count, Phase = "Processing" };
            }
            var counts = store.WorkCounts();
            lock (_gate) _run = _run with { Total = counts.Total, Done = counts.Done };
            while (true)
            {
                await WaitForScan(token);
                var scope = GetScope(_run.Settings);
                if (scope.Key != _run.Scope) throw new ScopeChanged();
                var batch = store.Batch(); if (batch.Count == 0) break;
                var items = libraries.GetItemList(new InternalItemsQuery { ItemIds = batch.Select(item => item.Id).ToArray(), EnableTotalRecordCount = false })
                    .OfType<Episode>().ToDictionary(item => item.Id);
                var buffer = new List<EpisodeTextRow>(); var bufferGate = new object(); var lastFlush = DateTime.UtcNow;
                try
                {
                    await Parallel.ForEachAsync(batch, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token }, async (pending, ct) =>
                    {
                        await WaitForScan(ct);
                        var item = items.GetValueOrDefault(pending.Id); Progress(item is null ? pending.Id.ToString() : Label(item));
                        EpisodeTextRow row;
                        if (pending.Writing is { } writing)
                            row = IsApplied(writing, item) ? writing with { Status = "Changed", Detail = writing.Detail + " | Unterbrochenen Schreibvorgang nachgeprüft." } : writing with { Status = "Proposed" };
                        else
                        {
                            try { row = await Resolve(pending.Id, item, _run.Settings, scope, originalLanguages, ct); }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                            catch (Exception ex) { row = Empty(pending.Id, item, "Failed", EpisodeTextSearch.Brief(ex)); }
                        }
                        var saved = false;
                        if (row.Status == "Proposed")
                        {
                            await _writes.WaitAsync(ct);
                            try
                            {
                                await WaitForScan(ct);
                                var freshScope = GetScope(_run.Settings); if (freshScope.Key != _run.Scope) throw new ScopeChanged();
                                var delay = _nextWrite - DateTime.UtcNow; if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
                                ct.ThrowIfCancellationRequested();
                                store.Row(row with { Status = "Writing" });
                                try { row = await Apply(row, freshScope, ct); }
                                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                                catch (Exception ex) { row = row with { Status = "Failed", Detail = row.Detail + " | " + EpisodeTextSearch.Brief(ex) }; }
                                store.Row(row); saved = true; _nextWrite = DateTime.UtcNow.AddMilliseconds(100);
                            }
                            finally { _writes.Release(); }
                        }
                        Progress(completed: true);
                        lock (bufferGate)
                        {
                            if (!saved) buffer.Add(row);
                            if (buffer.Count >= 32 || DateTime.UtcNow - lastFlush > TimeSpan.FromSeconds(1)) Flush();
                        }
                        ReportProgress(progress);
                    });
                }
                finally { lock (bufferGate) Flush(); }
                void Flush()
                {
                    if (buffer.Count > 0) { store.Rows(buffer); buffer.Clear(); }
                    Save(); lastFlush = DateTime.UtcNow;
                }
            }
            lock (_gate) _run = _run with { CurrentItem = null };
            Save("Completed", "Abgleich abgeschlossen. Gefundene passende Texte wurden direkt gespeichert."); progress?.Report(100);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Save(_abort ? "Cancelled" : "Paused", "Fortschritt gespeichert. Bereits übernommene Texte bleiben erhalten. Der Lauf kann fortgesetzt werden.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "ShelfCheck: Episodenabgleich unterbrochen.");
            Save("Paused", ex is ScopeChanged ? "Bibliotheksumfang geändert. Lauf beenden und mit der neuen Auswahl starten." : "Lauf unterbrochen: " + EpisodeTextSearch.Brief(ex));
        }
        finally
        {
            lock (_gate) { _cancel = null; cancellation.Dispose(); }
        }
    }
    private async Task WaitForScan(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        while (libraries.IsScanRunning)
        {
            lock (_gate) if (_run!.State != "Waiting") Save("Waiting");
            await Task.Delay(1000, token);
        }
        lock (_gate) if (_run!.State == "Waiting") Save("Running");
    }

    private async Task<EpisodeTextRow> Resolve(Guid id, Episode? item, EpisodeTextSettings settings, Scope scope,
        ConcurrentDictionary<Guid, Lazy<Task<string?>>> originalLanguages, CancellationToken token)
    {
        var rejection = Rejection(item, scope);
        if (rejection is not null) return Empty(id, item, "Skipped", rejection);
        var episode = item!;
        var titleNeeded = !episode.LockedFields.Contains(MetadataField.Name) && (settings.Replace || EpisodeTextSearch.MissingTitle(episode.Name, episode.Path));
        var overviewNeeded = !episode.LockedFields.Contains(MetadataField.Overview) && (settings.Replace || string.IsNullOrWhiteSpace(episode.Overview));
        if (!titleNeeded && !overviewNeeded) return Empty(id, item, "Unchanged", "Titel und Beschreibung vorhanden oder die betreffenden Felder gesperrt.");
        var before = new EpisodeTextRow(id, Label(episode), episode.Path, "Proposed", episode.Name, episode.Overview, null, null, "",
            episode.SeriesId, episode.ParentIndexNumber, episode.IndexNumber, episode.IndexNumberEnd, Identity(episode));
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
                var result = await _providers.Fetch(provider, () => provider.GetMetadata(info, ct), ct);
                return result is { HasMetadata: true, Item: not null } ?
                    new EpisodeText(result.Item.Name, result.Item.Overview, result.ResultLanguage) : null;
            }));
        var result = await EpisodeTextSearch.Run(sources, async ct =>
        {
            var series = episode.Series;
            var language = EpisodeTextSearch.NormalizeLanguage(series?.OriginalLanguage);
            if (language is not null || series is null) return language;
            return await originalLanguages.GetOrAdd(series.Id, _ => new Lazy<Task<string?>>(() => OriginalLanguage())).Value;
            async Task<string?> OriginalLanguage()
            {
                foreach (var provider in providers.GetMetadataProviders<Series>(series, libraries.GetLibraryOptions(series))
                    .OfType<IRemoteMetadataProvider<Series, SeriesInfo>>())
                {
                    try
                    {
                        var info = series.GetLookupInfo();
                        info.ProviderIds = new(info.ProviderIds, StringComparer.OrdinalIgnoreCase);
                        info.MetadataLanguage = "de";
                        var metadata = await _providers.Fetch(provider, () => provider.GetMetadata(info, ct), ct);
                        language = metadata is { HasMetadata: true, Item: not null } ?
                            EpisodeTextSearch.NormalizeLanguage(metadata.Item.OriginalLanguage) : null;
                        if (language is not null) break;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex) { notes.Add("Originalsprache / " + provider.Name + ": " + EpisodeTextSearch.Brief(ex)); }
                }
                return language;
            }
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

    private async Task<EpisodeTextRow> Apply(EpisodeTextRow row, Scope scope, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var episode = libraries.GetItemById(row.Id) as Episode;
        var rejection = Rejection(episode, scope);
        if (rejection is not null) return row with { Status = "Skipped", Detail = rejection };
        if (episode!.Path != row.Path || episode.SeriesId != row.SeriesId || episode.ParentIndexNumber != row.Season ||
            episode.IndexNumber != row.Number || episode.IndexNumberEnd != row.NumberEnd || Identity(episode) != row.Identity ||
            episode.Name != row.BeforeTitle || episode.Overview != row.BeforeOverview ||
            (row.Title is not null && episode.LockedFields.Contains(MetadataField.Name)) ||
            (row.Overview is not null && episode.LockedFields.Contains(MetadataField.Overview)))
            return row with { Status = "Conflict", Detail = "Eintrag oder Metadatensperren während der Anbieterabfrage geändert. Übersprungen; beim nächsten neuen Lauf erneut prüfen." };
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

    private string? Rejection(Episode? item, Scope scope)
    {
        if (item is null) return "Episode nicht mehr vorhanden.";
        if (item.IsVirtualItem || !item.IsFileProtocol || string.IsNullOrWhiteSpace(item.Path) || !Path.IsPathFullyQualified(item.Path))
            return "Keine lokale, vorhandene Episode mit absolutem Dateisystempfad.";
        if (item.IsLocked) return "Metadaten dieser Episode sind gesperrt.";
        if (item.IndexNumber is null || item.ParentIndexNumber is null || item.Series is null)
            return "Serienzuordnung, Staffelnummer oder Episodennummer fehlt. Zuerst in Jellyfin zuordnen.";
        if (scope.All.Where(l => !scope.Included.Any(included => included.Id == l.Id)).Any(l => l.Paths.Any(root => Contains(root, item.Path))))
            return "Pfad gehört auch zu einer nicht freigegebenen Bibliothek.";
        if (!scope.Included.Any(l => l.Paths.Any(root => Contains(root, item.Path))))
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

    private Scope GetScope(EpisodeTextSettings settings)
    {
        var all = GetLibraries().OrderBy(l => l.Id).Select(l => l with
        {
            Paths = l.Paths.Order(StringComparer.Ordinal).ToArray(), PhysicalIds = l.PhysicalIds.Order().ToArray()
        }).ToArray();
        var included = all.Where(l => l.Eligible && settings.Libraries.Contains(l.Id)).ToArray();
        var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            settings.Replace, Libraries = settings.Libraries.Order(),
            Shape = all.Select(l => new { l.Id, l.Paths, l.PhysicalIds, l.Eligible })
        })));
        return new(all, included, key);
    }

    private static bool IsApplied(EpisodeTextRow row, Episode? episode) => episode is not null &&
        episode.Id == row.Id && episode.Path == row.Path && episode.SeriesId == row.SeriesId &&
        episode.ParentIndexNumber == row.Season && episode.IndexNumber == row.Number && episode.IndexNumberEnd == row.NumberEnd &&
        Identity(episode) == row.Identity && episode.Name == (row.Title?.Text ?? row.BeforeTitle) &&
        episode.Overview == (row.Overview?.Text ?? row.BeforeOverview);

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

public sealed class EpisodeTextTask(EpisodeTextSync sync) : IScheduledTask
{
    public string Name => "Episodentexte prüfen";
    public string Key => "ShelfCheckEpisodeTexts";
    public string Category => "ShelfCheck";
    public string Description => "Ergänzt Episodentitel und Beschreibungen in freigegebenen Bibliotheken: Deutsch, Englisch, Originalsprache. Speichert passende Texte direkt und setzt pausierte Läufe fort.";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];
    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken) => sync.RunScheduledAsync(progress, cancellationToken);
}
