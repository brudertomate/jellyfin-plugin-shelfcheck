using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace ShelfCheck;

public static class SeasonRepairFiles
{
    public static string Hash(byte[]? bytes) => bytes is null ? "Missing" : Convert.ToHexString(SHA256.HashData(bytes));
    public static byte[]? Read(string path)
    {
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) throw new SeasonRepairConflict("NFO ist kein reguläres Dokument.");
            using var buffer = new MemoryStream(); var block = new byte[8192]; int count;
            while ((count = input.Read(block)) > 0)
            {
                if (buffer.Length + count > 4 * 1024 * 1024) throw new SeasonRepairConflict("NFO überschreitet 4 MiB.");
                buffer.Write(block, 0, count);
            }
            return buffer.ToArray();
        }
        catch (FileNotFoundException) { return null; }
    }
    public static void Check(string path, string expected)
    {
        if (Hash(Read(path)) != expected) throw new SeasonRepairConflict("NFO seit der Vorschau oder während der Aktion verändert.");
    }
    public static void Remove(string path, string expected)
    {
        Check(path, expected);
        if (expected == "Missing") return;
        if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0) throw new SeasonRepairConflict("NFO ist schreibgeschützt.");
        File.Delete(path);
    }
    public static void Install(string path, byte[]? bytes)
    {
        Check(path, "Missing");
        if (bytes is null) return;
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, ".shelfcheck-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            WriteNew(temporary, bytes); File.Move(temporary, path, false);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public static void WriteNew(string path, byte[] bytes)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(bytes); output.Flush(true);
    }
    public static byte[] Fresh(byte[]? original, SeasonRepairState state, Dictionary<string, string> ids)
    {
        XDocument document;
        if (original is null)
        {
            document = new(new XElement("season", new XElement("title", state.Name), new XElement("seasonnumber", state.Number),
                new XElement("dateadded", state.Created.ToString("O", CultureInfo.InvariantCulture))));
            if (state.Premiere is { } date) document.Root!.Add(new XElement("premiered", date.ToString("O", CultureInfo.InvariantCulture)));
            if (state.Overview is not null) document.Root!.Add(new XElement("plot", state.Overview));
            foreach (var provider in SeasonIdRules.Providers)
                if (!ids.ContainsKey(provider) && state.Ids.TryGetValue(provider, out var value)) document.Root!.Add(new XElement(provider.ToLowerInvariant() + "id", value));
        }
        else
        {
            using var input = new MemoryStream(original, false);
            using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024 });
            document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        if (document.Root?.Name != "season") throw new SeasonRepairConflict("Kein eindeutiges season-Dokument.");
        foreach (var (provider, id) in ids)
        {
            if (SeasonIdRules.Id(id) != id || !SeasonIdRules.Providers.Contains(provider)) throw new SeasonRepairConflict("Ungültiger Reparaturvorschlag.");
            var key = provider.ToLowerInvariant();
            var nodes = document.Root.Elements().Where(node => node.Name.LocalName.Equals(key + "id", StringComparison.OrdinalIgnoreCase) ||
                (node.Name.LocalName.Equals("uniqueid", StringComparison.OrdinalIgnoreCase) &&
                 new[] { key, key + "id" }.Contains(node.Attribute("type")?.Value.Trim().ToLowerInvariant()))).ToArray();
            foreach (var node in nodes) node.Value = id;
            if (!nodes.Any(node => node.Name.LocalName.Equals(key + "id", StringComparison.OrdinalIgnoreCase))) document.Root.Add(new XElement(key + "id", id));
            if (!nodes.Any(node => node.Name.LocalName.Equals("uniqueid", StringComparison.OrdinalIgnoreCase))) document.Root.Add(new XElement("uniqueid", new XAttribute("type", key), id));
        }
        document.Declaration = new XDeclaration("1.0", "utf-8", null);
        using var output = new MemoryStream();
        using (var writer = XmlWriter.Create(output, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false, CloseOutput = false })) document.Save(writer);
        return output.ToArray();
    }
}
