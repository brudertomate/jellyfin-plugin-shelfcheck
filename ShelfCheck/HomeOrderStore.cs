using System.Text.Json;
using MediaBrowser.Common.Configuration;

namespace ShelfCheck;

public sealed record HomeOrderSettings(bool Enabled, Guid[] SeriesIds);

public sealed class HomeOrderStore(IApplicationPaths paths)
{
    public const int MaxSeries = 1000;
    private readonly string _file = Path.Combine(paths.DataPath, "shelfcheck", "home-order.json");
    private readonly object _gate = new();
    private Dictionary<Guid, HomeOrderSettings>? _settings;

    public bool AnyEnabled
    {
        get
        {
            lock (_gate) return Read().Values.Any(order => order.Enabled && order.SeriesIds.Length > 0);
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
