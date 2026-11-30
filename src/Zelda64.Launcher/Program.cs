using Zelda64.Launcher;
using Zelda64.Platform;

// Zelda64Launcher [--script frame:Action,...] [--capture frame:path,...] [--exit-after frames]
// (the options drive the UI for automated checks; a normal start needs none)
// --install-hack <oot|mm> <file.bps>: validate and install a hack without the UI (same code path as the menu).
if (args.Length >= 3 && args[0] == "--install-hack")
{
    Log.FilePath = Path.Combine(Zelda64.Game.AppPaths.Logs, $"install-{DateTime.Now:yyyyMMdd-HHmmss}.log");
    var game = Zelda64.Game.GameInfo.ById(args[1]) ?? throw new ArgumentException($"unknown game {args[1]}");
    var settings = Zelda64.Game.Settings.Load();
    var rom = Zelda64.Game.RomLoader.LoadVerified(game, settings);
    if (!rom.Ok) { Log.Error($"ROM: {rom.Message}"); return 3; }
    int bad = 0;
    foreach (var path in args.Skip(2))
    {
        var info = Zelda64.Game.HackManager.Install(game, settings, path, rom.BigEndianRom!);
        Log.Info($"{Path.GetFileName(path)}: {info.Support} - {info.Summary}. {string.Join(" ", info.Reasons)} {string.Join(" ", info.Notes)} " +
                 $"[microcode: {string.Join(", ", info.Microcodes)}]");
        if (info.Support == Zelda64.Game.HackSupport.Unsupported) bad++;
    }
    return bad == 0 ? 0 : 5;
}

var app = new LauncherApp();
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--script" when i + 1 < args.Length:
            foreach (var step in args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var p = step.Split(':');
                app.Script.Add((long.Parse(p[0]), Enum.Parse<UiAction>(p[1], ignoreCase: true)));
            }
            break;
        case "--capture" when i + 1 < args.Length:
            foreach (var step in args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                int colon = step.IndexOf(':');
                app.Captures.Add((long.Parse(step[..colon]), step[(colon + 1)..]));
            }
            break;
        case "--exit-after" when i + 1 < args.Length:
            app.ExitAfterFrames = long.Parse(args[++i]);
            break;
    }
}
try { return app.Run(); }
catch (Exception e) { Log.Error("Launcher crashed", e); return 1; }
