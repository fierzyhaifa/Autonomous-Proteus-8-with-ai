using ProteusAutoEngine.Library;
using ProteusAutoEngine.Model;

namespace ProteusAutoEngine.Planner;

public static class GridPlacer
{
    public const int GridThou = 100;

    public static List<PlacedComponent> PlaceAll(
        CircuitSpec spec,
        IReadOnlyDictionary<string, LibEntry> libMap,
        ref int nextUid)
    {
        var result = new List<PlacedComponent>();

        int sourceRowY = 1200;
        int counterRowY = 1600;
        int gateRowY = 0;
        int probeRowY = 1200;
        int displayRowY = 1600;

        int sourceColX = -2600;
        int counterColX = -1000;
        int gateColX = 600;
        int displayColX = 1600;
        int probeColX = 2800;

        foreach (var comp in spec.Components)
        {
            var lib = libMap[comp.Ref];
            int x, y;
            if (comp.XThou.HasValue && comp.YThou.HasValue)
            {
                x = comp.XThou.Value;
                y = comp.YThou.Value;
            }
            else
            {
                string upper = lib.Name.ToUpperInvariant();
                if (upper is "CLOCK" or "LOGICSTATE")
                {
                    x = sourceColX;
                    y = sourceRowY;
                    sourceRowY -= 500;
                }
                else if (upper is "7SEG-BCD" or "7SEG-COM-CATHODE" or "7SEG-COM-ANODE")
                {
                    x = displayColX;
                    y = displayRowY;
                    displayRowY -= 1600;
                }
                else if (upper.StartsWith("LOGICPROBE"))
                {
                    x = probeColX;
                    y = probeRowY;
                    probeRowY -= 400;
                }
                else if (lib.Pins.Count >= 8)
                {
                    x = counterColX;
                    y = counterRowY;
                    counterRowY -= 1800;
                }
                else
                {
                    x = gateColX;
                    y = gateRowY;
                    gateRowY -= 800;
                }
            }

            string propsStr = BuildPropertiesString(lib, comp.Properties);
            bool isPrimitiveStyle = lib.HasPrimitive && !lib.HasModfile;
            byte recordTag = GetRecordTag(lib);
            byte typeFlag = GetTypeFlag(lib);

            var endpoints = lib.Pins.Select(p => new PinEndpoint(
                comp.Ref,
                p.Index,
                p.Name,
                p.Number,
                x + p.TipXThou,
                y + p.TipYThou,
                p.Direction
            )).ToList();

            string pkg = lib.Package;
            if (string.Equals(pkg, "NULL", StringComparison.OrdinalIgnoreCase))
                pkg = "";

            result.Add(new PlacedComponent(
                comp,
                nextUid++,
                x,
                y,
                pkg,
                propsStr,
                isPrimitiveStyle,
                recordTag,
                typeFlag,
                endpoints));
        }

        return result;
    }

    public static string BuildPropertiesString(LibEntry lib, Dictionary<string, string>? overrides)
    {
        var merged = new Dictionary<string, string>(lib.DefaultProperties, StringComparer.OrdinalIgnoreCase);

        // Proteus omits {PACKAGE=NULL} in Sheet 1 instance properties for primitives
        if (lib.HasPrimitive && !lib.HasModfile &&
            merged.TryGetValue("PACKAGE", out var pkgVal) &&
            string.Equals(pkgVal, "NULL", StringComparison.OrdinalIgnoreCase))
        {
            merged.Remove("PACKAGE");
        }

        if (overrides is not null)
        {
            foreach (var (k, v) in overrides)
                merged[k] = v;
        }

        var lines = new List<string>();
        foreach (var (k, v) in merged)
            lines.Add($"{{{k}={v}}}\n");

        return string.Concat(lines);
    }

    private static byte GetRecordTag(LibEntry lib)
    {
        if (lib.Name.Equals("CLOCK", StringComparison.OrdinalIgnoreCase))
            return 0x00;
        if (lib.HasPrimitive && !lib.HasModfile && lib.DevHeaderFlags != 0)
            return 0x08;
        return 0x00;
    }

    private static byte GetTypeFlag(LibEntry lib)
    {
        if (lib.Name.Equals("CLOCK", StringComparison.OrdinalIgnoreCase))
            return 0x10;
        if (lib.HasPrimitive && !lib.HasModfile && lib.DevHeaderFlags != 0)
            return 0x10;
        return 0x00;
    }
}
