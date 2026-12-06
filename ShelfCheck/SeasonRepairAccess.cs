using System.Security.Cryptography;
using System.Text.Json;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ShelfCheck;

public sealed class SeasonRepairAccess(IItemRepository repository, ILibraryManager libraries,
    IDbContextFactory<JellyfinDbContext> database, ILibraryMonitor monitor) : ISeasonRepairAccess
{
    private readonly object _writes = new();
    public bool ScanRunning => libraries.IsScanRunning;
    public SeasonRepairState Read(Guid id)
    {
        if (typeof(Season).Assembly.GetName().Version != new Version(12, 4, 0, 0))
            throw new SeasonRepairConflict("Der gezielte Schreibadapter unterstützt ausschließlich Jellyfin 12.4.0.0.");
        var season = repository.RetrieveItem(id) as Season ?? throw new SeasonRepairConflict("Staffel ist nicht mehr vorhanden.");
        if (season.IsVirtualItem || season.IsLocked || season.LockedFields.Length > 0 || season.IndexNumber is null || season.SeriesId == Guid.Empty)
            throw new SeasonRepairConflict("Virtuelle, gesperrte oder nicht eindeutig zugeordnete Staffel wird nicht repariert.");
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            season.Id,
            season.SeriesId,
            season.ParentId,
            season.Path,
            season.IndexNumber,
            season.DateCreated,
            season.PremiereDate,
            season.Name,
            season.Overview,
            season.OriginalTitle,
            season.ProductionYear,
            season.IsLocked,
            season.LockedFields,
            Images = season.ImageInfos.OrderBy(image => image.Type).ThenBy(image => image.Path).ToArray()
        })));
        return new(season.Id, season.SeriesId, season.Path, season.Name, season.IndexNumber.Value, season.DateCreated,
            season.DateLastSaved, season.PremiereDate, season.Overview,
            season.ProviderIds.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase), hash);
    }
    public void Commit(SeasonRepairState expected, Dictionary<string, string> desired, Action installFile)
    {
        lock (_writes) CommitCore(expected, desired, installFile);
    }
    private void CommitCore(SeasonRepairState expected, Dictionary<string, string> desired, Action installFile)
    {
        using var db = database.CreateDbContext(); using var transaction = db.Database.BeginTransaction();
        var entity = db.BaseItems.AsNoTracking().SingleOrDefault(item => item.Id == expected.Id)
            ?? throw new SeasonRepairConflict("Staffel nicht mehr vorhanden.");
        if (entity.DateLastSaved != expected.Saved || entity.DateCreated != expected.Created || entity.Path != expected.Path || entity.IsLocked)
            throw new SeasonRepairConflict("Staffel seit der Vorschau verändert.");
        var current = Read(expected.Id);
        if (!SameState(expected, current)) throw new SeasonRepairConflict("Staffelmetadaten oder Kennungen seit der Vorschau verändert.");
        var rows = db.BaseItemProviders.Where(row => row.ItemId == expected.Id).ToList();
        if (!SameIds(rows.ToDictionary(row => row.ProviderId, row => row.ProviderValue, StringComparer.OrdinalIgnoreCase), expected.Ids))
            throw new SeasonRepairConflict("Gespeicherte Kennungen seit der Vorschau verändert.");
        foreach (var key in expected.Ids.Keys.Union(desired.Keys, StringComparer.OrdinalIgnoreCase))
        {
            var before = expected.Ids.GetValueOrDefault(key); var after = desired.GetValueOrDefault(key);
            if (before == after) continue;
            if (!SeasonIdRules.Providers.Contains(key, StringComparer.OrdinalIgnoreCase)) throw new InvalidOperationException("Nur Staffel-TVDB/TMDB dürfen geändert werden.");
            var row = rows.SingleOrDefault(value => value.ProviderId.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (after is null) { if (row is not null) db.BaseItemProviders.Remove(row); }
            else if (row is null) db.BaseItemProviders.Add(new BaseItemProvider { ItemId = expected.Id, Item = null!, ProviderId = key, ProviderValue = after });
            else row.ProviderValue = after;
        }
        db.SaveChanges();
        installFile(); // File journal records both possible states before entering this transaction.
        transaction.Commit();
        var updated = repository.RetrieveItem(expected.Id);
        if (updated is not null) libraries.RegisterItem(updated);
    }
    public IDisposable ObserveFile(string path)
    {
        monitor.ReportFileSystemChangeBeginning(path); return new Observation(monitor, path);
    }
    private sealed class Observation(ILibraryMonitor monitor, string path) : IDisposable
    {
        public void Dispose() => monitor.ReportFileSystemChangeComplete(path, false);
    }
    public static bool SameIds(Dictionary<string, string> first, Dictionary<string, string> second) => first.Count == second.Count &&
        first.All(pair => second.TryGetValue(pair.Key, out var value) && pair.Value == value);
    public static bool SameState(SeasonRepairState first, SeasonRepairState second) => first.Id == second.Id && first.SeriesId == second.SeriesId &&
        first.Path == second.Path && first.Number == second.Number && first.Saved == second.Saved && first.ProtectedHash == second.ProtectedHash && SameIds(first.Ids, second.Ids);
}
