using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using Moq;
using ShelfCheck;
using static SeasonIdChecks;

public static class SeasonProviderConcurrencyChecks
{
    public static async Task Run()
    {
        var reader = new SeasonIdProviders(Mock.Of<ILibraryManager>(), Mock.Of<IProviderManager>(), Mock.Of<IServiceProvider>());
        var client = new ConcurrentTvdbFixtureClient();
        var item = new SeasonIdSnapshot(Guid.NewGuid(), Guid.NewGuid(), "Show", "Season", 1, null, null,
            new() { ["Tvdb"] = "413215" }, new(), null, null, false);
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => reader.Tvdb(client, item, 413215, CancellationToken.None)));
        Require(results.All(result => result is { Status: "Verified", ExpectedId: "1970548" }) && client.SeriesReads == 1 && client.MaxActive == 2,
            "Concurrent provider cache duplicated a series fetch, exceeded native concurrency or mixed evidence.");
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limited = reader.Request(() => { entered.TrySetResult(); throw new LongSeasonRateLimit(); }, cancel.Token, "Limited");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Require((string?)await reader.Request(() => Task.FromResult<object?>("other provider"), CancellationToken.None, "Independent") == "other provider",
            "One provider's cooldown blocked another provider.");
        cancel.Cancel();
        try { await limited; throw new Exception("Provider cooldown ignored cancellation."); }
        catch (OperationCanceledException) { }
        Console.WriteLine("Season provider concurrency checks passed: shared in-flight series cache, two concurrent requests per provider, independent cooldowns and cancellable retries.");
    }
    private sealed class LongSeasonRateLimit : Exception
    {
        public int StatusCode => 429;
        public Dictionary<string, IEnumerable<string>> Headers => new() { ["Retry-After"] = ["60"] };
    }
}
public sealed class ConcurrentTvdbFixtureClient
{
    private int _seriesReads, _active, _max;
    public int SeriesReads => Volatile.Read(ref _seriesReads);
    public int MaxActive => Volatile.Read(ref _max);
    public Task<object?> GetSeriesExtendedByIdAsync(int id, string language, CancellationToken token, object? extra, bool details)
    {
        Interlocked.Increment(ref _seriesReads);
        return Fetch(() => new { Id = id, Seasons = new[] { new { Id = 1970548, Number = 1, Type = new { Type = "official" } } } }, token);
    }
    public Task<object?> GetSeasonByIdAsync(int id, string language, CancellationToken token) => Fetch(() => new { Id = id, SeriesId = 413215, Number = 1, Type = new { Type = "official" } }, token);
    private async Task<object?> Fetch(Func<object> value, CancellationToken token)
    {
        var active = Interlocked.Increment(ref _active);
        int previous; do { previous = _max; if (previous >= active) break; } while (Interlocked.CompareExchange(ref _max, active, previous) != previous);
        try { await Task.Delay(250, token); return value(); }
        finally { Interlocked.Decrement(ref _active); }
    }
}
