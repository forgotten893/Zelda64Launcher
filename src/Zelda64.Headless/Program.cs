using System.Diagnostics;
using N64;

// Headless runner: boots a ROM without a window and reports what the machine did. Used to verify boot progress,
// RSP task traffic and speed from logs.
//   Zelda64.Headless <rom.z64> [--fields N]

if (args.Length == 0) { Console.WriteLine("usage: Zelda64.Headless <rom.z64> [--fields N]"); return 1; }
string romPath = args[0];
int fields = 600;
for (int i = 1; i < args.Length; i++)
    if (args[i] == "--fields" && i + 1 < args.Length) fields = int.Parse(args[++i]);

byte[] rom = File.ReadAllBytes(romPath);
string code = System.Text.Encoding.ASCII.GetString(rom, 0x3B, 4);
var saveType = code == "NZSE" ? SaveType.Flash128K : SaveType.Sram32K;
var machine = new Machine(new Cartridge(rom, saveType));
if (args.Contains("--trace")) machine.Trace = s => Console.WriteLine($"  [{machine.Cycles}] {s}");
machine.BootHle();
var gfx = new N64.Video.GfxHle();
machine.Rsp = gfx;
long frames = 0, verts = 0, calls = 0;
gfx.FrameRecorded += f => { frames++; verts += f.Vertices.Count; calls += f.Calls.Count;
    if (args.Contains("--frames")) Console.WriteLine($"  gfx {f.TaskNumber} field {f.Field}: {f.Vertices.Count} verts {f.Calls.Count} calls {f.Matrices.Count} mtx {f.Textures.Count} tex targets [{string.Join(",", f.Targets.Select(t => $"{t.Address:X6}:{t.Width}x{t.Height}"))}]"); };

// --syms <toml> --watch f1,f2: log every call to the named functions (debugging aid).
Symbols? syms = null;
for (int i = 1; i < args.Length; i++)
{
    if (args[i] == "--syms" && i + 1 < args.Length) syms = new Symbols(args[++i]);
    else if (args[i] == "--watch" && i + 1 < args.Length && syms != null)
    {
        var watched = new Dictionary<uint, string>();
        foreach (var name in args[++i].Split(','))
            if (syms.ByName.TryGetValue(name, out uint a)) watched[a] = name; else Console.WriteLine($"no symbol {name}");
        machine.Cpu.HookAddresses = [.. watched.Keys];
        var s = syms;
        machine.Cpu.FunctionHook = (cpu, pc) =>
        {
            Console.WriteLine($"  field {machine.Fields} call {watched[pc]}(a0={cpu.Gpr[4]:X8} a1={cpu.Gpr[5]:X8} a2={cpu.Gpr[6]:X8}) from {s.Name((uint)cpu.Gpr[31] - 8)}");
            return false;
        };
    }
}

var sw = Stopwatch.StartNew();
long lastReport = 0;
for (int f = 0; f < fields; f++)
{
    machine.RunField();
    if (sw.ElapsedMilliseconds - lastReport > 1000 || f == fields - 1)
    {
        lastReport = sw.ElapsedMilliseconds;
        var cpu = machine.Cpu;
        string tasks = string.Join(" ", machine.TaskCounts.OrderBy(k => k.Key).Select(k => $"t{k.Key}:{k.Value}"));
        Console.WriteLine($"field {machine.Fields,5}  pc {cpu.Pc:X8}  instr {cpu.Instructions / 1e6,8:F1}M  " +
                          $"idle {machine.IdleCyclesSkipped / 1e6,8:F1}M  tasks [{tasks}]  vi origin {machine.ViOrigin:X6} " +
                          $"fmt {machine.ViFormat} w {machine.ViWidth}  pif {machine.PifCommandsProcessed}  " +
                          $"mi [{string.Join(",", machine.MiRaised)}] intr {machine.MiIntr:X} mask {machine.MiMask:X} sr {cpu.Cop0[12]:X8} cause {cpu.Cop0[13]:X8}  " +
                          $"exc [{string.Join(",", cpu.ExceptionCounts.Select((c, i) => (c, i)).Where(x => x.c > 0).Select(x => $"{x.i}:{x.c}"))}]");
    }
}
double secs = sw.Elapsed.TotalSeconds;
Console.WriteLine($"gfx frames {frames}, avg {verts / Math.Max(1, frames)} verts {calls / Math.Max(1, frames)} calls; microcode: {string.Join(" | ", gfx.MicrocodeNames.Values.Distinct())}; unsupported tasks {gfx.UnsupportedTasks}");
Console.WriteLine($"{fields} fields in {secs:F2} s = {fields / secs:F1} fields/s ({fields / secs / 60:F2}x real time), " +
                  $"{machine.Cpu.Instructions / secs / 1e6:F1} MIPS");
return 0;
