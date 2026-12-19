using System.Text.Json;
using ProteusAutoEngine.Compiler;
using ProteusAutoEngine.Library;
using ProteusAutoEngine.Model;
using ProteusAutoEngine.Planner;
using ProteusAutoEngine.Routing;

if (args.Length < 2)
{
    Console.WriteLine("Usage:");
    Console.WriteLine("  ProteusAutoEngine inspect <PART_NAME> [LIB_FILE]");
    Console.WriteLine("  ProteusAutoEngine search <KEYWORD> [MAX]");
    Console.WriteLine("  ProteusAutoEngine validate <circuit.json>");
    Console.WriteLine("  ProteusAutoEngine compile <circuit.json> <output.pdsprj> [--layout <layout.json>]");
    return 1;
}

string cmd = args[0].ToLowerInvariant();
try
{
    switch (cmd)
    {
        case "inspect":
        {
            var entry = new LibExtractor().FindPart(args[1], args.Length > 2 ? args[2] : null);
            Console.WriteLine($"PART: {entry.Name} ({Path.GetFileName(entry.LibPath)} @ 0x{entry.Offset:X}, size={entry.SizeField}B, devFlags=0x{entry.DevHeaderFlags:X4})");
            Console.WriteLine($"  Prefix={entry.Prefix} Package={entry.Package} Pinout={entry.PinoutName ?? "-"} Companion={entry.CompanionPinout?.Name ?? "-"}");
            Console.WriteLine($"  HasModfile={entry.HasModfile} HasPrimitive={entry.HasPrimitive} PinCount={entry.PinCount}");
            Console.WriteLine($"  Props: {string.Join(" | ", entry.DefaultProperties.Select(kv => $"{kv.Key}={kv.Value}"))}");
            Console.WriteLine($"  Pins ({entry.Pins.Count}):");
            foreach (var p in entry.Pins)
                Console.WriteLine($"    [{p.Index}] {p.Name,-8} num={p.Number,-4} dir={p.Direction,-6} sym={p.SymbolName,-12} attach=({p.AttachXThou},{p.AttachYThou}) tip=({p.TipXThou},{p.TipYThou}) flags=0x{p.Flags:X5}");
            return 0;
        }
        case "search":
        {
            int max = args.Length > 2 && int.TryParse(args[2], out var m) ? m : 25;
            var hits = new IdxReader().Search(args[1], max);
            Console.WriteLine($"Found {hits.Count} match(es) for '{args[1]}':");
            foreach (var h in hits)
                Console.WriteLine($"  {h.PartName,-22} [{h.LibName}] {h.Category} / {h.SubCategory} - {h.Description}");
            return 0;
        }
        case "validate":
        {
            var spec = LoadSpec(args[1]);
            var extractor = new LibExtractor();
            var libMap = spec.Components.ToDictionary(c => c.Ref, c => extractor.FindPart(c.LibraryPart, c.LibFile), StringComparer.OrdinalIgnoreCase);
            int uid = 1;
            var placed = GridPlacer.PlaceAll(spec, libMap, ref uid);
            var pinMap = placed.ToDictionary(p => p.Spec.Ref, p => p.Pins, StringComparer.OrdinalIgnoreCase);
            var res = NetlistValidator.Validate(spec, libMap, pinMap);
            foreach (var w in res.Warnings) Console.WriteLine($"WARN: {w}");
            foreach (var e in res.Errors) Console.Error.WriteLine($"ERROR: {e}");
            if (!res.IsValid) return 2;
            Console.WriteLine($"OK: '{spec.ProjectName}' ({spec.Components.Count} comps, {spec.Nets.Count} nets, {res.Warnings.Count} warning(s))");
            return 0;
        }
        case "compile":
        {
            if (args.Length < 3)
                throw new ArgumentException("Usage: compile <circuit.json> <output.pdsprj> [--layout <layout.json>]");
            var spec = LoadSpec(args[1]);
            string? layoutOut = null;
            for (int i = 3; i < args.Length - 1; i++)
                if (args[i].Equals("--layout", StringComparison.OrdinalIgnoreCase))
                    layoutOut = args[i + 1];

            var compiled = PdsprjCompiler.CompileProject(spec, args[2], layoutOut);
            Console.WriteLine($"OK: Compiled '{compiled.ProjectName}' -> {compiled.OutputPdsprj}");
            Console.WriteLine($"    Components={compiled.Components.Count}, Junctions={compiled.Junctions.Count}, Wires={compiled.Wires.Count}, Terminals={compiled.Terminals.Count}");
            return 0;
        }
        default:
            Console.Error.WriteLine($"Unknown command: {args[0]}");
            return 1;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine($"FAIL: {ex.Message}");
    return 1;
}

static CircuitSpec LoadSpec(string path)
{
    return JsonSerializer.Deserialize<CircuitSpec>(File.ReadAllText(path))
           ?? throw new InvalidDataException($"Gagal membaca CircuitIR JSON dari {path}.");
}
