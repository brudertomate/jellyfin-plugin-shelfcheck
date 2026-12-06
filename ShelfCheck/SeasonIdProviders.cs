using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;

namespace ShelfCheck;

public interface ISeasonIdResolver
{
    void BeginRun();
    Task<SeasonIdEvidence> Resolve(SeasonIdSnapshot item, string provider, CancellationToken token);
}

// Optional, explicitly versioned bridges to existing clients. No provider credentials are copied,
// and no metadata service, saver, refresh task or item update is invoked.
public sealed class SeasonIdProviders(ILibraryManager libraries, IProviderManager providers, IServiceProvider services) : ISeasonIdResolver
{
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, Lazy<Task<object?>>> _series = [];
    private readonly Queue<string> _cachedSeries = new();
    private sealed class RequestGate
    {
        public readonly object Sync = new();
        public readonly SemaphoreSlim Slots = new(2), Starts = new(1);
        public DateTime Next;
    }
    private readonly ConcurrentDictionary<string, RequestGate> _requests = new();
    public void BeginRun() { lock (_cacheGate) { _series.Clear(); _cachedSeries.Clear(); } }

    public async Task<SeasonIdEvidence> Resolve(SeasonIdSnapshot item, string provider, CancellationToken token)
    {
        string? version = null;
        try
        {
            token.ThrowIfCancellationRequested();
            var gate = _requests.GetOrAdd(provider, _ => new()); DateTime available;
            lock (gate.Sync) available = gate.Next;
            if (available > DateTime.UtcNow.AddSeconds(5))
                return new(provider, "ProviderError", null, "Anbieter-Wartezeit aktiv bis " + available.ToString("O", CultureInfo.InvariantCulture) + ". Später erneut prüfen.");
            if (item.Number is null || item.Number < 0 || !int.TryParse(SeasonIdRules.Id(SeasonIdRules.GetId(item.SeriesIds, provider)), out var seriesId))
                return new(provider, "Unclear", null, "Serienkennung oder Staffelnummer fehlt bzw. ist ungültig.");
            var season = libraries.GetItemById(item.Id) as Season;
            if (season is null) return new(provider, "Conflict", null, "Staffel nicht mehr vorhanden.");
            var expectedType = provider == "Tvdb" ? "Jellyfin.Plugin.Tvdb.Providers.TvdbSeasonProvider" : "MediaBrowser.Providers.Plugins.Tmdb.TV.TmdbSeasonProvider";
            var source = providers.GetMetadataProviders<Season>(season, libraries.GetLibraryOptions(season))
                .OfType<IRemoteMetadataProvider<Season, SeasonInfo>>().FirstOrDefault(candidate => candidate.GetType().FullName == expectedType);
            if (source is null) return new(provider, "Unavailable", null, "Kein unterstützter aktiver Staffel-Metadatenanbieter für diese Bibliothek.");
            var assembly = source.GetType().Assembly;
            var actualVersion = assembly.GetName().Version;
            version = actualVersion?.ToString();
            var supported = provider == "Tvdb" ? actualVersion == new Version(24, 0, 0, 0) : actualVersion == new Version(12, 4, 0, 0);
            if (!supported) return new(provider, "Unavailable", null, "Anbieterversion für diesen Leseadapter noch nicht geprüft: " + version, version);
            var clientName = provider == "Tvdb" ? "Jellyfin.Plugin.Tvdb.TvdbClientManager" : "MediaBrowser.Providers.Plugins.Tmdb.TmdbClientManager";
            var clientType = assembly.GetType(clientName);
            var client = clientType is null ? null : services.GetService(clientType);
            if (client is null) return new(provider, "Unavailable", null, "Der vorhandene Anbieterclient ist nicht verfügbar; keine sichere Zuordnungsprüfung möglich.", version);

            var evidence = provider == "Tvdb" ? await Tvdb(client, item, seriesId, token) : await Tmdb(client, item, seriesId, token);
            if (evidence.Status != "Verified") return evidence with { Version = version };
            var metadata = await Request(async () => (object?)await source.GetMetadata(CreateLookup(item), token), token, provider);
            var candidate = metadata as MetadataResult<Season>;
            var candidateId = candidate is { HasMetadata: true, Item: not null } ? SeasonIdRules.Id(SeasonIdRules.GetId(candidate.Item.ProviderIds, provider)) : null;
            if (candidateId != evidence.ExpectedId) return new(provider, "Unclear", evidence.ExpectedId,
                "Anbieter-Rohdaten und bereinigter Metadatenabruf stimmen nicht eindeutig überein.", version);
            return evidence with { Version = version };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var code = StatusCode(ex);
            return new(provider, code == 404 ? "Unavailable" : "ProviderError", null,
                code == 404 ? "Anbieter liefert keinen Datensatz (404). Dies ist kein Reparaturnachweis." :
                code == 429 ? "Anbieter meldet ein Rate-Limit (429); begrenzte Wiederholungen ausgeschöpft." :
                "Anbieterprüfung fehlgeschlagen (" + ex.GetType().Name + (code is null ? "" : ", HTTP " + code) + ").", version);
        }
    }

    internal static SeasonInfo CreateLookup(SeasonIdSnapshot item) => new()
    {
        Name = item.Name,
        IndexNumber = item.Number,
        ProviderIds = new(StringComparer.OrdinalIgnoreCase),
        SeriesProviderIds = new(item.SeriesIds, StringComparer.OrdinalIgnoreCase),
        SeriesDisplayOrder = item.Order,
        MetadataLanguage = "de",
        MetadataCountryCode = "DE"
    };

    internal async Task<SeasonIdEvidence> Tvdb(object client, SeasonIdSnapshot item, int seriesId, CancellationToken token)
    {
        var order = string.IsNullOrWhiteSpace(item.Order) ? "official" : item.Order.Trim();
        var series = await Cached("tvdb:" + seriesId, () => Invoke(client, "GetSeriesExtendedByIdAsync", [seriesId, "", token, null, true]), token, "Tvdb");
        if (Number(series, "Id") != seriesId) return new("Tvdb", "Unclear", null, "TVDB-Serienantwort stimmt nicht mit der gespeicherten Serienkennung überein.");
        var matches = List(series, "Seasons").Where(season => Number(season, "Number") == item.Number &&
            string.Equals(Text(Get(season, "Type"), "Type"), order, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1) return new("Tvdb", "Unclear", null, "TVDB liefert " + matches.Length + " passende Staffeln für Nummer und Reihenfolge „" + order + "“; keine eindeutige Zuordnung.");
        var expected = Number(matches[0], "Id");
        if (expected is null or <= 0 || expected > int.MaxValue) return new("Tvdb", "Unclear", null, "TVDB liefert keine gültige Staffelkennung.");
        var detail = await Request(() => Invoke(client, "GetSeasonByIdAsync", [(int)expected.Value, "", token]), token, "Tvdb");
        if (Number(detail, "Id") != expected || Number(detail, "SeriesId") != seriesId || Number(detail, "Number") != item.Number ||
            !string.Equals(Text(Get(detail, "Type"), "Type"), order, StringComparison.OrdinalIgnoreCase))
            return new("Tvdb", "Unclear", expected.ToString(), "TVDB-Staffeldetails widersprechen Serie, Staffelnummer oder Reihenfolge.");
        return new("Tvdb", "Verified", expected.Value.ToString(CultureInfo.InvariantCulture),
            "TVDB bestätigt genau eine Staffel: Serie " + seriesId + ", Nummer " + item.Number + ", Reihenfolge " + order +
            ". Serienidentifikation basiert auf den vorhandenen Serienkennungen.");
    }

    internal async Task<SeasonIdEvidence> Tmdb(object client, SeasonIdSnapshot item, int seriesId, CancellationToken token)
    {
        if ((!string.IsNullOrWhiteSpace(item.Order) && !item.Order.Equals("aired", StringComparison.OrdinalIgnoreCase) &&
            !item.Order.Equals("official", StringComparison.OrdinalIgnoreCase)) || item.SeriesIds.Keys.Any(key => key.Contains("EpisodeGroup", StringComparison.OrdinalIgnoreCase)))
            return new("Tmdb", "Unclear", null, "Alternative Reihenfolge oder Episodengruppe: keine gesicherte Zuordnung zu einer regulären TMDB-Staffel.");
        var series = await Cached("tmdb:" + seriesId, () => Invoke(client, "GetSeriesAsync", [seriesId, "de", null, "DE", token]), token, "Tmdb");
        if (Number(series, "Id") != seriesId) return new("Tmdb", "Unclear", null, "TMDB liefert keine passende Serie.");
        var externalTvdb = Number(Get(series, "ExternalIds"), "TvdbId")?.ToString(CultureInfo.InvariantCulture);
        if (externalTvdb is not null && SeasonIdRules.Id(SeasonIdRules.GetId(item.SeriesIds, "Tvdb")) is { } storedTvdb && externalTvdb != storedTvdb)
            return new("Tmdb", "Unclear", null, "TMDBs TVDB-Serienreferenz widerspricht der gespeicherten Serienzuordnung.", RelatedSeriesId: externalTvdb, RelatedSeriesProvider: "Tvdb");
        var matches = List(series, "Seasons").Where(season => Number(season, "SeasonNumber") == item.Number).ToArray();
        if (matches.Length != 1) return new("Tmdb", "Unclear", null, "TMDB liefert keine eindeutige Staffel für diese Nummer.");
        var expected = Number(matches[0], "Id");
        var detail = await Request(() => Invoke(client, "GetSeasonAsync", [seriesId, item.Number!.Value, "de", null, "DE", token]), token, "Tmdb");
        if (expected is null or <= 0 || Number(detail, "Id") != expected || Number(detail, "SeasonNumber") != item.Number)
            return new("Tmdb", "Unclear", null, "TMDB-Staffelliste und serienbezogene Staffeldetails widersprechen sich.");
        return new("Tmdb", "Verified", expected.Value.ToString(CultureInfo.InvariantCulture),
            "TMDB bestätigt genau eine Staffel über die Serienkennung " + seriesId + " und Staffelnummer " + item.Number +
            ". Serienidentifikation basiert auf den vorhandenen Serienkennungen.", RelatedSeriesId: externalTvdb, RelatedSeriesProvider: "Tvdb");
    }

    private async Task<object?> Cached(string key, Func<Task<object?>> fetch, CancellationToken token, string provider)
    {
        token.ThrowIfCancellationRequested();
        Lazy<Task<object?>> value;
        lock (_cacheGate)
        {
            if (!_series.TryGetValue(key, out value!))
            {
                if (_series.Count >= 128) _series.Remove(_cachedSeries.Dequeue());
                value = new(() => Request(fetch, token, provider)); _series[key] = value; _cachedSeries.Enqueue(key);
            }
        }
        try { return await value.Value.WaitAsync(token); }
        catch
        {
            // A cancelled or failed shared fetch must be retryable for remaining workers.
            lock (_cacheGate)
                if (value.IsValueCreated && value.Value.IsCompleted && !value.Value.IsCompletedSuccessfully && _series.GetValueOrDefault(key) == value)
                {
                    _series.Remove(key);
                    var remaining = _cachedSeries.Where(item => item != key).ToArray(); _cachedSeries.Clear(); foreach (var item in remaining) _cachedSeries.Enqueue(item);
                }
            throw;
        }
    }
    internal async Task<object?> Request(Func<Task<object?>> fetch, CancellationToken token, string provider = "Test")
    {
        var gate = _requests.GetOrAdd(provider, _ => new());
        await gate.Slots.WaitAsync(token);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                await gate.Starts.WaitAsync(token);
                try
                {
                    // Recheck after each wait: another in-flight request may extend a cooldown.
                    while (true)
                    {
                        TimeSpan delay;
                        lock (gate.Sync)
                        {
                            delay = gate.Next - DateTime.UtcNow;
                            if (delay <= TimeSpan.Zero) { gate.Next = DateTime.UtcNow.AddMilliseconds(100); break; }
                        }
                        await Task.Delay(delay, token);
                    }
                }
                finally { gate.Starts.Release(); }
                try { return await fetch(); }
                catch (Exception ex) when (!token.IsCancellationRequested &&
                    (ex is TimeoutException || ex is HttpRequestException && StatusCode(ex) is null || StatusCode(ex) is 429 or >= 500))
                {
                    var retry = RetryAfter(ex) ?? TimeSpan.FromSeconds(Math.Pow(2, attempt + 1));
                    // Preserve long server cooldowns instead of retrying early.
                    lock (gate.Sync) { var next = DateTime.UtcNow.Add(retry); if (next > gate.Next) gate.Next = next; }
                    if (attempt >= 2 || retry > TimeSpan.FromSeconds(300)) throw;
                }
            }
        }
        finally { gate.Slots.Release(); }
    }
    internal static async Task<object?> Invoke(object client, string name, object?[] arguments)
    {
        var methods = client.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Where(method => method.Name == name && method.GetParameters().Length == arguments.Length).ToArray();
        if (methods.Length != 1) throw new NotSupportedException("Anbieterclient-Signatur nicht unterstützt.");
        try
        {
            if (methods[0].Invoke(client, arguments) is not Task task) throw new NotSupportedException("Anbieterclient liefert keinen Task.");
            await task;
            return task.GetType().GetProperty("Result")?.GetValue(task);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null) { ExceptionDispatchInfo.Capture(ex.InnerException).Throw(); throw; }
    }
    private static object? Get(object? value, string property) => value?.GetType().GetProperty(property)?.GetValue(value);
    private static string? Text(object? value, string property) => Get(value, property)?.ToString();
    private static long? Number(object? value, string property) => long.TryParse(Text(value, property), out var number) ? number : null;
    private static IEnumerable<object> List(object? value, string property) => (Get(value, property) as IEnumerable)?.Cast<object>() ?? [];
    private static int? StatusCode(Exception ex) => ex is HttpRequestException request && request.StatusCode is { } status ? (int)status :
        int.TryParse(Get(ex, "StatusCode")?.ToString(), out var number) ? number : null;
    private static TimeSpan? RetryAfter(Exception ex)
    {
        if (Get(ex, "Headers") is not IEnumerable headers) return null;
        foreach (var header in headers)
        {
            if (!string.Equals(Text(header, "Key"), "Retry-After", StringComparison.OrdinalIgnoreCase)) continue;
            var values = Get(header, "Value") is IEnumerable<string> strings ? strings : new[] { Text(header, "Value") ?? "" };
            foreach (var value in values)
            {
                if (double.TryParse(value, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0) return TimeSpan.FromSeconds(Math.Min(seconds, 86400));
                if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, out var until)) return until > DateTimeOffset.UtcNow ? until - DateTimeOffset.UtcNow : TimeSpan.Zero;
            }
        }
        return null;
    }
}
