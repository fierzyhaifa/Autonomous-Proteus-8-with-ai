using System.Buffers.Binary;
using System.Text;
using ProteusAutoEngine.Model;

namespace ProteusAutoEngine.Compiler;

public static class CdbBuilder
{
    public static byte[] BuildRootCdb(
        byte[] templateCdb,
        IReadOnlyList<PlacedComponent> components)
    {
        if (templateCdb.Length < 0x5C)
            throw new InvalidDataException("Template ROOT.CDB tidak valid (< 92 byte).");

        // Group packaged components into Parts (e.g., U2:A + U2:B -> single Part 'U2')
        var parts = new List<PartGroup>();
        var partByBaseRef = new Dictionary<string, PartGroup>(StringComparer.OrdinalIgnoreCase);
        var elemMeta = new Dictionary<int, (string Ref, List<(string Name, string Num)> Pins, int PartIdx, int SubElemIdx)>();

        foreach (var comp in components)
        {
            bool isPackaged = !comp.IsPrimitiveStyle && !string.IsNullOrEmpty(comp.Package);
            if (!isPackaged)
            {
                elemMeta[comp.Uid] = ("", new List<(string, string)>(), 0, -1);
                continue;
            }

            string baseRef = comp.Spec.Ref.Contains(':')
                ? comp.Spec.Ref[..comp.Spec.Ref.IndexOf(':')]
                : comp.Spec.Ref;

            if (!partByBaseRef.TryGetValue(baseRef, out var pg))
            {
                pg = new PartGroup(
                    parts.Count + 1,
                    baseRef,
                    comp.Spec.Value ?? comp.Spec.LibraryPart,
                    comp.Spec.LibraryPart,
                    comp.Package,
                    comp.PropertiesString,
                    0);
                partByBaseRef[baseRef] = pg;
                parts.Add(pg);
            }

            // Track per-unit INIT overrides (e.g. 74LS76 uses INIT_A / INIT_B on the parent Part in ROOT.CDB)
            if (comp.Spec.Ref.Contains(':') && comp.PropertiesString.Contains("{INIT=", StringComparison.OrdinalIgnoreCase))
            {
                string unit = comp.Spec.Ref[(comp.Spec.Ref.IndexOf(':') + 1)..].ToUpperInvariant();
                var m = System.Text.RegularExpressions.Regex.Match(comp.PropertiesString, @"\{INIT=([^}]+)\}");
                if (m.Success)
                    pg.UnitInits[unit] = m.Groups[1].Value;
            }

            int subIdx = pg.SubCount;
            pg.SubCount++;

            var sigPins = comp.Pins
                .Where(p => p.Direction != PinDirection.Power)
                .Select(p => (p.PinName, p.PinNumber))
                .ToList();

            elemMeta[comp.Uid] = (comp.Spec.Ref, sigPins, pg.Index, subIdx);
        }

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.Latin1);

        // 0x00..0x5C fixed header from Proteus 8.13 template
        bw.Write(templateCdb, 0, 0x5C);

        // Element list
        bw.Write((uint)components.Count);
        foreach (var comp in components)
        {
            var meta = elemMeta[comp.Uid];
            bw.Write((uint)comp.Uid);
            bw.Write(1u);
            bw.Write(0u);
            bw.Write((uint)comp.Uid);
            WriteLenPrefixed(bw, meta.Ref);
            bw.Write((uint)meta.Pins.Count);
            foreach (var (pn, num) in meta.Pins)
            {
                WriteLenPrefixed(bw, pn);
                WriteLenPrefixed(bw, num);
            }
            bw.Write(0);
            bw.Write(meta.PartIdx);
            bw.Write(meta.SubElemIdx);
        }

        // 18-byte parts header: [1u][1u][0x0000][1u][partCount:u32]
        bw.Write(1u);
        bw.Write(1u);
        bw.Write((ushort)0);
        bw.Write(1u);
        bw.Write((uint)parts.Count);

        // Uniform 20-byte prefix verified across marta, jam, and uts3 (8B idx+1 + 12B zeros)
        foreach (var pg in parts)
        {
            bw.Write((uint)pg.Index);
            bw.Write(1u);
            bw.Write(new byte[12]);
            WriteLenPrefixed(bw, pg.BaseRef);
            WriteLenPrefixed(bw, pg.Value);
            WriteLenPrefixed(bw, pg.Subckt);
            WriteLenPrefixed(bw, pg.Package);

            string propsOut = pg.Properties;
            if (pg.UnitInits.Count > 0)
            {
                propsOut = System.Text.RegularExpressions.Regex.Replace(propsOut, @"\{INIT=[^}]+\}\n?", "");
                var sb = new StringBuilder(propsOut);
                foreach (var (unit, val) in pg.UnitInits.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                    sb.Append($"{{INIT_{unit}={val}}}\n");
                propsOut = sb.ToString();
            }

            byte[] propBytes = Encoding.Latin1.GetBytes(propsOut);
            bw.Write((uint)(4 + propBytes.Length + 1));
            bw.Write(propBytes);
            bw.Write((byte)0x00);
        }

        // 4 trailing zero bytes EOF
        bw.Write(0u);
        return ms.ToArray();
    }

    private static void WriteLenPrefixed(BinaryWriter bw, string text)
    {
        byte[] bytes = Encoding.Latin1.GetBytes(text);
        bw.Write((byte)bytes.Length);
        bw.Write(bytes);
    }

    private sealed class PartGroup
    {
        public int Index { get; }
        public string BaseRef { get; }
        public string Value { get; }
        public string Subckt { get; }
        public string Package { get; }
        public string Properties { get; }
        public int SubCount { get; set; }
        public Dictionary<string, string> UnitInits { get; } = new(StringComparer.OrdinalIgnoreCase);

        public PartGroup(int index, string baseRef, string value, string subckt, string package, string properties, int subCount)
        {
            Index = index;
            BaseRef = baseRef;
            Value = value;
            Subckt = subckt;
            Package = package;
            Properties = properties;
            SubCount = subCount;
        }
    }
}
