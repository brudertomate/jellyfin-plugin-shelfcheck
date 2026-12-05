using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;

namespace ShelfCheck;

// Bound requests rather than imposing a delay on every local episode check.
public sealed class EpisodeProviderThrottle
{
    private sealed class Gate(int concurrency, int interval)
    {
        public readonly SemaphoreSlim Slots = new(concurrency);
        public readonly SemaphoreSlim Starts = new(1);
        public readonly int Interval = interval;
        public DateTime Next;
    }
    private readonly ConcurrentDictionary<Type, Gate> _gates = new();
    public async Task<T> Fetch<T>(object provider, Func<Task<T>> fetch, CancellationToken token)
    {
        var type = provider.GetType();
        var known = type.FullName is "Jellyfin.Plugin.Tvdb.Providers.TvdbEpisodeProvider" or
            "MediaBrowser.Providers.Plugins.Tmdb.TV.TmdbEpisodeProvider";
        var gate = _gates.GetOrAdd(type, _ => new(known ? 2 : 1, known ? 100 : 200));
        await gate.Slots.WaitAsync(token);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                await gate.Starts.WaitAsync(token);
                try
                {
                    var wait = gate.Next - DateTime.UtcNow;
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, token);
                    gate.Next = DateTime.UtcNow.AddMilliseconds(gate.Interval);
                }
                finally { gate.Starts.Release(); }
                try { return await fetch(); }
                catch (Exception ex) when (!token.IsCancellationRequested && Code(ex) is 429 or >= 500)
                {
                    var delay = RetryAfter(ex) ?? TimeSpan.FromSeconds(Math.Pow(2, attempt + 1));
                    await gate.Starts.WaitAsync(token);
                    try { var next = DateTime.UtcNow.Add(delay); if (next > gate.Next) gate.Next = next; }
                    finally { gate.Starts.Release(); }
                    if (attempt >= 2 || delay > TimeSpan.FromMinutes(5)) throw;
                }
            }
        }
        finally { gate.Slots.Release(); }
    }
    private static object? Property(object value, string name) => value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(value);
    private static int? Code(Exception ex) => ex is HttpRequestException request && request.StatusCode is { } code ? (int)code :
        int.TryParse(Property(ex, "StatusCode")?.ToString(), out var number) ? number : null;
    private static TimeSpan? RetryAfter(Exception ex)
    {
        if (Property(ex, "Headers") is not IEnumerable headers) return null;
        foreach (var header in headers)
        {
            if (header is null || !string.Equals(Property(header, "Key")?.ToString(), "Retry-After", StringComparison.OrdinalIgnoreCase)) continue;
            var value = Property(header, "Value");
            foreach (var text in value is IEnumerable<string> values ? values : new[] { value?.ToString() ?? "" })
            {
                if (double.TryParse(text, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0) return TimeSpan.FromSeconds(Math.Min(seconds, 86400));
                if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, out var until)) return until > DateTimeOffset.UtcNow ? until - DateTimeOffset.UtcNow : TimeSpan.Zero;
            }
        }
        return null;
    }
}
