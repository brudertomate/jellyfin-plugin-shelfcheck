using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace ShelfCheck;

public static class SeasonNfoIds
{
    private const int MaximumBytes = 4 * 1024 * 1024;

    public static SeasonNfoSnapshot Read(string directory)
    {
        var path = Path.Combine(directory, "season.nfo");
        try
        {
            // Directory enumeration distinguishes an absent NFO from an inaccessible directory.
            var matches = Directory.EnumerateFileSystemEntries(directory)
                .Where(entry => Path.GetFileName(entry).Equals("season.nfo", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length == 0) return new(path, false, "Missing", []);
            if (matches.Length != 1) return new(path, true, "Ambiguous", [], "Mehrere season.nfo-Dateien mit unterschiedlicher Großschreibung.");
            path = matches[0];
            var info = new FileInfo(path);
            if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return new(path, true, "Unsupported", [], "NFO ist kein reguläres, unverknüpftes Dokument.");
            if (info.Length > MaximumBytes) return new(path, true, "TooLarge", [], "NFO überschreitet das Leselimit von 4 MiB.");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var buffer = new MemoryStream();
            var block = new byte[8192];
            int count;
            while ((count = stream.Read(block)) > 0)
            {
                if (buffer.Length + count > MaximumBytes) return new(path, true, "TooLarge", [], "NFO überschreitet das Leselimit von 4 MiB.");
                buffer.Write(block, 0, count);
            }
            var bytes = buffer.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            try
            {
                using var input = new MemoryStream(bytes, false);
                using var reader = XmlReader.Create(input, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaximumBytes
                });
                var document = XDocument.Load(reader);
                if (document.Root?.Name != "season") return new(path, true, hash, [], "NFO hat kein eindeutiges season-Wurzelelement.");
                var values = new List<SeasonNfoValue>();
                foreach (var node in document.Root.Elements())
                {
                    var tag = node.Name.LocalName.ToLowerInvariant();
                    var provider = tag switch
                    {
                        "tvdbid" => "Tvdb", "tmdbid" => "Tmdb",
                        "uniqueid" => node.Attribute("type")?.Value.Trim().ToLowerInvariant() switch { "tvdb" or "tvdbid" => "Tvdb", "tmdb" or "tmdbid" => "Tmdb", _ => null },
                        _ => null
                    };
                    if (provider is not null)
                    {
                        if (node.HasElements || node.Name.Namespace != XNamespace.None)
                            return new(path, true, hash, [], "Verschachtelter oder namensraumgebundener ID-Tag ist unklar.");
                        values.Add(new(provider, tag == "uniqueid" ? "uniqueid[type=" + provider.ToLowerInvariant() + "]" : tag, node.Value.Trim()));
                    }
                    if (tag == "id" && !string.IsNullOrWhiteSpace(node.Value))
                        return new(path, true, hash, values.ToArray(), "Mehrdeutiger id-Tag ohne eindeutige Anbieterzuordnung.");
                }
                return new(path, true, hash, values.ToArray());
            }
            catch (XmlException) { return new(path, true, hash, [], "NFO enthält ungültiges oder nicht unterstütztes XML."); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(path, true, "Unreadable", [], "NFO oder Staffelordner ist nicht vollständig lesbar (" + ex.GetType().Name + ").");
        }
    }
}
