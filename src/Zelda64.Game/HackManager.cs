using System.Text;
using Zelda64.Rom;

namespace Zelda64.Game;

public enum HackSupport { Supported, SupportedWithWarnings, Unsupported }

/// <summary>A romhack installed for a game: its .bps in the mods folder plus what the analysis found.</summary>
public sealed class HackInfo
{
    public required string Id { get; init; }
    public required string BpsPath { get; init; }
    public required string Name { get; set; }
    public HackSupport Support { get; set; }
    public List<string> Reasons { get; } = [];
    public List<string> Notes { get; } = [];
    public string? InternalName { get; set; }
    public long TargetSize { get; set; }
    public IReadOnlyList<string> Microcodes { get; set; } = [];
    public bool Enabled { get; set; } = true;
    public string Summary => Support switch
    {
        HackSupport.Supported => "Ready to play",
        HackSupport.SupportedWithWarnings => "Playable, with warnings",
        _ => "Not supported",
    };
}

/// <summary>
/// Installs, analyses and lists romhacks. A hack is a .bps patch kept in mods/&lt;game&gt;/ ("like DLC"): it is only
/// playable while its file is there, and it is applied to the user's verified clean ROM in memory at every launch.
/// </summary>
public static class HackManager
{
    /// <summary>Everything in the game's mods folder (drop-ins included), analysed against the clean ROM.</summary>
    public static List<HackInfo> List(GameInfo game, Settings settings, byte[]? cleanRom)
    {
        var list = new List<HackInfo>();
        foreach (var path in Directory.EnumerateFiles(AppPaths.Mods(game), "*.bps").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var info = Analyze(game, path, cleanRom);
            var st = settings.HackFor(game.Id, info.Id);
            info.Enabled = st.Enabled;
            if (st.DisplayName != null) info.Name = st.DisplayName;
            list.Add(info);
        }
        return list;
    }

    public static string IdFor(string bpsPath)
    {
        var sb = new StringBuilder();
        foreach (char c in Path.GetFileNameWithoutExtension(bpsPath))
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        return sb.ToString();
    }

    /// <summary>Checks a .bps against the clean ROM without installing it.</summary>
    public static HackInfo Analyze(GameInfo game, string bpsPath, byte[]? cleanRom)
    {
        var info = new HackInfo { Id = IdFor(bpsPath), BpsPath = bpsPath, Name = Path.GetFileNameWithoutExtension(bpsPath) };
        BpsPatch patch;
        try { patch = BpsPatch.Load(bpsPath); }
        catch (BpsException e) { return Reject(info, $"The file is not a valid BPS patch ({e.Kind}): {e.Message}"); }
        catch (Exception e) { return Reject(info, $"Can't read the file: {e.Message}"); }
        if (!patch.PatchCrcValid) return Reject(info, "The patch file is damaged (its checksum does not match).");
        if (cleanRom == null) return Reject(info, $"Verify your {game.ShortName} ROM first; the hack is checked against it.");
        info.TargetSize = patch.TargetSize;
        if (patch.TargetSize > 64 * 1024 * 1024) return Reject(info, $"The patched ROM would be {patch.TargetSize / 1048576} MB; the N64 cartridge bus supports at most 64 MB here.");

        var r = PatchMatcher.Apply(cleanRom, patch);
        if (!r.Success || r.Target == null) return Reject(info, r.Error ?? "The patch does not apply to your ROM.");
        info.Notes.AddRange(r.Notes);
        byte[] target = r.Target;
        var header = RomHeader.Read(target);
        if (header == null || !r.TargetLooksLikeN64Rom) return Reject(info, "The patched file is not an N64 ROM.");
        info.InternalName = header.InternalName;
        if (!string.IsNullOrWhiteSpace(header.InternalName) && info.Name == Path.GetFileNameWithoutExtension(bpsPath))
            info.Notes.Add($"ROM title: {header.InternalName.Trim()}");

        // Graphics microcode: the renderer implements the F3DEX2 family (F3DZEX, used by both games and almost
        // every hack). F3DEX3 (newer decomp-based hacks) uses a different command set.
        try
        {
            info.Microcodes = MicrocodeScanner.Scan(target);
        }
        catch (Exception e) { info.Notes.Add($"Microcode scan failed: {e.Message}"); }
        if (info.Microcodes.Any(m => m.Contains("F3DEX3", StringComparison.OrdinalIgnoreCase)))
            return Reject(info, "Uses the F3DEX3 graphics microcode (a modern replacement made for decomp-based hacks). " +
                                "This launcher renders the original F3DZEX/F3DEX2 microcode only, so the hack would show broken or no graphics.");
        if (!info.Microcodes.Any(m => m.Contains("F3DZEX") || m.Contains("F3DEX2")))
            Warn(info, "No known graphics microcode was found in the patched ROM; it may use something this launcher can't draw.");
        if (patch.TargetSize != cleanRom.Length)
            info.Notes.Add($"ROM size changes to {patch.TargetSize / 1048576.0:0.#} MB.");
        if (header.GameCode != game.GameCode && header.GameCode.Length == 4)
            info.Notes.Add($"Game code changed to {header.GameCode}.");
        if (info.Support != HackSupport.SupportedWithWarnings) info.Support = HackSupport.Supported;
        return info;
    }

    private static HackInfo Reject(HackInfo info, string reason)
    {
        info.Support = HackSupport.Unsupported;
        info.Reasons.Add(reason);
        return info;
    }

    private static void Warn(HackInfo info, string reason)
    {
        info.Support = HackSupport.SupportedWithWarnings;
        info.Reasons.Add(reason);
    }

    /// <summary>Validates a .bps and copies it into the mods folder. Returns the analysis; nothing is installed
    /// when it is unsupported.</summary>
    public static HackInfo Install(GameInfo game, Settings settings, string sourceBps, byte[] cleanRom)
    {
        var info = Analyze(game, sourceBps, cleanRom);
        if (info.Support == HackSupport.Unsupported) return info;
        string dest = Path.Combine(AppPaths.Mods(game), Path.GetFileName(sourceBps));
        if (!Path.GetFullPath(dest).Equals(Path.GetFullPath(sourceBps), StringComparison.OrdinalIgnoreCase))
            File.Copy(sourceBps, dest, overwrite: true);
        settings.HackFor(game.Id, IdFor(dest)).Enabled = true;
        settings.Save();
        var installed = Analyze(game, dest, cleanRom);
        installed.Enabled = true;
        return installed;
    }

    public static void Remove(GameInfo game, Settings settings, HackInfo hack)
    {
        if (File.Exists(hack.BpsPath)) File.Delete(hack.BpsPath);
        if (settings.Hacks.TryGetValue(game.Id, out var d)) d.Remove(hack.Id);
        settings.Save();
    }
}
