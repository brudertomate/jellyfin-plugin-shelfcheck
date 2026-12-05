using System.Security.Cryptography;
using System.Text.Json;

namespace ShelfCheck;

public sealed record SeasonIdSettings(Guid[] Libraries, bool VerifyAll = false);
public sealed record SeasonIdRun(Guid Id, string State, string Phase, DateTime StartedUtc, DateTime UpdatedUtc,
    SeasonIdSettings Settings, string Scope, string Environment, int Total = 0, int Captured = 0, int Done = 0,
    string? Current = null, string? Message = null);
public sealed record SeasonNfoValue(string Provider, string Tag, string Value);
public sealed record SeasonNfoSnapshot(string Path, bool Exists, string Hash, SeasonNfoValue[] Values, string? Error = null);
public sealed record SeasonIdSnapshot(Guid Id, Guid SeriesId, string SeriesName, string Name, int? Number, string? Path,
    string? Order, Dictionary<string, string> SeriesIds, Dictionary<string, string> SeasonIds,
    SeasonNfoSnapshot? Nfo, string? Rejection, bool Locked, string Fingerprint = "");
public sealed record SeasonIdEvidence(string Provider, string Status, string? ExpectedId, string Detail,
    string? Version = null, string? RelatedSeriesId = null, string? RelatedSeriesProvider = null);
public sealed record SeasonIdRow(Guid Id, Guid SeriesId, string SeriesName, string Name, int? Number, string Provider,
    string? CurrentId, SeasonNfoValue[] NfoValues, string? ExpectedId, string Status, string Detail,
    string? Path, string? Order, string Fingerprint, DateTime CheckedUtc, string? Version = null, string? SeriesProviderId = null);
public sealed record SeasonIdReport(SeasonIdRun? Run, Dictionary<string, int> Counts, List<SeasonIdRow> Items, int Total, int Offset);

public static class SeasonIdRules
{
    public static readonly string[] Providers = ["Tvdb", "Tmdb"];
    public static string? Id(string? value) => long.TryParse(value?.Trim(), out var number) && number > 0
        ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
    public static string Fingerprint(SeasonIdSnapshot snapshot) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(snapshot with { Fingerprint = "" })));
    public static string? GetId(Dictionary<string, string> ids, string provider) =>
        ids.FirstOrDefault(pair => pair.Key.Equals(provider, StringComparison.OrdinalIgnoreCase)).Value;

    public static SeasonIdRow Classify(SeasonIdSnapshot item, string provider, bool duplicate, bool verifyAll,
        SeasonIdEvidence? evidence = null)
    {
        var current = GetId(item.SeasonIds, provider);
        var nfo = item.Nfo?.Values.Where(value => value.Provider == provider).ToArray() ?? [];
        var values = nfo.Select(value => value.Value).Concat(string.IsNullOrWhiteSpace(current) ? [] : new[] { current }).ToArray();
        var seriesId = Id(GetId(item.SeriesIds, provider));
        var reasons = new List<string>();
        if (seriesId is not null && values.Any(value => Id(value) == seriesId)) reasons.Add("Staffelkennung entspricht der Serienkennung.");
        if (duplicate) reasons.Add("Kennung wird von mehreren Staffelnummern derselben Serie verwendet.");
        if (values.Any(value => Id(value) is null)) reasons.Add("Ungültige Kennung vorhanden.");
        if (values.Select(value => Id(value) ?? value).Distinct().Count() > 1) reasons.Add("Jellyfin- und/oder NFO-Kennungen widersprechen sich.");
        var status = values.Length == 0 ? "Missing" : reasons.Count > 0 ? "Suspect" : "NotChecked";
        if (item.Rejection is not null) { status = "Skipped"; reasons.Add(item.Rejection); }
        else if (item.Nfo?.Error is { } error) { status = "Unclear"; reasons.Add(error); }
        else if (evidence is not null)
        {
            reasons.Add(evidence.Detail);
            status = evidence.Status;
            if (evidence.Status == "Verified")
                status = Id(evidence.ExpectedId) is not { } expected ? "Unclear" : values.Length == 0 ? "Missing" :
                    values.All(value => Id(value) == expected) ? "Correct" : "VerifiedWrong";
        }
        else if (status == "NotChecked") reasons.Add(verifyAll ? "Anbieterprüfung steht aus." : "Keine lokalen Auffälligkeiten; nicht extern geprüft.");
        if (item.Locked) reasons.Add("Metadaten sind gesperrt; diese Prüfung schreibt keine Änderungen.");
        if (item.Nfo is { Exists: false }) reasons.Add("Keine season.nfo vorhanden.");
        return new(item.Id, item.SeriesId, item.SeriesName, item.Name, item.Number, provider, current, nfo,
            evidence?.ExpectedId, status, string.Join(" | ", reasons), item.Path, item.Order, item.Fingerprint, DateTime.UtcNow, evidence?.Version,
            GetId(item.SeriesIds, provider));
    }
}
