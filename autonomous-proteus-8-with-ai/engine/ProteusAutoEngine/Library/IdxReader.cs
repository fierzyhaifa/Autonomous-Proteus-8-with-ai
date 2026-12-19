using System.Buffers.Binary;
using System.Text;

namespace ProteusAutoEngine.Library;

public sealed record IdxSearchResult(string LibName, string PartName, string Category, string SubCategory, string Description);

public sealed class IdxReader
{
    private readonly string _idxDir;

    public IdxReader(string proteusRoot = @"C:\Program Files (x86)\Labcenter Electronics\Proteus 8 Professional")
    {
        _idxDir = Path.Combine(proteusRoot, "DATA", "Library Indexing");
    }

    public List<IdxSearchResult> Search(string keyword, int maxResults = 25)
    {
        var results = new List<IdxSearchResult>();
        if (!Directory.Exists(_idxDir)) return results;

        var needle = keyword.Trim();
        var libExtractor = new LibExtractor(Path.GetDirectoryName(Path.GetDirectoryName(_idxDir)!)!);
        var libFiles = Directory.GetFiles(Path.Combine(Path.GetDirectoryName(_idxDir)!, "LIBRARY"), "*.LIB");

        foreach (var libFile in libFiles)
        {
            string libName = Path.GetFileName(libFile);
            foreach (var entry in libExtractor.EnumerateNames(libFile))
            {
                if (entry.StartsWith("[") || entry.StartsWith("$")) continue;
                if (entry.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    var part = libExtractor.TryFindPart(entry, libName);
                    results.Add(new IdxSearchResult(
                        libName,
                        entry,
                        part?.Category ?? "",
                        part?.SubCategory ?? "",
                        part?.Description ?? ""));
                    if (results.Count >= maxResults) return results;
                }
            }
        }
        return results;
    }

    public List<string> ListIndexFiles()
    {
        if (!Directory.Exists(_idxDir)) return new List<string>();
        return Directory.GetFiles(_idxDir, "*.IDX").Select(Path.GetFileName).Where(n => n != null).Cast<string>().OrderBy(x => x).ToList();
    }
}
