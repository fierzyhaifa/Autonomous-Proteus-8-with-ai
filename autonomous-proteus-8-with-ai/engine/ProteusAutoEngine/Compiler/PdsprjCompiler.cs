using System.IO.Compression;
using System.Text.Json;
using ProteusAutoEngine.Library;
using ProteusAutoEngine.Model;
using ProteusAutoEngine.Planner;
using ProteusAutoEngine.Routing;

namespace ProteusAutoEngine.Compiler;

public static class PdsprjCompiler
{
    public static CompiledLayout CompileProject(CircuitSpec spec, string outputPdsprj, string? layoutJsonOut = null)
    {
        string templatePath = spec.TemplatePdsprj ?? Path.Combine(AppContext.BaseDirectory, "templates",
            spec.Components.Count > 12 ? "blank_a3_proteus813.pdsprj" : "blank_proteus813.pdsprj");
        if (!File.Exists(templatePath))
        {
            string tplName = spec.TemplatePdsprj is not null ? Path.GetFileName(spec.TemplatePdsprj) : (spec.Components.Count > 12 ? "blank_a3_proteus813.pdsprj" : "blank_proteus813.pdsprj");
            string wsFallback = Path.Combine(Directory.GetCurrentDirectory(), "engine", "ProteusAutoEngine", "templates", tplName);
            if (File.Exists(wsFallback)) templatePath = wsFallback;
        }
        if (!File.Exists(templatePath))
            throw new FileNotFoundException($"Template .pdsprj tidak ditemukan: {templatePath}");

        var extractor = new LibExtractor();
        var libMap = new Dictionary<string, LibEntry>(StringComparer.OrdinalIgnoreCase);
        var uniqueDevs = new Dictionary<string, LibEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var comp in spec.Components)
        {
            var lib = extractor.FindPart(comp.LibraryPart, comp.LibFile);
            libMap[comp.Ref] = lib;
            uniqueDevs[lib.Name] = lib;
        }

        int nextUid = 1;
        var placed = GridPlacer.PlaceAll(spec, libMap, ref nextUid);
        var pinMap = placed.ToDictionary(p => p.Spec.Ref, p => p.Pins, StringComparer.OrdinalIgnoreCase);

        var validation = NetlistValidator.Validate(spec, libMap, pinMap);
        foreach (var w in validation.Warnings)
            Console.Error.WriteLine($"WARN: {w}");
        if (!validation.IsValid)
            throw new InvalidOperationException("Validasi netlist gagal:\n- " + string.Join("\n- ", validation.Errors));

        var routed = OrthogonalRouter.RouteAll(spec, pinMap, placed, nextUid);

        var (templateDsn, templateCdb) = ReadTemplateEntries(templatePath);
        byte[] rootDsn = DsnBuilder.BuildRootDsn(templateDsn, uniqueDevs, placed, routed.Junctions, routed.Wires, routed.Terminals);
        byte[] rootCdb = CdbBuilder.BuildRootCdb(templateCdb, placed);

        string outFull = Path.GetFullPath(outputPdsprj);
        Directory.CreateDirectory(Path.GetDirectoryName(outFull)!);
        PackageProject(templatePath, outFull, rootDsn, rootCdb);

        var layout = new CompiledLayout(spec.ProjectName, outFull, placed, routed.Junctions, routed.Wires, routed.Terminals);
        if (!string.IsNullOrWhiteSpace(layoutJsonOut))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(layoutJsonOut))!);
            File.WriteAllText(layoutJsonOut, JsonSerializer.Serialize(layout, new JsonSerializerOptions { WriteIndented = true }));
        }
        return layout;
    }

    public static (byte[] RootDsn, byte[] RootCdb) ReadTemplateEntries(string templatePdsprj)
    {
        using var zip = ZipFile.OpenRead(templatePdsprj);
        byte[] dsn = ReadEntryBytes(zip, "ROOT.DSN");
        byte[] cdb = ReadEntryBytes(zip, "ROOT.CDB");
        return (dsn, cdb);
    }

    public static void PackageProject(string templatePdsprj, string outputPdsprj, byte[] rootDsn, byte[] rootCdb)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "pdsprj_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            ZipFile.ExtractToDirectory(templatePdsprj, tempDir);
            File.WriteAllBytes(Path.Combine(tempDir, "ROOT.DSN"), rootDsn);
            File.WriteAllBytes(Path.Combine(tempDir, "ROOT.CDB"), rootCdb);
            if (File.Exists(outputPdsprj)) File.Delete(outputPdsprj);
            ZipFile.CreateFromDirectory(tempDir, outputPdsprj);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    private static byte[] ReadEntryBytes(ZipArchive zip, string entryName)
    {
        var entry = zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, entryName, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException($"Entry '{entryName}' tidak ditemukan di template .pdsprj.");
        using var s = entry.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
