using System.Text;

namespace Zelda64.Rom;

/// <summary>A graphics microcode identified in a ROM.</summary>
/// <param name="Family">Short name, e.g. "F3DZEX", "S2DEX", "F3DEX3".</param>
/// <param name="Id">The full ID string, or for incomplete matches the readable fragment around the name.</param>
/// <param name="Complete">False when only a fragment was visible because the containing file is compressed with
/// a scheme we cannot decompress (e.g. the LZO used by the Spaceworld '97 hack).</param>
public sealed record MicrocodeInfo(string Family, string Id, bool Complete)
{
    public override string ToString() => Complete ? Id : $"{Family} (partial: \"{Id}\")";
}

/// <summary>
/// Finds the RSP graphics microcode(s) a ROM ships, by their embedded ID strings. The players need this to know
/// whether a hack still uses the retail F3DZEX or something like HackerOoT's F3DEX3 with different display-list semantics.
/// </summary>
/// <remarks>
/// Known strings (retail strings have two spaces after "NoN"; see the CloudModding OoT/MM microcode wiki pages):
///   OoT N64:  "RSP Gfx ucode F3DZEX.NoN  fifo 2.06H Yoshitaka Yasumoto 1998 Nintendo."
///   MM:       "RSP Gfx ucode F3DZEX.NoN  fifo 2.08I Yoshitaka Yasumoto/Kawasedo 1999." (+ S2DEX 2.08)
///   F3DEX3:   "F3DEX3_BrZ_B by Sauraen &amp; Yoshitaka Yasumoto/Nintendo" (HackerN64/F3DEX3 Makefile, ID_STR is
///             "F3DEX3$(NAME_FINAL)$(VERSION) by Sauraen &amp; Yoshitaka Yasumoto/Nintendo"), terminated by 0x0A.
/// The ID string sits in the microcode's data section, which in retail ROMs lives inside the Yaz0-compressed
/// "code" file, so every compressed DMA file is decompressed and scanned too (about 60-80 ms for a whole ROM).
/// </remarks>
public static class MicrocodeScanner
{
    private static readonly byte[] RspMarker = "RSP Gfx ucode "u8.ToArray();
    private static readonly byte[] F3dex3Marker = "F3DEX3"u8.ToArray();

    /// <summary>Names looked for in raw bytes when no complete ID string is readable.</summary>
    private static readonly string[] FragmentFamilies = ["F3DEX3", "F3DZEX", "F3DEX2", "F3DLX", "L3DEX", "S2DEX"];

    /// <summary>Returns the distinct microcode ID strings found, in the order found.</summary>
    public static IReadOnlyList<string> Scan(byte[] bigEndianRom) =>
        ScanDetailed(bigEndianRom).Select(m => m.ToString()).ToList();

    /// <summary>Scans the raw ROM and the decompressed contents of every Yaz0-compressed DMA file.</summary>
    /// <param name="bigEndianRom">ROM image in big-endian order.</param>
    /// <param name="maxFiles">Limit on how many leading DMA entries to decompress.</param>
    public static IReadOnlyList<MicrocodeInfo> ScanDetailed(byte[] bigEndianRom, int maxFiles = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(bigEndianRom);
        var found = new List<MicrocodeInfo>();

        // Uncompressed areas (and fully uncompressed hacks) are covered by one vectorised pass.
        ScanBuffer(bigEndianRom, found);

        DmaTable? table = DmaTable.Find(bigEndianRom);
        if (table is not null)
        {
            foreach (var entry in table.Entries.Take(maxFiles))
            {
                if (!entry.IsCompressed)
                    continue;
                byte[] file;
                try
                {
                    file = DmaTable.ReadFile(bigEndianRom, entry);
                }
                catch (InvalidDataException)
                {
                    continue; // unsupported compression or a stale entry; nothing to report from it
                }
                ScanBuffer(file, found);
            }
        }

        if (found.Count == 0)
            ScanFragments(bigEndianRom, found);
        return found;
    }

    /// <summary>Scans one buffer for complete microcode ID strings, appending new ones to <paramref name="found"/>.</summary>
    public static void ScanBuffer(ReadOnlySpan<byte> data, List<MicrocodeInfo> found)
    {
        foreach (int start in Occurrences(data, RspMarker))
        {
            string id = ReadPrintable(data[start..]);
            // Inside compressed data the marker can appear with the rest of the string chopped up by
            // control bytes; require a family name plus some version text before trusting it.
            if (id.Length < RspMarker.Length + 10)
                continue;
            string rest = id[RspMarker.Length..];
            int cut = rest.IndexOfAny(['.', ' ']);
            Add(found, new MicrocodeInfo(cut > 0 ? rest[..cut] : rest, id, true));
        }

        foreach (int start in Occurrences(data, F3dex3Marker))
        {
            // Skip a hit inside an "RSP Gfx ucode F3DEX3..." string, which the first pass already reported.
            if (start >= RspMarker.Length && data[(start - RspMarker.Length)..start].SequenceEqual(RspMarker))
                continue;
            string id = ReadPrintable(data[start..]);
            // F3DEX3 IDs are "F3DEX3_<options>_<version> by ..."; the separator rules out stray matches.
            if (id.Length >= 10 && id[6] is '_' or ' ' && id.Contains(" by ", StringComparison.Ordinal))
                Add(found, new MicrocodeInfo("F3DEX3", id, true));
        }
    }

    /// <summary>Last resort: report readable fragments naming a microcode family (e.g. in LZO-compressed files).</summary>
    private static void ScanFragments(ReadOnlySpan<byte> data, List<MicrocodeInfo> found)
    {
        foreach (string family in FragmentFamilies)
        {
            byte[] token = Encoding.ASCII.GetBytes(family);
            foreach (int pos in Occurrences(data, token))
            {
                int a = pos;
                while (a > 0 && pos - a < 32 && IsPrintable(data[a - 1])) a--;
                string fragment = ReadPrintable(data[a..]);
                // A fragment naming a longer family (F3DEX3 vs F3DEX2...) is attributed to the first family listed.
                if (found.Any(f => f.Id == fragment))
                    continue;
                found.Add(new MicrocodeInfo(family, fragment, false));
            }
        }
    }

    private static List<int> Occurrences(ReadOnlySpan<byte> data, ReadOnlySpan<byte> marker)
    {
        var hits = new List<int>();
        int pos = 0;
        while (pos < data.Length)
        {
            int hit = data[pos..].IndexOf(marker);
            if (hit < 0)
                break;
            hits.Add(pos + hit);
            pos += hit + marker.Length;
        }
        return hits;
    }

    private static void Add(List<MicrocodeInfo> found, MicrocodeInfo info)
    {
        if (!found.Any(f => f.Id == info.Id))
            found.Add(info);
    }

    private static bool IsPrintable(byte b) => b is >= 0x20 and < 0x7F;

    // ID strings are printable ASCII terminated by NUL or newline; cap the length in case of garbage.
    private static string ReadPrintable(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder();
        foreach (byte b in data)
        {
            if (!IsPrintable(b) || sb.Length >= 96)
                break;
            sb.Append((char)b);
        }
        return sb.ToString().TrimEnd();
    }
}
