using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace ShelfCheck;

public sealed class HomeOrderFilter(HomeOrderStore store, ILibraryManager libraries, IUserManager users, IDtoService dto,
    ILogger<HomeOrderFilter> logger) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var executed = await next();
        if (context.ActionDescriptor is not ControllerActionDescriptor action ||
            action.ControllerTypeInfo.FullName != "Jellyfin.Api.Controllers.UserLibraryController" ||
            action.MethodInfo.Name is not ("GetLatestMedia" or "GetLatestMediaLegacy") ||
            executed.Result is not ObjectResult { StatusCode: 200, Value: IEnumerable<BaseItemDto> original })
            return;

        var args = context.ActionArguments;
        if (Argument(args, "parentId") is not Guid parentId || parentId == Guid.Empty ||
            Argument(args, "groupItems") is false ||
            Argument(args, "includeItemTypes") is BaseItemKind[] { Length: > 0 })
            return;

        var limit = Argument(args, "limit") as int? ?? 20;
        if (limit <= 0) return;

        try
        {
            if (!store.AnyEnabled) return;
            var libraryId = ResolveLibraryId(parentId);
            if (store.Get(libraryId) is not { Enabled: true, ItemIds.Length: > 0 } order ||
                libraries.GetItemById(libraryId) is not CollectionFolder { PhysicalFolderIds.Length: > 0 } folder)
                return;
            var kinds = HomeOrderLibraries.TitleKinds(folder.CollectionType);
            if (kinds.Length == 0) return;

            // The native action already validated the requested user (including the legacy route).
            var userId = Argument(args, "userId") as Guid?;
            if (!userId.HasValue || userId == Guid.Empty)
            {
                if (!Guid.TryParse(context.HttpContext.User.FindFirst("Jellyfin-UserId")?.Value, out var authenticatedId))
                    return;
                userId = authenticatedId;
            }
            if (users.GetUserById(userId.Value) is not { } user || !folder.IsVisible(user))
                return;

            var existing = original.Select(item => (Item: item, TitleId: TitleId(item))).ToArray();
            var nativeIds = existing.Select(entry => entry.TitleId).ToHashSet();
            var isPlayed = Argument(args, "isPlayed") as bool? ?? (user.HidePlayedInLatest ? false : (bool?)null);
            var ordered = VisibleTitles(user, folder, kinds, order.ItemIds, nativeIds, isPlayed, limit);
            if (ordered.Count == 0) return;

            var fixedCards = dto.GetBaseItemDtos(ordered, DtoOptionsFor(args), user);
            var fixedIds = fixedCards.Select(item => item.Id).ToHashSet();
            // A pinned movie outside the native results may be another version of a movie already there.
            var alternateMovieKeys = ordered.OfType<Movie>()
                .Where(movie => fixedIds.Contains(movie.Id) && !nativeIds.Contains(movie.Id))
                .Select(movie => movie.GetPresentationUniqueKey()).ToHashSet(StringComparer.Ordinal);
            ((ObjectResult)executed.Result).Value = fixedCards.Concat(existing
                .Where(entry => !fixedIds.Contains(entry.TitleId) && !IsPinnedMovieVersion(entry.Item, alternateMovieKeys))
                .Select(entry => entry.Item)).Take(limit).ToArray();
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "ShelfCheck konnte die Startseiten-Reihenfolge für Bibliothek {LibraryId} nicht anwenden.", parentId);
        }
    }

    private Guid ResolveLibraryId(Guid parentId) =>
        libraries.GetItemById(parentId) is UserView { DisplayParentId: var displayId } && displayId != Guid.Empty
            ? displayId : parentId;

    private List<BaseItem> VisibleTitles(User user, CollectionFolder folder, BaseItemKind[] kinds, Guid[] wanted,
        HashSet<Guid> native, bool? isPlayed, int limit)
    {
        var ordered = new List<BaseItem>();
        var movieKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ids in wanted.Chunk(32))
        {
            var entries = libraries.GetItemList(new InternalItemsQuery(user)
            {
                TopParentIds = folder.PhysicalFolderIds,
                ItemIds = ids,
                IncludeItemTypes = kinds,
                GroupByPresentationUniqueKey = false,
                IsVirtualItem = false,
                EnableTotalRecordCount = false
            }).ToDictionary(item => item.Id);

            foreach (var id in ids)
            {
                if (!entries.TryGetValue(id, out var item) || !item.IsVisible(user)) continue;
                if (item is Series && !native.Contains(id) && !HasEligibleEpisode(user, folder, id, isPlayed)) continue;
                if (item is Movie movie)
                {
                    if (isPlayed is bool played && !native.Contains(id) && movie.IsPlayed(user, null) != played) continue;
                    if (!movieKeys.Add(movie.GetPresentationUniqueKey())) continue;
                }
                ordered.Add(item);
                if (ordered.Count >= limit) return ordered;
            }
        }
        return ordered;
    }

    private bool HasEligibleEpisode(User user, CollectionFolder folder, Guid seriesId, bool? isPlayed) =>
        libraries.GetItemIds(new InternalItemsQuery(user)
        {
            AncestorIds = [seriesId],
            TopParentIds = folder.PhysicalFolderIds,
            IncludeItemTypes = [BaseItemKind.Episode],
            IsVirtualItem = false,
            IsPlayed = isPlayed,
            Limit = 1,
            EnableTotalRecordCount = false
        }).Count > 0;

    private bool IsPinnedMovieVersion(BaseItemDto item, HashSet<string> movieKeys) =>
        movieKeys.Count > 0 && item.Type == BaseItemKind.Movie &&
        libraries.GetItemById(item.Id) is Movie movie && movieKeys.Contains(movie.GetPresentationUniqueKey());

    private Guid TitleId(BaseItemDto item)
    {
        if (item.Type is not (BaseItemKind.Season or BaseItemKind.Episode)) return item.Id;
        if (item.SeriesId is { } id && id != Guid.Empty) return id;
        return libraries.GetItemById(item.Id) switch
        {
            Episode episode => episode.SeriesId,
            Season season => season.SeriesId,
            _ => item.Id
        };
    }

    private static DtoOptions DtoOptionsFor(IDictionary<string, object?> args)
    {
        var options = new DtoOptions
        {
            Fields = Argument(args, "fields") as ItemFields[] ?? [],
            EnableImages = Argument(args, "enableImages") as bool? ?? true
        };
        if (Argument(args, "enableUserData") is bool enableUserData) options.EnableUserData = enableUserData;
        if (Argument(args, "imageTypeLimit") is int imageLimit) options.ImageTypeLimit = imageLimit;
        if (Argument(args, "enableImageTypes") is ImageType[] { Length: > 0 } types) options.ImageTypes = types;
        return options;
    }

    private static object? Argument(IDictionary<string, object?> args, string name) =>
        args.TryGetValue(name, out var value) ? value : null;
}
