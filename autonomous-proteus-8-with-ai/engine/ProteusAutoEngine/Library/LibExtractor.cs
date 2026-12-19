using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using ProteusAutoEngine.Model;

namespace ProteusAutoEngine.Library;

public sealed record LibEntry(
    string Name,
    string LibPath,
    uint Offset,
    uint SizeField,
    uint Timestamp,
    byte[] RawPayload,
    ushort PinCount,
    ushort DevHeaderFlags,
    string Prefix,
    string Package,
    string? PinoutName,
    LibEntry? CompanionPinout,
    Dictionary<string, string> DefaultProperties,
    bool HasModfile,
    bool HasPrimitive,
    string Category,
    string SubCategory,
    string Description,
    List<LibPin> Pins
);

public sealed class LibExtractor
{
    public const int UnitsPerThou = 2540;
    private const int HeaderSize = 32;
    private const int DirEntrySize = 80;
    private static readonly byte[] PinMarker = Encoding.ASCII.GetBytes("$PIN");
    private static readonly byte[] DeviceSignature = Encoding.ASCII.GetBytes("DEVICE LIBRARY");

    private readonly string _libDir;

    public LibExtractor(string proteusRoot = @"C:\Program Files (x86)\Labcenter Electronics\Proteus 8 Professional")
    {
        _libDir = Path.Combine(proteusRoot, "DATA", "LIBRARY");
    }

    public IEnumerable<string> EnumerateNames(string libFilePath)
    {
        var data = File.ReadAllBytes(libFilePath);
        if (!IsDeviceLibrary(data)) yield break;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x18, 4));
        for (uint i = 0; i < count; i++)
        {
            int entryOff = HeaderSize + (int)i * DirEntrySize;
            if (entryOff + DirEntrySize > data.Length) break;
            yield return ReadNullTermAscii(data, entryOff, 64);
        }
    }

    public LibEntry? TryFindPart(string partName, string? preferredLib = null)
    {
        var files = preferredLib is not null
            ? new[] { Path.Combine(_libDir, preferredLib) }
            : Directory.GetFiles(_libDir, "*.LIB")
                .OrderBy(f => RankLibFile(Path.GetFileName(f)))
                .ToArray();

        foreach (var file in files)
        {
            if (!File.Exists(file)) continue;
            var data = File.ReadAllBytes(file);
            if (!IsDeviceLibrary(data)) continue;

            uint count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x18, 4));
            var dirMap = new Dictionary<string, (uint Offset, uint Ts)>(StringComparer.OrdinalIgnoreCase);

            for (uint i = 0; i < count; i++)
            {
                int entryOff = HeaderSize + (int)i * DirEntrySize;
                if (entryOff + DirEntrySize > data.Length) break;
                string name = ReadNullTermAscii(data, entryOff, 64);
                uint off = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(entryOff + 64, 4));
                uint ts = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(entryOff + 68, 4));
                if (!string.IsNullOrEmpty(name) && off >= HeaderSize && off + 4 <= data.Length)
                    dirMap[name] = (off, ts);
            }

            if (dirMap.TryGetValue(partName, out var target))
            {
                return ParseEntry(partName, file, data, target.Offset, target.Ts, dirMap, loadPinout: true);
            }
        }
        return null;
    }

    public LibEntry FindPart(string partName, string? preferredLib = null)
        => TryFindPart(partName, preferredLib)
           ?? throw new FileNotFoundException($"Komponen '{partName}' tidak ditemukan di {_libDir}.");

    private static int RankLibFile(string fileName) => fileName.ToUpperInvariant() switch
    {
        "74STD.LIB" => 0,
        "74LS.LIB" => 1,
        "ACTIVE.LIB" => 2,
        "DISPLAY.LIB" => 3,
        "DEVICE.LIB" => 4,
        "CMOS.LIB" => 5,
        _ => 10
    };

    private static bool IsDeviceLibrary(byte[] data)
        => data.Length >= HeaderSize && data.AsSpan(0, DeviceSignature.Length).SequenceEqual(DeviceSignature);

    private static LibEntry ParseEntry(
        string name,
        string libPath,
        byte[] data,
        uint offset,
        uint ts,
        Dictionary<string, (uint Offset, uint Ts)> dirMap,
        bool loadPinout)
    {
        uint sizeField = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)offset, 4));
        if (offset + sizeField > data.Length || sizeField < 8)
            throw new InvalidDataException($"Ukuran payload tidak valid untuk '{name}' di {libPath} @ 0x{offset:X}.");

        byte[] payload = data.AsSpan((int)offset + 4, (int)sizeField - 4).ToArray();
        ushort pinCount = payload.Length >= 6 ? BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(4, 2)) : (ushort)0;
        ushort devHeaderFlags = payload.Length >= 8 ? BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(6, 2)) : (ushort)0;

        string text = Encoding.Latin1.GetString(payload);
        var sections = ParseIniSections(text);

        string prefix = "U";
        string? pinoutName = null;
        if (sections.TryGetValue("DEVICE", out var devLines))
        {
            foreach (var line in devLines)
            {
                if (line.StartsWith("PREFIX=", StringComparison.OrdinalIgnoreCase))
                    prefix = line["PREFIX=".Length..].Trim();
                else if (line.StartsWith("PINOUT=", StringComparison.OrdinalIgnoreCase))
                    pinoutName = line["PINOUT=".Length..].Trim();
            }
        }

        var defaultProps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (sections.TryGetValue("COMPONENT", out var compLines))
        {
            foreach (var line in compLines)
            {
                var m = Regex.Match(line, @"^\{([^=]+)=(.*)\}$");
                if (m.Success)
                {
                    defaultProps[m.Groups[1].Value.Trim()] = m.Groups[2].Value;
                }
            }
        }

        string pkg = defaultProps.TryGetValue("PACKAGE", out var p) ? p : "";
        bool hasModfile = defaultProps.ContainsKey("MODFILE");
        bool hasPrimitive = defaultProps.ContainsKey("PRIMITIVE");

        string cat = "", subCat = "", desc = "";
        if (sections.TryGetValue("INDEX", out var idxLines))
        {
            foreach (var line in idxLines)
            {
                if (line.StartsWith("{CAT=", StringComparison.OrdinalIgnoreCase)) cat = line[5..].TrimEnd('}');
                else if (line.StartsWith("{SUBCAT=", StringComparison.OrdinalIgnoreCase)) subCat = line[8..].TrimEnd('}');
                else if (line.StartsWith("{DESC=", StringComparison.OrdinalIgnoreCase)) desc = line[6..].TrimEnd('}');
            }
        }

        var pins = ParsePins(payload);
        LibEntry? companionPinout = null;
        if (loadPinout && !string.IsNullOrEmpty(pinoutName))
        {
            string bracketName = $"[{pinoutName}]";
            if (dirMap.TryGetValue(bracketName, out var pinoutLoc))
            {
                companionPinout = ParseEntry(bracketName, libPath, data, pinoutLoc.Offset, pinoutLoc.Ts, dirMap, loadPinout: false);
            }
        }

        return new LibEntry(
            name, libPath, offset, sizeField, ts, payload,
            pinCount, devHeaderFlags, prefix, pkg, pinoutName, companionPinout,
            defaultProps, hasModfile, hasPrimitive, cat, subCat, desc, pins);
    }

    private static List<LibPin> ParsePins(byte[] payload)
    {
        var list = new List<LibPin>();
        int idx = 0;
        int search = 0;
        while (search < payload.Length)
        {
            int pos = payload.AsSpan(search).IndexOf(PinMarker);
            if (pos < 0) break;
            pos += search;
            if (pos < 16) { search = pos + 4; continue; }

            int symEnd = Array.IndexOf(payload, (byte)0, pos);
            if (symEnd < 0) break;
            int nameEnd = Array.IndexOf(payload, (byte)0, symEnd + 1);
            if (nameEnd < 0) break;
            int numEnd = Array.IndexOf(payload, (byte)0, nameEnd + 1);
            if (numEnd < 0) break;

            byte dirByte = payload[pos - 16];
            int dxUnits = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(pos - 12, 4));
            int dyUnits = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(pos - 8, 4));
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(pos - 4, 4));

            string symName = Encoding.Latin1.GetString(payload, pos, symEnd - pos);
            string pinName = Encoding.Latin1.GetString(payload, symEnd + 1, nameEnd - symEnd - 1);
            string pinNum = Encoding.Latin1.GetString(payload, nameEnd + 1, numEnd - nameEnd - 1);

            int attachX = (int)Math.Round(dxUnits / (double)UnitsPerThou);
            int attachY = (int)Math.Round(dyUnits / (double)UnitsPerThou);
            int stubLen = string.Equals(symName, "$PINSHORT", StringComparison.OrdinalIgnoreCase) ? 100 : 200;
            var (tipDx, tipDy) = ComputeStubVector(flags, stubLen);

            var dir = dirByte switch
            {
                0x01 => PinDirection.Input,
                0x02 => PinDirection.Output,
                0x07 => PinDirection.Power,
                _ => PinDirection.Other
            };

            list.Add(new LibPin(
                idx++, pinName, pinNum, attachX, attachY,
                attachX + tipDx, attachY + tipDy,
                symName, flags, stubLen, dir));

            search = numEnd + 1;
        }
        return list;
    }

    private static (int Dx, int Dy) ComputeStubVector(uint flags, int stubLen)
    {
        return flags switch
        {
            0x00000 => (-stubLen, 0),   // Left-facing
            0x10000 => (stubLen, 0),    // Right-facing (X-mirror)
            0x00384 => (0, -stubLen),   // Down-facing (90 deg)
            0x2FC7C => (0, stubLen),    // Up-facing (VCC hidden)
            0x0F574 => (0, -stubLen),   // Down-facing (GND hidden)
            _ => ComputeGeneralVector(flags, stubLen)
        };
    }

    private static (int Dx, int Dy) ComputeGeneralVector(uint flags, int stubLen)
    {
        bool mirrorX = ((flags >> 16) & 1) != 0;
        short angleTenths = unchecked((short)(flags & 0xFFFF));
        double rad = angleTenths / 10.0 * Math.PI / 180.0;
        double lx = mirrorX ? stubLen : -stubLen;
        double rx = lx * Math.Cos(rad);
        double ry = -lx * Math.Sin(rad);
        return ((int)Math.Round(rx), (int)Math.Round(ry));
    }

    private static Dictionary<string, List<string>> ParseIniSections(string text)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        int start = text.IndexOf("{*", StringComparison.Ordinal);
        if (start < 0) return map;

        int end = text.IndexOf('\0', start);
        string block = end >= 0 ? text[start..end] : text[start..];

        string? cur = null;
        foreach (var rawLine in block.Split('\n'))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            if (line.StartsWith("{*") && line.EndsWith("}"))
            {
                cur = line[2..^1].Trim();
                map[cur] = new List<string>();
            }
            else if (cur is not null)
            {
                map[cur].Add(line);
            }
        }
        return map;
    }

    private static string ReadNullTermAscii(byte[] data, int offset, int maxLen)
    {
        int end = Array.IndexOf(data, (byte)0, offset, maxLen);
        int len = end < 0 ? maxLen : end - offset;
        return Encoding.ASCII.GetString(data, offset, len);
    }
}
