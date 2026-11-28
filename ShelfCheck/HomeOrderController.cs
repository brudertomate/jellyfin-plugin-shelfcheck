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
        .Where(folder => folder.CollectionType is (null or CollectionTypeOptions.mixed or CollectionTypeOptions.movies or CollectionTypeOptions.tvshows)
            && Guid.TryParse(folder.ItemId, out _))
        .OrderBy(folder => folder.Name, StringComparer.CurrentCultureIgnoreCase)
        .Select(folder => new { Id = folder.ItemId, folder.Name, Type = folder.CollectionType?.ToString() ?? "mixed" }));

    [HttpGet("{id:guid}")]
    public IActionResult Get(Guid id)
    {
        if (FindLibrary(id) is not { } folder) return NotFound();
        var order = store.Get(id) ?? new HomeOrderSettings(false, []);
        var entries = FindTitles(folder, order.ItemIds);
        return Ok(new
        {
            order.Enabled,
            HomeOrderStore.MaxTitles,
            MaxSeries = HomeOrderStore.MaxTitles,
            Items = order.ItemIds.Select(id => entries.TryGetValue(id, out var item)
                ? ToEntry(item)
                : new OrderEntry(id, "Titel nicht mehr in dieser Bibliothek", null, false, null))
        });
    }

    [HttpGet("{id:guid}/Series")]
    [HttpGet("{id:guid}/Titles")]
    public IActionResult Titles(Guid id, [FromQuery] string? search, [FromQuery] int offset = 0)
    {
        if (FindLibrary(id) is not { } folder) return NotFound();
        var query = TitlesQuery(folder);
        query.SearchTerm = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        query.StartIndex = Math.Max(0, offset);
        query.Limit = PageSize + 1;
        query.OrderBy = [(ItemSortBy.SortName, SortOrder.Ascending), (ItemSortBy.ProductionYear, SortOrder.Ascending)];
        var items = libraries.GetItemList(query);
        return Ok(new
        {
            Items = items.Take(PageSize).Select(ToEntry),
            HasMore = items.Count > PageSize,
            PageSize
        });
    }

    [HttpPut("{id:guid}")]
    public IActionResult Save(Guid id, HomeOrderSettings order)
    {
        if (FindLibrary(id) is not { } folder) return NotFound();
        if (order.ItemIds is null || order.ItemIds.Length > HomeOrderStore.MaxTitles ||
            order.ItemIds.Distinct().Count() != order.ItemIds.Length || order.ItemIds.Contains(Guid.Empty))
            return BadRequest(new { Message = $"Wähle bis zu {HomeOrderStore.MaxTitles} unterschiedliche Titel." });
        var existing = store.Get(id)?.ItemIds.ToHashSet() ?? [];
        var added = order.ItemIds.Where(itemId => !existing.Contains(itemId)).ToArray();
        if (FindTitles(folder, added).Count != added.Length)
            return BadRequest(new { Message = "Mindestens ein neuer Titel gehört nicht zu dieser Bibliothek." });
        store.Save(id, order);
        return NoContent();
    }

    private CollectionFolder? FindLibrary(Guid id)
    {
        return libraries.GetItemById(id) is CollectionFolder { PhysicalFolderIds.Length: > 0 } folder &&
            HomeOrderLibraries.TitleKinds(folder.CollectionType).Length > 0 ? folder : null;
    }

    private Dictionary<Guid, BaseItem> FindTitles(CollectionFolder folder, Guid[] ids) =>
        ids.Chunk(64).SelectMany(batch =>
        {
            var query = TitlesQuery(folder);
            query.ItemIds = batch;
            return libraries.GetItemList(query);
        }).ToDictionary(item => item.Id);

    private static InternalItemsQuery TitlesQuery(CollectionFolder folder) => new()
    {
        TopParentIds = folder.PhysicalFolderIds,
        IncludeItemTypes = HomeOrderLibraries.TitleKinds(folder.CollectionType),
        IsVirtualItem = false,
        EnableTotalRecordCount = false,
        GroupByPresentationUniqueKey = false,
        DtoOptions = DtoOptions.StoredColumnsOnly
    };

    private static OrderEntry ToEntry(BaseItem item) =>
        new(item.Id, item.Name, item.ProductionYear, true, item.GetBaseItemKind().ToString());

    private sealed record OrderEntry(Guid Id, string Name, int? Year, bool Available, string? Type);
}
