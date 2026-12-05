using System.Collections.Concurrent;
using System.Diagnostics;
using ShelfCheck;

public static class EpisodeProviderChecks
{
    public static async Task Run()
    {
        var throttle = new EpisodeProviderThrottle();
        var unknown = new TestProvider();
        await Concurrency(unknown, 1);
        await Concurrency(new Jellyfin.Plugin.Tvdb.Providers.TvdbEpisodeProvider(), 2);
        var calls = 0;
        var watch = Stopwatch.StartNew();
        var result = await throttle.Fetch(unknown, () => ++calls == 1 ? throw new ProviderError(429, ".35") : Task.FromResult("ok"), CancellationToken.None);
        Require(result == "ok" && calls == 2 && watch.Elapsed >= TimeSpan.FromMilliseconds(300), "Retry-After was ignored or 429 did not retry.");
        calls = 0;
        try
        {
            await throttle.Fetch<int>(unknown, () => { calls++; throw new ProviderError(503, "0"); }, CancellationToken.None);
            throw new InvalidOperationException("Server failure was swallowed.");
        }
        catch (ProviderError) { Require(calls == 3, "Provider retries were not bounded."); }
        calls = 0;
        try
        {
            await throttle.Fetch<int>(unknown, () => { calls++; throw new ProviderError(404, "0"); }, CancellationToken.None);
            throw new InvalidOperationException("Missing metadata exception was swallowed.");
        }
        catch (ProviderError) { Require(calls == 1, "A permanent provider error was retried."); }
        var blocked = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = throttle.Fetch(unknown, () => { entered.SetResult(); return blocked.Task; }, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();
        var second = throttle.Fetch<int>(unknown, () => throw new InvalidOperationException("Cancelled request reached provider."), cancellation.Token);
        cancellation.Cancel();
        try { await second; throw new InvalidOperationException("Provider slot wait ignored cancellation."); }
        catch (OperationCanceledException) { }
        blocked.SetResult(1); await first;
        Console.WriteLine("Episode provider checks passed: bounded native/unknown concurrency, Retry-After, limited retries, permanent failures and cancellable waits.");

        async Task Concurrency(object provider, int expected)
        {
            var active = 0; var seen = new ConcurrentBag<int>();
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => throttle.Fetch(provider, async () =>
            {
                seen.Add(Interlocked.Increment(ref active));
                try { await Task.Delay(350); return 1; }
                finally { Interlocked.Decrement(ref active); }
            }, CancellationToken.None)));
            Require(seen.Max() == expected, "Unexpected provider concurrency: " + seen.Max());
        }
    }
    private sealed class TestProvider;
    private sealed class ProviderError(int code, string delay) : Exception("Synthetic provider failure")
    {
        public int StatusCode => code;
        public Dictionary<string, IEnumerable<string>> Headers => new() { ["Retry-After"] = [delay] };
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}

// Matches the native provider's public type name; no network client is instantiated.
namespace Jellyfin.Plugin.Tvdb.Providers
{
    public sealed class TvdbEpisodeProvider;
}
