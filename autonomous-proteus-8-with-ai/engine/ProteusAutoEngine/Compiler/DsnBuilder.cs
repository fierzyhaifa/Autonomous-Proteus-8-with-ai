using System.Buffers.Binary;
using System.Text;
using ProteusAutoEngine.Library;
using ProteusAutoEngine.Model;
using ProteusAutoEngine.Routing;

namespace ProteusAutoEngine.Compiler;

public static class DsnBuilder
{
    private static readonly byte[] ObjectDataMarker = Encoding.ASCII.GetBytes("OBJECT DATA\0");
    private static readonly byte[] IsisCircuitMarker = Encoding.ASCII.GetBytes("ISIS CIRCUIT FILE");
    private static readonly byte[] WireHeader = Convert.FromHexString(
        "001d00000000c09e00000040000001ffffff00ffffff00027f57495245000000");

    public static byte[] BuildRootDsn(
        byte[] templateDsn,
        IReadOnlyDictionary<string, LibEntry> uniqueDevs,
        IReadOnlyList<PlacedComponent> components,
        IReadOnlyList<JunctionNode> junctions,
        IReadOnlyList<WireSegment> wires,
        IReadOnlyList<TerminalStub>? terminals = null)
    {
        var (preDev, s1Header, s2Body, tailBodyOrig) = SliceTemplate(templateDsn);

        // 1. Append DEV entries (and companion [PINOUT] entries) sorted alphabetically
        var devChunk = new List<byte>();
        var appendedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in uniqueDevs.Values.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            AppendDevEntry(devChunk, entry, appendedNames);
            if (entry.CompanionPinout is not null)
                AppendDevEntry(devChunk, entry.CompanionPinout, appendedNames);
        }

        int s1Start = preDev.Length + devChunk.Count + 1 + 4; // 0x00 end-of-DEV + uint32 sheetDirOffset
        int objDataStart = s1Start + s1Header.Length;

        // 2. Index wire definitions by Id (vertex order will be normalized to match first-seen -> second-seen object!)
        var wireById = wires.ToDictionary(w => w.Id);

        // 3. Build stream items (components + junctions) with endpoint wiring table
        var streamItems = new List<StreamItem>();
        foreach (var c in components)
        {
            var epList = new List<(string WireId, int RelOff, string EpKey)>();
            var (buf, pinsRelOff) = BuildComponentBuffer(c, c.Pins.Count);
            for (int pIdx = 0; pIdx < c.Pins.Count; pIdx++)
            {
                string key = $"COMP:{c.Spec.Ref}:{pIdx}";
                var w = wires.FirstOrDefault(x => x.EndpointA == key || x.EndpointB == key);
                if (w is not null)
                    epList.Add((w.Id, pinsRelOff + pIdx * 4, key));
            }
            streamItems.Add(new StreamItem(buf, epList));
        }

        foreach (var j in junctions)
        {
            var buf = new byte[25];
            buf[0] = 0x01;
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(1, 4), j.XThou * OrthogonalRouter.UnitsPerThou);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(5, 4), j.YThou * OrthogonalRouter.UnitsPerThou);
            if (j.WireIds.Count > 4)
                throw new InvalidOperationException($"Junction J{j.Id} melebihi batas 4 slot wire ({j.WireIds.Count}).");

            string jKey = $"JUNC:{j.Id}";
            var epList = new List<(string WireId, int RelOff, string EpKey)>();
            for (int slot = 0; slot < j.WireIds.Count; slot++)
                epList.Add((j.WireIds[slot], 9 + slot * 4, jKey));

            streamItems.Add(new StreamItem(buf, epList));
        }

        if (terminals is not null)
        {
            foreach (var ter in terminals)
            {
                var (buf, wireRelOff) = BuildTerminalBuffer(ter);
                streamItems.Add(new StreamItem(buf, new List<(string, int, string)>
                {
                    (ter.WireId, wireRelOff, $"TER:{ter.Id}")
                }));
            }
        }

        // 4. Emit using Proteus 8.13 One-Pass Streaming Emission Law:
        //    - Emit each WIRE immediately after the 2nd object completing it.
        //    - CRITICAL: Proteus binds pts[0] to the 1st-seen endpoint and pts[^1] to the 2nd-seen endpoint,
        //      so reverse pts if the 1st-seen endpoint is EndpointB (prevents bowtie diagonals!).
        var firstSeenKey = new Dictionary<string, string>(StringComparer.Ordinal);
        var seenCount = new Dictionary<string, int>(StringComparer.Ordinal);
        var wireOffsets = new Dictionary<string, uint>(StringComparer.Ordinal);
        var emittedBlocks = new List<byte[]>();
        int cur = objDataStart;

        foreach (var item in streamItems)
        {
            var completed = new List<string>();
            foreach (var (wid, _, epKey) in item.Endpoints)
            {
                int nextCnt = seenCount.GetValueOrDefault(wid) + 1;
                seenCount[wid] = nextCnt;
                if (nextCnt == 1)
                    firstSeenKey[wid] = epKey;
                else if (nextCnt == 2)
                    completed.Add(wid);
            }
            emittedBlocks.Add(item.Buffer);
            cur += item.Buffer.Length;

            foreach (var wid in completed)
            {
                wireOffsets[wid] = (uint)cur;
                var seg = wireById[wid];
                bool reversePts = !string.Equals(firstSeenKey[wid], seg.EndpointA, StringComparison.Ordinal);
                byte[] wb = BuildWireRecord(seg, reversePts);
                emittedBlocks.Add(wb);
                cur += wb.Length;
            }
        }

        // Back-patch wire pointers into component & junction buffers
        foreach (var item in streamItems)
        {
            foreach (var (wid, relOff, _) in item.Endpoints)
            {
                if (!wireOffsets.TryGetValue(wid, out uint off))
                    throw new InvalidOperationException($"Wire '{wid}' tidak memiliki tepat 2 endpoint (ditemukan {seenCount.GetValueOrDefault(wid)}).");
                BinaryPrimitives.WriteUInt32LittleEndian(item.Buffer.AsSpan(relOff, 4), off);
            }
        }

        // 5. Finalize sheet 2 & directory offsets
        int s2Start = cur + 1; // after 0xFF end-of-sheet1 sentinel
        int sheetDirOff = s2Start + s2Body.Length;

        var tailBody = (byte[])tailBodyOrig.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(tailBody.AsSpan(0x0F, 4), (uint)s1Start);
        BinaryPrimitives.WriteUInt32LittleEndian(tailBody.AsSpan(0x25, 4), (uint)s2Start);

        using var ms = new MemoryStream();
        ms.Write(preDev);
        ms.Write(devChunk.ToArray());
        ms.WriteByte(0x00); // end of DEV table
        Span<byte> sdSpan = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(sdSpan, (uint)sheetDirOff);
        ms.Write(sdSpan);
        ms.Write(s1Header);
        foreach (var blk in emittedBlocks) ms.Write(blk);
        ms.WriteByte(0xFF); // end of Sheet 1
        ms.Write(s2Body);
        ms.Write(tailBody);
        return ms.ToArray();
    }

    public static byte[] BuildWireRecord(WireSegment wire, bool reverse = false)
    {
        var pts = reverse ? wire.Points.AsEnumerable().Reverse().ToList() : wire.Points;
        byte[] buf = new byte[WireHeader.Length + 2 + pts.Count * 8];
        WireHeader.CopyTo(buf, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(WireHeader.Length, 2), (ushort)pts.Count);

        int offset = WireHeader.Length + 2;
        foreach (var pt in pts)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(offset, 4), pt.X * OrthogonalRouter.UnitsPerThou);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(offset + 4, 4), pt.Y * OrthogonalRouter.UnitsPerThou);
            offset += 8;
        }
        return buf;
    }

    private static (byte[] Buffer, int WireRelOff) BuildTerminalBuffer(TerminalStub ter)
    {
        using var ms = new MemoryStream();
        int t = OrthogonalRouter.UnitsPerThou;
        byte[] nm = Encoding.Latin1.GetBytes("$TERDEFAULT");
        byte[] lb = Encoding.Latin1.GetBytes(ter.NetName);
        if (lb.Length > 255)
            throw new InvalidOperationException($"Nama net label '{ter.NetName}' melebihi 255 byte.");

        ms.WriteByte(0x10);
        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(u32, ter.XThou * t); ms.Write(u32);
        BinaryPrimitives.WriteInt32LittleEndian(u32, ter.YThou * t); ms.Write(u32);
        BinaryPrimitives.WriteUInt32LittleEndian(u32, ter.Flags); ms.Write(u32);
        ms.WriteByte((byte)nm.Length);
        ms.Write(nm);
        // Verified across Proteus 8 native samples (741, 741noise, ESP8266):
        // u32 after "$TERDEFAULT" is terminal typeId = 9 (NOT component UID) + 2B zero pad.
        BinaryPrimitives.WriteUInt32LittleEndian(u32, 9u); ms.Write(u32);
        ms.Write(new byte[2]);

        ms.WriteByte(0xFF);
        ms.WriteByte((byte)lb.Length);
        ms.Write(lb);

        Span<byte> meta = stackalloc byte[30];
        BinaryPrimitives.WriteInt32LittleEndian(meta[0..4], ter.LabelXThou * t);
        BinaryPrimitives.WriteInt32LittleEndian(meta[4..8], ter.LabelYThou * t);
        BinaryPrimitives.WriteUInt32LittleEndian(meta[8..12], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(meta[12..14], ter.Justify);
        BinaryPrimitives.WriteUInt32LittleEndian(meta[14..18], 0x34);
        BinaryPrimitives.WriteUInt32LittleEndian(meta[18..22], 0x0003E030);
        BinaryPrimitives.WriteUInt32LittleEndian(meta[22..26], 0x000319C0);
        BinaryPrimitives.WriteUInt32LittleEndian(meta[26..30], 0);
        ms.Write(meta);

        ms.WriteByte(0x01);
        ms.WriteByte(0x20);
        ms.WriteByte(0xFF);
        ms.WriteByte(0x01);

        ms.Write(Encoding.ASCII.GetBytes("Default Font\0"));
        ms.Write(Encoding.ASCII.GetBytes("TERMINAL LABEL\0"));
        ms.Write(new byte[4]);

        int wireRelOff = (int)ms.Position;
        ms.Write(new byte[4]);
        return (ms.ToArray(), wireRelOff);
    }

    private static (byte[] Buffer, int PinsRelOff) BuildComponentBuffer(PlacedComponent comp, int pinCount)
    {
        using var ms = new MemoryStream();
        int xU = comp.XThou * OrthogonalRouter.UnitsPerThou;
        int yU = comp.YThou * OrthogonalRouter.UnitsPerThou;
        int t = OrthogonalRouter.UnitsPerThou;

        string refText = comp.Spec.Ref;
        string valText = comp.Spec.Value ?? (comp.IsPrimitiveStyle ? "" : comp.Spec.LibraryPart);
        string subcktText = comp.Spec.LibraryPart;
        string propLabelText = comp.IsPrimitiveStyle ? comp.PropertiesString : "";
        byte[] propBytes = Encoding.Latin1.GetBytes(comp.PropertiesString);

        var sigPins = comp.Pins.Where(p => p.Direction != PinDirection.Power).ToList();
        int maxSigYThou = sigPins.Count > 0 ? sigPins.Max(p => p.YThou) : comp.YThou;
        int minSigYThou = sigPins.Count > 0 ? sigPins.Min(p => p.YThou) : comp.YThou;
        int idYU = (maxSigYThou + (comp.Spec.LibraryPart.StartsWith("7SEG", StringComparison.OrdinalIgnoreCase) ? 200 : 300)) * t;
        int valYU = (minSigYThou - 300) * t;
        int idXU = comp.Spec.LibraryPart == "74LS76" ? (comp.XThou - 200) * t : xU;

        // L0 (lead byte is recordTag 0x00 or 0x08)
        ms.WriteByte(comp.RecordTag);
        WriteTextLabel(ms, refText, idXU, idYU, justify: 0x0000, style: 0x32, w: 0x0005D048, h: 0x000319C0, vis: 0x01, fontIdx: 0x01, role: "COMPONENT ID");

        // L1
        WriteTextLabel(ms, valText, xU, valYU, justify: 0x0004, style: 0x35, w: 0x0003E030, h: 0x000319C0, vis: 0x01, fontIdx: 0x01, role: "COMPONENT VALUE");

        // L2
        WriteTextLabel(ms, subcktText, xU, valYU - 100 * t, justify: 0x0004, style: 0x31, w: 0x0003E030, h: 0x000319C0, vis: 0x00, fontIdx: 0x00, role: "SUBCKT NAME");

        // L3
        WriteTextLabel(ms, propLabelText, xU, valYU - 100 * t, justify: 0x0004, style: 0x30, w: 0x0003E030, h: 0x000319C0, vis: 0x01, fontIdx: 0x01, role: "PROPERTIES");

        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)propBytes.Length);
        ms.Write(u32);

        // Packaged ICs store {MODFILE=...} inline AFTER u32 propLen; primitives store it inside L3 text!
        if (!comp.IsPrimitiveStyle)
            ms.Write(propBytes);

        // Header: u16 pinCount + u8 partNameLen + partName + i32 X + i32 Y
        Span<byte> u16 = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(u16, (ushort)pinCount);
        ms.Write(u16);
        byte[] partNameBytes = Encoding.Latin1.GetBytes(comp.Spec.LibraryPart);
        ms.WriteByte((byte)partNameBytes.Length);
        ms.Write(partNameBytes);

        Span<byte> xy = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(xy[..4], xU);
        BinaryPrimitives.WriteInt32LittleEndian(xy[4..], yU);
        ms.Write(xy);

        // Proteus 8.13 component tail: 4B flags(0) + 4B uid + 4B zero + 1B typeFlag + 4B zero + pinCount * 4B wirePtr
        ms.Write(new byte[4]);
        BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)comp.Uid);
        ms.Write(u32);
        ms.Write(new byte[4]);
        ms.WriteByte(comp.TypeFlag);
        ms.Write(new byte[4]);

        int pinsRelOff = (int)ms.Position;
        ms.Write(new byte[pinCount * 4]);
        return (ms.ToArray(), pinsRelOff);
    }

    private static void WriteTextLabel(
        MemoryStream ms,
        string text,
        int xUnits,
        int yUnits,
        ushort justify,
        uint style,
        uint w,
        uint h,
        byte vis,
        byte fontIdx,
        string role)
    {
        byte[] tb = Encoding.Latin1.GetBytes(text);
        if (tb.Length > 255)
            throw new InvalidOperationException($"Teks label '{role}' melebihi 255 byte ({tb.Length}B).");

        ms.WriteByte(0xFF);
        ms.WriteByte((byte)tb.Length);
        ms.Write(tb);

        Span<byte> meta = stackalloc byte[30];
        BinaryPrimitives.WriteInt32LittleEndian(meta[0..4], xUnits);
        BinaryPrimitives.WriteInt32LittleEndian(meta[4..8], yUnits);
        BinaryPrimitives.WriteUInt32LittleEndian(meta[8..12], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(meta[12..14], justify);
        BinaryPrimitives.WriteUInt32LittleEndian(meta[14..18], style);
        BinaryPrimitives.WriteUInt32LittleEndian(meta[18..22], w);
        BinaryPrimitives.WriteUInt32LittleEndian(meta[22..26], h);
        BinaryPrimitives.WriteUInt32LittleEndian(meta[26..30], 0);
        ms.Write(meta);

        ms.WriteByte(vis);
        ms.WriteByte(0x20);
        ms.WriteByte(0xFF);
        ms.WriteByte(fontIdx);

        ms.Write(Encoding.ASCII.GetBytes("Default Font\0"));
        ms.Write(Encoding.ASCII.GetBytes(role));
        ms.WriteByte(0x00);
        ms.Write(new byte[4]);
    }

    private static void AppendDevEntry(List<byte> dest, LibEntry entry, HashSet<string> seen)
    {
        if (!seen.Add(entry.Name)) return;
        byte[] nb = Encoding.Latin1.GetBytes(entry.Name);
        dest.Add((byte)nb.Length);
        dest.AddRange(nb);
        byte[] tsAndSz = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(tsAndSz.AsSpan(0, 4), entry.Timestamp);
        BinaryPrimitives.WriteUInt32LittleEndian(tsAndSz.AsSpan(4, 4), (uint)(entry.RawPayload.Length + 4));
        dest.AddRange(tsAndSz);
        dest.AddRange(entry.RawPayload);
    }

    private static (byte[] PreDev, byte[] S1Header, byte[] S2Body, byte[] TailBody) SliceTemplate(byte[] dsn)
    {
        // Locate SYM table (first FE FF), skip to DEV table (00 FE FF), keep all $I* virtual instrument DEVs!
        int pSym = IndexOf(dsn, new byte[] { 0xFE, 0xFF }, 0);
        if (pSym < 0) throw new InvalidDataException("Template ROOT.DSN tidak memiliki tabel SYM.");
        int p = pSym + 2;
        while (dsn[p] != 0)
        {
            int l = dsn[p];
            p = p + 5 + l + (int)BinaryPrimitives.ReadUInt32LittleEndian(dsn.AsSpan(p + 5 + l, 4));
        }
        int devTableStart = p + 3; // after 00 FE FF
        p = devTableStart;
        while (dsn[p] != 0)
        {
            int l = dsn[p];
            string nm = Encoding.Latin1.GetString(dsn, p + 1, l);
            int sz = (int)BinaryPrimitives.ReadUInt32LittleEndian(dsn.AsSpan(p + 5 + l, 4));
            if (!nm.StartsWith("$I", StringComparison.Ordinal))
                break;
            p = p + 5 + l + sz;
        }
        byte[] preDev = dsn.AsSpan(0, p).ToArray();

        // Advance to end of DEV table to read original sheetDirOffset and s1Start
        while (dsn[p] != 0)
        {
            int l = dsn[p];
            int sz = (int)BinaryPrimitives.ReadUInt32LittleEndian(dsn.AsSpan(p + 5 + l, 4));
            p = p + 5 + l + sz;
        }
        int sheetDirOrig = (int)BinaryPrimitives.ReadUInt32LittleEndian(dsn.AsSpan(p + 1, 4));
        int s1Start = p + 5;
        int objMarker = IndexOf(dsn, ObjectDataMarker, s1Start);
        if (objMarker < 0) throw new InvalidDataException("Template ROOT.DSN tidak memiliki OBJECT DATA.");
        byte[] s1Header = dsn.AsSpan(s1Start, objMarker + ObjectDataMarker.Length - s1Start).ToArray();

        int s2Start = IndexOf(dsn, IsisCircuitMarker, objMarker + ObjectDataMarker.Length);
        if (s2Start < 0 || s2Start > sheetDirOrig)
            throw new InvalidDataException("Template ROOT.DSN tidak memiliki Sheet 2 / Master Sheet.");
        byte[] s2Body = dsn.AsSpan(s2Start, sheetDirOrig - s2Start).ToArray();
        byte[] tailBody = dsn.AsSpan(sheetDirOrig).ToArray();

        return (preDev, s1Header, s2Body, tailBody);
    }

    private static int IndexOf(byte[] haystack, byte[] needle, int start)
    {
        int idx = haystack.AsSpan(start).IndexOf(needle);
        return idx < 0 ? -1 : start + idx;
    }

    private sealed record StreamItem(byte[] Buffer, List<(string WireId, int RelOff, string EpKey)> Endpoints);
}
