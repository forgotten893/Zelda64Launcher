# Zelda64Launcher

A desktop launcher that runs **The Legend of Zelda: Ocarina of Time** and **Majora's Mask** natively, with
built-in romhack (.bps) support, Vulkan rendering with 60 FPS interpolation, and Steam Controller support through SDL3.

Everything is written from scratch in C# / .NET 10: an N64 machine with a VR4300 interpreter, high-level RSP
(graphics, audio, JPEG), a Vulkan renderer, the launcher and the romhack system. See `DECISIONS.md` for why, and
`LICENSES.md` for the licences of the few libraries used.

**Bring your own ROMs.** Nothing from the games is in this repository or in its builds. The launcher verifies your
ROMs by hash on first run:

| Game | Version | SHA-1 |
|------|---------|-------|
| Ocarina of Time | USA 1.0 | `ad69c91157f6705e8ab06c79fe08aad47bb57ba7` |
| Majora's Mask | USA | `d6133ace5afaa0882cf214cf88daba39e266c078` |

## Build

Requires the .NET 10 SDK. One command, from a clean checkout:

```
dotnet build Zelda64Launcher.slnx -c Release
```

Programs land in `build\Release\` (`Zelda64Launcher.exe`, `MajorasMask.exe`, `OcarinaOfTime.exe`).

This project was written with AI assistance (Claude). It is not affiliated with or endorsed by Nintendo or by the
authors of any project it learned from.
