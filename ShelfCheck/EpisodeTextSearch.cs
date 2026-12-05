using System.Globalization;
using System.Text.RegularExpressions;

namespace ShelfCheck;

public sealed record EpisodeText(string? Title, string? Overview, string? Language = null);
public sealed record EpisodeTextSource(string Name, Func<string, CancellationToken, Task<EpisodeText?>> Fetch);
public sealed record EpisodeTextValue(string Text, string Language, string Provider);
public sealed record EpisodeTextResult(EpisodeTextValue? Title, EpisodeTextValue? Overview, List<string> Notes, bool HasErrors = false);

public static partial class EpisodeTextSearch
{
    private static readonly Dictionary<string, string> LanguageCodes = CultureInfo.GetCultures(CultureTypes.NeutralCultures)
        .Where(culture => culture.TwoLetterISOLanguageName.Length == 2)
        .GroupBy(culture => culture.ThreeLetterISOLanguageName, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => group.First().TwoLetterISOLanguageName, StringComparer.OrdinalIgnoreCase);
    // Number-only labels are provider placeholders too, not successful title translations.
    [GeneratedRegex(@"^(?:(?:folge|episode|ep|episodio|épisode|episódio|aflevering|第)\s*[.#:_-]?\s*\d+(?:\s*[-–/]\s*\d+)?\s*[話集]?|s\d+\s*e\d+|\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    public static bool MissingTitle(string? title, string? path = null) => string.IsNullOrWhiteSpace(title) ||
        Placeholder().IsMatch(title.Trim()) || (!string.IsNullOrWhiteSpace(path) &&
        string.Equals(title.Trim(), Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase));

    public static string? NormalizeLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return null;
        var value = language.Trim().Replace('_', '-').ToLowerInvariant();
        if (value is "und" or "unk" or "zxx") return null;
        var parts = value.Split('-', 2);
        var code = parts[0] switch { "ger" => "de", "fre" => "fr", "dut" => "nl", "chi" => "zh", _ => parts[0] };
        if (LanguageCodes.TryGetValue(code, out var iso)) code = iso;
        return code + (parts.Length > 1 ? "-" + parts[1] : "");
    }

    public static async Task<EpisodeTextResult> Run(IEnumerable<EpisodeTextSource> sources,
        Func<CancellationToken, Task<string?>> originalLanguage, bool titleNeeded, bool overviewNeeded, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var ordered = sources.ToArray();
        var notes = new List<string>();
        var hasErrors = false;
        EpisodeTextValue? title = null, overview = null;
        var deferred = new List<(EpisodeText Text, string Provider)>();
        var languages = new List<string> { "de", "en" };
        if (ordered.Length == 0) return new(null, null, ["Kein aktiver Episoden-Metadatenanbieter vorhanden."]);
        for (var index = 0; index < languages.Count; index++)
        {
            var language = languages[index];
            foreach (var source in ordered)
            {
                token.ThrowIfCancellationRequested();
                foreach (var fallback in deferred.Where(value => value.Provider == source.Name && SameLanguage(value.Text.Language, language)))
                    Accept(fallback.Text, language, source.Name);
                if ((!titleNeeded || title is not null) && (!overviewNeeded || overview is not null)) break;
                try
                {
                    var result = await source.Fetch(language, token);
                    if (result is null) continue;
                    var actual = NormalizeLanguage(result.Language);
                    // Some providers explicitly report their own fallback. Do not rank it as German.
                    if (actual is not null && !SameLanguage(actual, language))
                    {
                        deferred.Add((result, source.Name));
                        continue;
                    }
                    Accept(result, language, source.Name);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) { hasErrors = true; notes.Add(source.Name + " (" + language + "): " + Brief(ex)); }
            }
            if ((!titleNeeded || title is not null) && (!overviewNeeded || overview is not null)) break;
            if (index == 1)
            {
                var original = NormalizeLanguage(await originalLanguage(token));
                if (original is null) notes.Add("Originalsprache der Serie ist nicht hinterlegt oder abrufbar.");
                else if (!languages.Any(value => SameLanguage(value, original))) languages.Add(original);
            }
        }
        return new(title, overview, notes, hasErrors);

        void Accept(EpisodeText result, string language, string provider)
        {
            if (titleNeeded && title is null && !MissingTitle(result.Title))
                title = new(result.Title!.Trim(), language, provider);
            if (overviewNeeded && overview is null && !string.IsNullOrWhiteSpace(result.Overview))
                overview = new(result.Overview.Trim(), language, provider);
        }
    }

    private static bool SameLanguage(string? first, string second) =>
        string.Equals(NormalizeLanguage(first)?.Split('-')[0], second.Split('-')[0], StringComparison.OrdinalIgnoreCase);

    public static string Brief(Exception exception)
    {
        var text = exception.Message.Split(['\r', '\n'])[0];
        return text[..Math.Min(text.Length, 240)];
    }
}
