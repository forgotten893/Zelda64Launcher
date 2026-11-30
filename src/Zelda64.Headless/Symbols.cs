using System.Text.RegularExpressions;

/// <summary>Function symbols for debugging (a local N64Recomp-style syms TOML; never shipped).</summary>
sealed partial class Symbols
{
    private readonly List<(uint Start, uint End, string Name)> _funcs = [];
    public readonly Dictionary<string, uint> ByName = [];

    [GeneratedRegex(@"name\s*=\s*""([^""]+)""\s*,\s*vram\s*=\s*0x([0-9A-Fa-f]+)\s*,\s*size\s*=\s*0x([0-9A-Fa-f]+)")]
    private static partial Regex Entry();

    public Symbols(string path)
    {
        foreach (Match m in Entry().Matches(File.ReadAllText(path)))
        {
            uint start = Convert.ToUInt32(m.Groups[2].Value, 16), size = Convert.ToUInt32(m.Groups[3].Value, 16);
            _funcs.Add((start, start + size, m.Groups[1].Value));
            ByName.TryAdd(m.Groups[1].Value, start);
        }
        _funcs.Sort((a, b) => a.Start.CompareTo(b.Start));
    }

    public string Name(uint address)
    {
        int lo = 0, hi = _funcs.Count - 1, best = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (_funcs[mid].Start <= address) { best = mid; lo = mid + 1; } else hi = mid - 1;
        }
        if (best >= 0 && address < _funcs[best].End) return $"{_funcs[best].Name}+0x{address - _funcs[best].Start:X}";
        return $"{address:X8}";
    }
}
