using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zelda64.Game;

public enum FrameRateMode { Fps60, Fps120, MatchDisplay, Original }

/// <summary>A ROM the launcher verified (path plus what it looked like when the hash matched).</summary>
public sealed class VerifiedRom
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public DateTime LastWriteUtc { get; set; }
    public string Sha1 { get; set; } = "";
}

/// <summary>Per-hack state the launcher keeps (the .bps file in the mods folder is the source of truth).</summary>
public sealed class HackState
{
    public bool Enabled { get; set; } = true;
    public string? DisplayName { get; set; }
}

/// <summary>Settings shared by the launcher and both players (settings.json in the data folder).</summary>
public sealed class Settings
{
    public Dictionary<string, VerifiedRom> Roms { get; set; } = [];
    public Dictionary<string, Dictionary<string, HackState>> Hacks { get; set; } = [];

    public bool VSync { get; set; } = true;
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public FrameRateMode FrameRate { get; set; } = FrameRateMode.Fps60;
    public bool Interpolation { get; set; } = true;
    /// <summary>Extend the 3D view to the window's aspect ratio (HUD stays 4:3 in the centre).</summary>
    public bool Widescreen { get; set; }
    /// <summary>Widescreen: HUD at the screen edges (true) or in the centre 4:3 area (false).</summary>
    public bool HudAtEdges { get; set; } = true;
    public int ResolutionScale { get; set; }
    public bool Fullscreen { get; set; }
    public bool Rumble { get; set; } = true;
    public bool GyroAim { get; set; } = true;
    public float GyroSensitivity { get; set; } = 1.0f;
    public bool InvertGyroY { get; set; }

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static Settings Load()
    {
        try
        {
            if (File.Exists(AppPaths.Settings))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(AppPaths.Settings), Options) ?? new Settings();
        }
        catch (Exception e)
        {
            Zelda64.Platform.Log.Warn($"settings.json unreadable ({e.Message}); using defaults");
        }
        return new Settings();
    }

    public void Save()
    {
        // Launcher and players may save at the same moment: unique temp file, retried replace, never fatal.
        Directory.CreateDirectory(AppPaths.Root);
        string tmp = $"{AppPaths.Settings}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Options));
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(tmp, AppPaths.Settings, overwrite: true); return; }
                catch (IOException) when (attempt < 20) { Thread.Sleep(25); }
            }
        }
        catch (Exception e)
        {
            Zelda64.Platform.Log.Warn($"settings.json not saved: {e.Message}");
            try { File.Delete(tmp); } catch { }
        }
    }

    public HackState HackFor(string gameId, string hackId)
    {
        if (!Hacks.TryGetValue(gameId, out var d)) Hacks[gameId] = d = [];
        if (!d.TryGetValue(hackId, out var h)) d[hackId] = h = new HackState();
        return h;
    }
}
