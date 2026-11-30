using N64;

namespace Zelda64.Game;

/// <summary>The two supported games: what ROM each needs and how it saves.</summary>
public sealed record GameInfo(string Id, string Name, string ShortName, string Sha1, string GameCode, SaveType SaveType, string Executable)
{
    public static readonly GameInfo MajorasMask = new("mm", "The Legend of Zelda: Majora's Mask", "Majora's Mask",
        "d6133ace5afaa0882cf214cf88daba39e266c078", "NZSE", SaveType.Flash128K, "MajorasMask");

    public static readonly GameInfo OcarinaOfTime = new("oot", "The Legend of Zelda: Ocarina of Time", "Ocarina of Time",
        "ad69c91157f6705e8ab06c79fe08aad47bb57ba7", "CZLE", SaveType.Sram32K, "OcarinaOfTime");

    public static readonly GameInfo[] All = [OcarinaOfTime, MajorasMask];

    public static GameInfo? ById(string id) => All.FirstOrDefault(g => g.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Where the launcher and players keep their data: settings, ROM paths, mods, saves, logs.</summary>
public static class AppPaths
{
    public static string Root { get; } = ResolveRoot();

    private static string ResolveRoot()
    {
        // A portable.txt next to the programs keeps everything beside them.
        string exeDir = AppContext.BaseDirectory;
        if (File.Exists(Path.Combine(exeDir, "portable.txt"))) return Path.Combine(exeDir, "userdata");
        string baseDir = OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x ? x
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        return Path.Combine(baseDir, "Zelda64Launcher");
    }

    public static string Settings => Path.Combine(Root, "settings.json");
    public static string Logs => Dir(Path.Combine(Root, "logs"));
    public static string Mods(GameInfo g) => Dir(Path.Combine(Root, "mods", g.Id));
    public static string Saves(GameInfo g, string? hackId) => Dir(Path.Combine(Root, "saves", g.Id, hackId ?? "base"));
    public static string Captures => Dir(Path.Combine(Root, "captures"));

    private static string Dir(string p) { Directory.CreateDirectory(p); return p; }
}
