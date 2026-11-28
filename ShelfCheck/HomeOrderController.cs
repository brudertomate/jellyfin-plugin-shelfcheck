using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ShelfCheck;

[ApiController]
[Route("ShelfCheck/HomeOrder")]
[Authorize(Policy = Policies.RequiresElevation)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HomeOrderController(ILibraryManager libraries, HomeOrderStore store) : ControllerBase
{
    private const int PageSize = 30;

    [HttpGet]
    public IActionResult Libraries() => Ok(libraries.GetVirtualFolders(false)
        .Where(folder => folder.CollectionType == CollectionTypeOptions.tvshows && Guid.TryParse(folder.ItemId, out _))
        .OrderBy(folder => folder.Name, StringComparer.CurrentCultureIgnoreCase)
        .Select(folder => new { Id = folder.ItemId, folder.Name }));

    [HttpGet("{id:guid}")]
    public IActionResult Get(Guid id)
    {
        if (FindLibrary(id) is not { } folder) return NotFound();
        var order = store.Get(id) ?? new HomeOrderSettings(false, []);
        var entries = FindSeries(folder, order.SeriesIds);
        return Ok(new
        {
            order.Enabled,
            MaxSeries = HomeOrderStore.MaxSeries,
            Items = order.SeriesIds.Select(seriesId => entries.TryGetValue(seriesId, out var item)
                ? new OrderEntry(item.Id, item.Name, item.ProductionYear, true)
                : new OrderEntry(seriesId, "Serie nicht mehr in dieser Bibliothek", null, false))
        });
    }

    [HttpGet("{id:guid}/Series")]
    public IActionResult Series(Guid id, [FromQuery] string? search, [FromQuery] int offset = 0)
    {
        if (FindLibrary(id) is not { } folder) return NotFound();
        var query = SeriesQuery(folder);
        query.SearchTerm = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        query.StartIndex = Math.Max(0, offset);
        query.Limit = PageSize + 1;
        query.OrderBy = [(ItemSortBy.SortName, SortOrder.Ascending), (ItemSortBy.ProductionYear, SortOrder.Ascending)];
        var items = libraries.GetItemList(query);
        return Ok(new
        {
            Items = items.Take(PageSize).Select(item => new OrderEntry(item.Id, item.Name, item.ProductionYear, true)),
            HasMore = items.Count > PageSize,
            PageSize
        });
    }

    [HttpPut("{id:guid}")]
    public IActionResult Save(Guid id, HomeOrderSettings order)
    {
        if (FindLibrary(id) is not { } folder) return NotFound();
        if (order.SeriesIds is null || order.SeriesIds.Length > HomeOrderStore.MaxSeries ||
            order.SeriesIds.Distinct().Count() != order.SeriesIds.Length || order.SeriesIds.Contains(Guid.Empty))
            return BadRequest(new { Message = $"Wähle bis zu {HomeOrderStore.MaxSeries} unterschiedliche Serien." });
        var existing = store.Get(id)?.SeriesIds.ToHashSet() ?? [];
        var added = order.SeriesIds.Where(seriesId => !existing.Contains(seriesId)).ToArray();
        if (FindSeries(folder, added).Count != added.Length)
            return BadRequest(new { Message = "Mindestens eine neue Serie gehört nicht zu dieser Bibliothek." });
        store.Save(id, order);
        return NoContent();
    }

    private CollectionFolder? FindLibrary(Guid id)
    {
        if (!libraries.GetVirtualFolders(false).Any(folder => folder.CollectionType == CollectionTypeOptions.tvshows &&
                Guid.TryParse(folder.ItemId, out var libraryId) && libraryId == id)) return null;
        return libraries.GetItemById(id) is CollectionFolder { PhysicalFolderIds.Length: > 0 } folder ? folder : null;
    }

    private Dictionary<Guid, BaseItem> FindSeries(CollectionFolder folder, Guid[] ids) =>
        ids.Chunk(64).SelectMany(batch =>
        {
            var query = SeriesQuery(folder);
            query.ItemIds = batch;
            return libraries.GetItemList(query);
        }).ToDictionary(item => item.Id);

    private static InternalItemsQuery SeriesQuery(CollectionFolder folder) => new()
    {
        TopParentIds = folder.PhysicalFolderIds,
        IncludeItemTypes = [BaseItemKind.Series],
        IsVirtualItem = false,
        EnableTotalRecordCount = false,
        GroupByPresentationUniqueKey = false,
        DtoOptions = DtoOptions.StoredColumnsOnly
    };

    private sealed record OrderEntry(Guid Id, string Name, int? Year, bool Available);
}
