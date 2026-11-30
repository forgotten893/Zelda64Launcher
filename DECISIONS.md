# Decisions

Choices made while building Zelda64Launcher, with the reason for each. Newest last within each section.
Interview answers referred to as Q1-Q11 (round 1), R1-R6 (round 2), S1-S3 (round 3) are the owner's.

## Direction

| # | Decision | Reason |
|---|----------|--------|
| D1 | Everything written from scratch (Q11 c, R4): our own N64 machine, interpreter, RSP high-level emulation, renderer, launcher and romhack system. Outside code is limited to SDL3, Vulkan bindings (Silk.NET.Vulkan), SkiaSharp (2D drawing), System.IO.Hashing and xunit. | Owner's choice; "build it like the Golden Sun recomp" (Echoes of Weyard). Upstream N64Recomp / N64ModernRuntime / RT64 / Zelda64Recomp were researched and are used as reference only. |
| D2 | C# / .NET 10 (S1). | Owner asked for the language Claude works best in: compile-time checking, readable crash stack traces in logs (the game can't be watched), fast builds, easy unit tests, and reuse of the owner's Echoes of Weyard code (S2). |
| D3 | Interpreter only for now; a recompiler is a later milestone (M8), built only if measurements show it is needed (S3, chat). | Output FPS is renderer bound and game logic is a fixed 20 Hz. First measurement (headless, 9950X3D): both games run at ~11x real time on the interpreter (~140 MIPS), i.e. ~1.5 ms of CPU per 16.7 ms field. |
| D4 | Ocarina of Time target: NTSC-U 1.0 (Q3), SHA-1 ad69c911...; Majora's Mask: NTSC-U, SHA-1 d6133ace.... | The owner's ROMs are exactly these; they are also the versions every community recomp and most hacks target. |
| D5 | One launcher plus two game executables (Q4): Zelda64Launcher.exe, MajorasMask.exe, OcarinaOfTime.exe, all built into build\<Configuration>\ by one `dotnet build`. | Owner's choice. The launcher references both player projects so their output lands next to it (a shared OutDir raced on copies). |
| D6 | Licence GPL-3.0 (R6); Echoes of Weyard code is copied and adapted with credit (S2). | Lets us reuse the owner's GPL code and read GPL references freely. |
| D7 | The public repo is source only (Q6): no ROMs, no ROM-derived data, no patches, no binary releases. Interview.xlsx and Instructions.txt stay out of git (they hold local paths). | Spec rule; nothing ROM-derived is generated at build time anyway (no recompilation step). |

## N64 core

| # | Decision | Reason |
|---|----------|--------|
| N1 | Memories are stored big-endian byte for byte; accesses use BinaryPrimitives byte swaps. | DMA becomes a plain copy and ROM data never needs swizzling; the JIT turns the swaps into MOVBE/BSWAP. |
| N2 | High-level boot (no PIF ROM / IPL3): copy the first MB to the entry point and set the CIC-6105 register/IMEM/PIF-RAM state. | The PIF boot ROM can't be shipped; this is the documented boot state emulators use. |
| N3 | 1 cycle per instruction, COUNT at half the cycle rate; branch-to-self idle loops skip to the next event. | Simplest timing that keeps game logic on time; idle skipping keeps the interpreter from spinning the OS idle thread. |
| N4 | RSP tasks are recognised from the OSTask in DMEM and done in C#; on completion the SP gets halt + broke + SIG2 (task done), graphics tasks also raise the DP interrupt. | libultra's exception handler only treats a task as finished when SIG2 is set (found by tracing MM's scheduler with a local symbol map). |
| N5 | SI DMA addresses are 8-byte aligned, not 64. | The first version masked to 64 bytes and fed the PIF the wrong buffer. |
