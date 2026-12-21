using System.Reflection;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using ShelfCheck;

public static class PosterFilterChecks
{
    public static async Task Run(string root)
    {
        var series = Path.Combine(root, "TV", "Series");
        var secondSeries = Path.Combine(root, "TV", "Second Series");
        var season = Path.Combine(series, "Season 01");
        var movie = Path.Combine(root, "Movies", "Movie");
        var looseMovie = Path.Combine(root, "Movies", "Loose.mkv");
        var existingPlaceholder = Path.Combine(root, "TV", "Series with placeholder");
        var paths = DispatchProxy.Create<IApplicationPaths, TestPaths>();
        ((TestPaths)(object)paths).Root = root;
        var store = new ReportStore(paths);
        await store.PublishAsync(new Report
        {
            Roots = [new("Movies", Path.Combine(root, "Movies"), "movies")],
            Findings = [new("TV", series, "Serie", "MissingCover", ""),
                new("TV", secondSeries, "Serie", "MissingCover", ""),
                new("TV", season, "Staffel", "MissingCover", ""),
                new("Movies", movie, "Film", "MissingCover", ""),
                new("Movies", looseMovie, "Videodatei", "MissingCover", ""),
                new("TV", existingPlaceholder, "Serie", "MissingCover", "")]
        }, CancellationToken.None);
        // Load the saved report as it would be read after a plugin update.
        store = new ReportStore(paths);
        var placeholders = new PlaceholderIndex(paths);
        placeholders.Set(existingPlaceholder, true);
        var controller = new ReportController(store, null!, new ScanControl(), placeholders);
        JsonElement Get(string code, string kind, int limit = 50) => JsonSerializer.SerializeToElement(
            ((OkObjectResult)controller.Get(code, null, null, limit: limit, kind: kind)).Value);

        var report = Get("MissingCover", "Serie", 1);
        if (report.GetProperty("Filtered").GetInt32() != 2 || report.GetProperty("Items").GetArrayLength() != 1 ||
            report.GetProperty("Counts").GetProperty("MissingCover").GetInt32() != 2 ||
            report.GetProperty("Counts").GetProperty("PlaceholderCover").GetInt32() != 1 ||
            Get("MissingCover", "Staffel").GetProperty("Filtered").GetInt32() != 1 ||
            Get("MissingCover", "Film").GetProperty("Filtered").GetInt32() != 2 ||
            Get("MissingCover", "Videodatei").GetProperty("Filtered").GetInt32() != 0 ||
            Get("MissingCover", "").GetProperty("Filtered").GetInt32() != 5)
            throw new InvalidOperationException("Poster type filter or report counts include the wrong findings.");

        await using var actions = new FindingActions(store, null!, null!, null!, paths, null!, null!, null!, null!, placeholders);
        var all = actions.Prepare(new("Images", true, null, "MissingCover", "TV", null, Kind: "Serie", UsePlaceholder: false));
        if (!all.Paths.SequenceEqual([series, secondSeries]) || all.Kind != "Serie" || all.UsePlaceholder)
            throw new InvalidOperationException("Series poster bulk preview did not preserve the active filters and options.");

        var selected = actions.Prepare(new("Images", false, [series, season, movie], "MissingCover", null, null, Kind: "Staffel"));
        if (!selected.Paths.SequenceEqual([season]) || !selected.UsePlaceholder)
            throw new InvalidOperationException("Explicit selection bypassed the poster type filter.");

        var movies = actions.Prepare(new("Images", true, null, "MissingCover", null, null, Kind: "Film"));
        if (!movies.Paths.SequenceEqual([movie, looseMovie]) || !movies.UsePlaceholder)
            throw new InvalidOperationException("Movie poster filter failed to include individually stored films.");

        var retry = actions.Prepare(new("Images", true, null, "PlaceholderCover", null, null, Kind: "Serie"));
        if (!retry.Paths.SequenceEqual([existingPlaceholder]))
            throw new InvalidOperationException("Series placeholder retry did not respect the type filter.");

        var legacy = JsonSerializer.Deserialize<ActionRequest>("""{"Action":"Images","AllMatching":true} """)!;
        if (!legacy.UsePlaceholder || actions.Prepare(legacy).Paths.Length != 6)
            throw new InvalidOperationException("Existing image action requests lost their previous behavior.");
        SqliteConnection.ClearAllPools();
        Console.WriteLine("Poster type filters and bulk action previews passed.");
    }
}
