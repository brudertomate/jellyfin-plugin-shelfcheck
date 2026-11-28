using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;

namespace ShelfCheck;

// Keep the original JSON key so saved series orders and older dashboard requests still load.
public sealed record HomeOrderSettings(bool Enabled, [property: JsonPropertyName("SeriesIds")] Guid[] ItemIds);

internal static class HomeOrderLibraries
{
    public static BaseItemKind[] TitleKinds(CollectionType? collectionType) => collectionType switch
    {
        CollectionType.movies => [BaseItemKind.Movie],
        CollectionType.tvshows => [BaseItemKind.Series],
        null or CollectionType.unknown => [BaseItemKind.Movie, BaseItemKind.Series],
        _ => []
    };
}

public sealed class HomeOrderStore(IApplicationPaths paths)
{
    public const int MaxTitles = 1000;
    private readonly string _file = Path.Combine(paths.DataPath, "shelfcheck", "home-order.json");
    private readonly object _gate = new();
    private Dictionary<Guid, HomeOrderSettings>? _settings;

    public bool AnyEnabled
    {
        get
        {
            lock (_gate) return Read().Values.Any(order => order is { Enabled: true, ItemIds.Length: > 0 });
        }
    }

    public HomeOrderSettings? Get(Guid libraryId)
    {
        lock (_gate) return Read().GetValueOrDefault(libraryId);
    }

    public void Save(Guid libraryId, HomeOrderSettings order)
    {
        lock (_gate)
        {
            var updated = new Dictionary<Guid, HomeOrderSettings>(Read()) { [libraryId] = order };
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(updated));
            File.Move(_file + ".tmp", _file, true);
            _settings = updated;
        }
    }

    private Dictionary<Guid, HomeOrderSettings> Read() =>
        _settings ??= File.Exists(_file)
            ? JsonSerializer.Deserialize<Dictionary<Guid, HomeOrderSettings>>(File.ReadAllText(_file)) ?? []
            : [];
}
