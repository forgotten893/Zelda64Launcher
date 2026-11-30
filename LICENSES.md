# Licences

Zelda64Launcher is licensed under the **GNU General Public License v3.0** (see `LICENSE`). This file lists what
the project uses or learned from, and what each licence requires of us.

## Code and binaries included in builds

| Component | Licence | What it requires of us |
|-----------|---------|------------------------|
| Echoes of Weyard / Golden Sun Native (owner's own projects): SDL3 bindings, Vulkan presenter, frame pacing, menu and tooling patterns, adapted | GPL-3.0 (owner's permission, S2) | Keep the credit header on adapted files; distributed under GPL-3.0 with this project. |
| SDL 3.4.20 (`SDL3.dll`, Windows x64 runtime from the official release) | zlib | Don't misrepresent the origin; keep the licence text with the DLL (`SDL3-LICENSE.txt`). |
| Silk.NET.Vulkan / Silk.NET.Core (NuGet) | MIT | Keep the copyright and licence notice (shipped inside the NuGet packages' licence metadata). |
| SkiaSharp (NuGet) and its native Skia library | MIT (SkiaSharp), BSD-3-Clause (Skia) | Keep copyright and licence notices. |
| System.IO.Hashing (NuGet) | MIT | Keep copyright and licence notice. |
| Kenney Input Prompts (button glyphs, if bundled) | CC0 1.0 | Nothing required; credited anyway. |

Test-only: xunit.v3 (Apache-2.0), Microsoft.NET.Test.Sdk (MIT).

## Projects researched and used as reference only (no code copied)

| Project | Licence | What it would require if code were copied |
|---------|---------|------------------------------------------|
| N64Recomp (github.com/N64Recomp/N64Recomp) | MIT | Copyright and licence notice. |
| N64ModernRuntime | GPL-3.0 | GPL-3.0 for the combined work, source with binaries, notices kept. Compatible with our licence. |
| RT64 (github.com/rt64/rt64) | MIT | Copyright and licence notice. |
| Zelda64Recomp | GPL-3.0 | Same as N64ModernRuntime. Its README bans AI-assisted *contributions* to that repo; we contribute nothing upstream. |
| JonB-Dev/oot-recompiled | GPL-3.0 | Same as above. |
| VPW64/VPW2 recomps, Banjo romhack converters (jessetbh, Mr-Wiseguy, JeodC) | GPL-3.0 / MIT | Studied for the romhack approach only. |
| zeldaret/oot, zeldaret/mm decompilations | no licence file | Not copied. Symbol maps derived from them are used locally for debugging only and are never committed. |

## Game data

No ROM, ROM-derived file, asset, patch or save is in this repository or in any build. The user supplies their own
ROMs; romhack patches are supplied by the user and stay on their machine.
