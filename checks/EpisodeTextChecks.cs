using System.Reflection;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using ShelfCheck;

public static class EpisodeTextChecks
{
    public static async Task Run(string root)
    {
        var calls = new List<string>();
        EpisodeTextSource Source(string name, Func<string, EpisodeText?> fetch) => new(name, (language, _) =>
        {
            calls.Add(name + ":" + language);
            return Task.FromResult(fetch(language));
        });
        static Task<string?> Original(CancellationToken _) => Task.FromResult<string?>("ja");
        var mixed = await EpisodeTextSearch.Run([
            Source("First", language => language switch { "de" => new("Folge 1", null), "en" => new("English", "English plot"), _ => null }),
            Source("Second", language => language == "de" ? new("Deutscher Titel", null) : new("Other title", "Other plot"))
        ], Original, true, true, CancellationToken.None);
        Require(mixed.Title is { Text: "Deutscher Titel", Language: "de", Provider: "Second" } &&
            mixed.Overview is { Text: "English plot", Language: "en", Provider: "First" } &&
            calls.SequenceEqual(["First:de", "Second:de", "First:en"]), "Language must outrank provider, independently for each field.");

        calls.Clear();
        var original = await EpisodeTextSearch.Run([Source("Provider", language => language switch
        {
            "de" => new("Episode 5", "  "), "en" => new(null, "English plot"), "ja" => new("本当のタイトル", "Original plot"), _ => null
        })], Original, true, true, CancellationToken.None);
        Require(original.Title is { Language: "ja" } && original.Overview is { Language: "en" } &&
            calls.SequenceEqual(["Provider:de", "Provider:en", "Provider:ja"]), "Original language fallback or independently retained English description failed.");

        calls.Clear();
        var german = await EpisodeTextSearch.Run([Source("Provider", _ => new("Titel", "Inhalt"))],
            _ => throw new Exception("Unnecessary original-language request"), true, true, CancellationToken.None);
        Require(calls.SequenceEqual(["Provider:de"]) && german.Notes.Count == 0, "Search did not stop after both German fields were found.");

        var lockedTitle = await EpisodeTextSearch.Run([Source("Provider", _ => new("Titel", "Inhalt"))], Original, false, true, CancellationToken.None);
        Require(lockedTitle.Title is null && lockedTitle.Overview is not null, "A field excluded by policy was populated.");

        calls.Clear();
        var unavailable = await EpisodeTextSearch.Run([Source("Provider", _ => new("Episode 1", null))],
            _ => Task.FromResult<string?>(null), true, true, CancellationToken.None);
        Require(unavailable.Title is null && unavailable.Overview is null && unavailable.Notes.Count == 1 &&
            calls.SequenceEqual(["Provider:de", "Provider:en"]), "Unknown original language was guessed or a generic provider title was used.");
        calls.Clear();
        await EpisodeTextSearch.Run([Source("Provider", _ => null)], _ => Task.FromResult<string?>("de-DE"), true, true, CancellationToken.None);
        Require(calls.Count == 2, "German original language was queried redundantly.");

        var foreignFallback = await EpisodeTextSearch.Run([
            Source("Fallback", _ => new("English", "English plot", "en")),
            Source("German", language => language == "de" ? new("Deutsch", "Deutsche Handlung", "de-DE") : null)
        ], Original, true, true, CancellationToken.None);
        Require(foreignFallback.Title is { Text: "Deutsch", Provider: "German" }, "Provider fallback was incorrectly ranked as German.");
        var providerOrder = await EpisodeTextSearch.Run([
            Source("First", _ => new("English first", "Plot first", "en")),
            Source("Second", _ => new("English second", "Plot second", "en"))
        ], Original, true, true, CancellationToken.None);
        Require(providerOrder.Title is { Provider: "First", Language: "en" }, "Deferred provider fallback lost provider priority.");

        var errors = await EpisodeTextSearch.Run([
            new("Offline", (_, _) => throw new IOException("Unavailable")),
            Source("Working", _ => new("Titel", "Handlung"))
        ], Original, true, true, CancellationToken.None);
        Require(errors.Title is not null && errors.HasErrors && errors.Notes.Single().Contains("Offline"), "A provider failure hid successful results or was discarded.");
        var none = await EpisodeTextSearch.Run([], Original, true, true, CancellationToken.None);
        Require(none.Title is null && none.Notes.Single().Contains("Kein aktiver"), "Disabled providers were treated as successful.");
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            try
            {
                await EpisodeTextSearch.Run([Source("Provider", _ => null)], Original, true, true, cancellation.Token);
                throw new Exception("Episode search ignored cancellation.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
        Require(new[] { "Folge 1", "Episode 03", "S01E02", "第3話", "" }.All(value => EpisodeTextSearch.MissingTitle(value)) &&
            !EpisodeTextSearch.MissingTitle("Episode 1: Der Anfang") && !EpisodeTextSearch.MissingTitle("Pilot") &&
            EpisodeTextSearch.MissingTitle("Show.S01E02", Path.Join(root, "Show.S01E02.mkv")), "Missing-title detection regressed.");
        Require(EpisodeTextSearch.NormalizeLanguage("jpn") == "ja" && EpisodeTextSearch.NormalizeLanguage("ger") == "de" &&
            EpisodeTextSearch.NormalizeLanguage("ENG") == "en" && EpisodeTextSearch.NormalizeLanguage("und") is null, "Original-language normalization failed.");

        var paths = DispatchProxy.Create<IApplicationPaths, TestPaths>();
        ((TestPaths)(object)paths).Root = root;
        var store = new EpisodeTextStore(paths);
        Require(store.Settings().Libraries.Length == 0 && store.Run() is null, "Episode sync must start with no libraries enabled.");
        var settings = new EpisodeTextSettings([Guid.NewGuid()], true);
        store.Settings(settings);
        var run = new EpisodeTextRun(DateTime.UtcNow.Ticks, "Preview", "Running", DateTime.UtcNow, settings, 55);
        store.Run(run, true);
        for (var index = 0; index < 55; index++) store.Row(new(Guid.NewGuid(), "Episode " + index, "/shows/ep.mkv", "Proposed", "Folge 1", null,
            new("Titel", "de", "Provider"), new("Plot", "en", "Provider"), ""));
        var page = store.Report("Proposed", 50);
        Require(page.Total == 55 && page.Items.Count == 5 && page.Counts["Proposed"] == 55, "Episode report pagination lost entries.");
        var first = store.Report("Proposed", 0).Items[0];
        store.Row(first with { Status = "Changed" });
        Require(store.Report("Changed", 0).Items.Single().BeforeTitle == "Folge 1" && store.Report("Proposed", 0).Total == 54,
            "Applying an episode row lost its before-value or left it pending.");
        Require(JsonSerializer.Serialize(run).Contains("\"Id\":\"" + run.Id + "\""), "Run id is unsafe for JavaScript number precision.");
        var reopened = new EpisodeTextStore(paths);
        Require(reopened.Run() is { State: "Interrupted" } && reopened.Settings().Replace && reopened.Report(null, 0).Total == 55,
            "Server restart lost episode settings/results or left an active run stuck.");
        reopened.Run(run with { Id = run.Id + 1, State = "Completed" }, true);
        Require(reopened.Report(null, 0).Total == 0, "New preview retained stale proposals.");
        Require(new EpisodeTextStore(paths).Run() is { State: "Completed" }, "Completed preview was changed during restart.");
        var direct = run with { Id = run.Id + 2, Mode = "Sync", State = "Running", Scope = "test" };
        reopened.Run(direct, true);
        var work = Enumerable.Range(0, 260).Select(_ => Guid.NewGuid()).ToArray();
        reopened.Prepare(direct, work, CancellationToken.None);
        Require(reopened.Batch().Count == 128 && reopened.WorkCounts() == (260, 0), "Durable queue was not bounded or complete.");
        var writing = first with { Id = work[0], Status = "Writing" };
        reopened.Row(writing);
        Require(reopened.Batch()[0].Writing == writing && reopened.WorkCounts().Done == 0, "Write-ahead entry was treated as complete.");
        reopened.Row(writing with { Status = "Changed" });
        reopened.Row(writing with { Status = "Changed" });
        Require(reopened.Counts().GetValueOrDefault("Changed") == 1 && !reopened.Counts().ContainsKey("Writing") && reopened.WorkCounts().Done == 1,
            "Cached counters drifted after replacing a journal entry.");
        var restart = new EpisodeTextStore(paths);
        Require(restart.Run() is { Mode: "Sync", State: "Paused", Phase: "Processing" } && restart.WorkCounts() == (260,1) &&
            restart.Counts().GetValueOrDefault("Changed") == 1, "Restart lost resumable queue/counters.");
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            try { restart.Prepare(direct, [Guid.NewGuid()], cancellation.Token); throw new InvalidOperationException("Queue preparation ignored cancellation."); }
            catch (OperationCanceledException) { }
        }
        Require(restart.WorkCounts() == (260,1), "Cancelled preparation committed partial work.");
        restart.Run(direct with { Id = direct.Id + 1 }, true);
        Require(restart.WorkCounts() == (0,0) && restart.Report(null,0).Total == 0 && restart.Counts().Count == 0,
            "Fresh direct run retained old suggestions or work.");
        Console.WriteLine("Episode text checks passed: language/provider priority, independent field fallback, placeholders, failures, cancellation, report persistence and pagination.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
