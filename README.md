# Zelda64Launcher

A desktop launcher that runs **The Legend of Zelda: Ocarina of Time** and **Majora's Mask** natively, with
built-in romhack (.bps) support, Vulkan rendering with 60 FPS (or higher) frame interpolation, and Steam
Controller support through SDL3 (no Steam needed).

Everything is written from scratch in C# / .NET 10: an N64 machine with a VR4300 interpreter, high-level RSP
(graphics, audio, OoT's JPEG backgrounds), a Vulkan renderer, the launcher and the romhack system. See
`DECISIONS.md` for why, and `LICENSES.md` for the licences of the few libraries used.

**Bring your own ROMs.** Nothing from the games is in this repository or in its builds. The launcher verifies
your ROMs by SHA-1 the first time you select them (any of .z64 / .n64 / .v64):

| Game | Version | SHA-1 |
|------|---------|-------|
| Ocarina of Time | USA 1.0 | `ad69c91157f6705e8ab06c79fe08aad47bb57ba7` |
| Majora's Mask | USA | `d6133ace5afaa0882cf214cf88daba39e266c078` |

## Build

Requires the .NET 10 SDK (Windows x64 or Linux x64). One command, from a clean checkout:

```
dotnet build Zelda64Launcher.slnx -c Release
```

Programs land in `build\Release\`: start `Zelda64Launcher.exe`. `MajorasMask.exe` and `OcarinaOfTime.exe` are the
game players the launcher starts. Linux needs the system SDL3 (3.4.18 or newer) and a Vulkan driver.

## Using it

- **Game select**: pick a game, select your ROM once (a controller-friendly file browser), then *Play*.
- **Romhacks**: each game has a Romhacks page. *Add .bps* checks the patch against your clean ROM and copies it to
  the game's mods folder (`%LOCALAPPDATA%\Zelda64Launcher\mods\<game>\`); you can also drop .bps files there.
  A hack is applied in memory at every launch, keeps its own saves, and can be enabled, disabled or removed.
  Hacks that can't work are listed with the reason (wrong base ROM version, unsupported graphics microcode, …).
- **Settings** (launcher and in-game menu): V-Sync on/off, frame rate (60, 120, match display, original 20),
  frame interpolation, resolution, fullscreen, rumble, gyro aiming.

### Controls (defaults)

| N64 | Controller | Keyboard |
|-----|------------|----------|
| Stick | Left stick | Arrows / WASD |
| A / B | South (A) / West (X) | X / C |
| C buttons | Right stick, North = C-left, East = C-down, right shoulder = C-right | I J K L |
| Z / R / L | Left trigger / right trigger / left shoulder | Z / E / Q |
| Start | Start | Enter |
| Steam Controller back buttons | L4 = C-up, R4 = C-down, L5 = L, R5 = R | |
| Menu | Back / View | Esc or F1 |

Gyro aiming is active while Link aims in first person. F5 / F7 quick save / load a state, F11 fullscreen,
F12 screenshot.

## Testing switches (for development)

The players accept `--capture`, `--capture-every`, `--sheet-every`, `--press field:Buttons[:fields][:x,y]`,
`--benchmark`, `--load-state`, `--save-state-at`, `--state-on-control` and `--exit-after` so behaviour can be checked
from logs and captured frames; the launcher accepts `--install-hack <oot|mm> <file.bps>...` and a UI `--script`.
Logs are in `%LOCALAPPDATA%\Zelda64Launcher\logs`. `--widescreen` turns widescreen on for that run (not saved) in a 16:9 window. `--interpolation on|off` overrides frame interpolation for that run. `--warp <hex entrance>` (OoT) starts a scene transition to that entrance once the player has control, e.g. `--warp 00EE` for Kokiri Forest. Bisecting switches: `ZELDA64_INTERP_DEBUG=nomodel,nocamera,nofollow,noscroll` turns parts of the interpolation off, `ZELDA64_SKIP_CALLS=first-last` skips draw calls. Debug switches:
`ZELDA64_DUMP_TARGET=addr[,addr]` saves those framebuffers' GPU images beside each capture; `ZELDA64_DUMP_TASKS=first-last` writes the draw
lists of those graphics tasks next to the captures; `ZELDA64_FB_WRITEBACK=1` copies rendered framebuffers back into
emulated RAM each game frame (experimental, costs a GPU sync).

Unit tests: `dotnet test tests\Zelda64.Rom.Tests`. Tests against real ROMs/patches run when these point at your own
files (they skip otherwise): `ZELDA64_TEST_BASE` (clean USA ROMs), `ZELDA64_TEST_PATCHES` (.bps files),
`ZELDA64_TEST_PREPATCHED` (already-patched ROMs), `ZELDA64_TEST_OTHER` (other dumps).

This project was written with AI assistance (Claude). It is not affiliated with or endorsed by Nintendo or by the
authors of any project it learned from.
