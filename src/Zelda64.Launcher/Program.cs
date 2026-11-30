using Zelda64.Launcher;
using Zelda64.Platform;

// Zelda64Launcher [--script frame:Action,...] [--capture frame:path,...] [--exit-after frames]
// (the options drive the UI for automated checks; a normal start needs none)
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
