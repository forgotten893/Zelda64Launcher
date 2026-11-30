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
| N6 | Save states serialise the whole machine; the PlayState pointer is stored beside a state (".play"). | Needed to test gameplay without replaying 5 minutes of intro; also offered to players (pause menu, F5/F7). |

## Graphics

| # | Decision | Reason |
|---|----------|--------|
| G1 | Display lists are interpreted on the CPU into a draw list; vertices stay in object space with their (modelview, projection) pair; the GPU applies the matrices. | Transform-based interpolation: an in-between frame is the newest frame re-rendered with blended matrices. Lighting/texgen are computed at load time (they barely change between frames). |
| G2 | One uber shader implements the colour combiner (both cycles) with manual texture wrap/clamp/mirror and filtering; blending is fixed-function, picked from the blender bits (opaque / alpha / additive); the fog blender cycle is done in the shader. | Covers the RDP modes both games use without a shader per combiner. |
| G3 | Every N64 colour image gets a persistent GPU render target scaled by an integer factor (auto: window height / 240); the presented image is the framebuffer the newest frame drew into. | Rendering is decoupled from VI timing; the VI origin lags a frame behind and pointed at stale buffers (file select came out black). |
| G4 | Filled rectangles only use the fill colour in fill mode; in 1/2-cycle mode they go through combiner and blender. | OoT's file-select fade is a 1-cycle rectangle with prim alpha 0. |
| G5 | 32-bit textures use TMEM's split banks (RG low, BA high), addressed per bank with the tile's line stride. | The first version halved the addresses and garbled the title logo. |
| G6 | OoT's JPEG task (pre-rendered rooms) is done in C# (dequantise, IDCT, YCbCr to RGBA5551); S2DEX BG_COPY / BG_1CYC are drawn from RDRAM. Microcode switches (G_LOAD_UCODE) are tracked; other S2DEX object commands are skipped for now. | Link's house and other interiors are a JPEG background plus invisible depth geometry. |
| G7 | Interpolation matching: explicit game tags when present, otherwise the RDRAM address of the first vertex batch drawn with a matrix plus its occurrence index; models whose occurrence count changes between frames (effects spawning) are not interpolated; translations jumping more than 600 units snap; a big change of the main projection counts as a camera cut. Unmatched geometry still follows the interpolated camera. | Works without game patches for most geometry and degrades gracefully for new actors/effects in romhacks. Game-specific tags are added on top. |

| G8 | Camera interpolation blends the view (rotation slerp, position lerp) and the perspective separately when the game loads them as two matrices; camera cuts = eye moved > 300 units or view turned > ~35° in one game frame. | Blending the combined matrix sheared near geometry during fast camera moves. |
| G9 | Fog is computed per pixel from interpolated clip z/w instead of per vertex. | Vertices behind the camera forced full fog across ground triangles near the camera (OoT intro looked washed out). |
| G10 | Scrolling textures: each textured 3D draw is paired with its counterpart in the previous frame (model key + combiner + order) and the tile origin is blended, wrapping at the mask period; jumps over 32 texels snap. | Water/lava/cloud scrolls otherwise step at 20 FPS. |
| G11 | 60 FPS output is exact (measured 60.0); with V-Sync on at the display's own refresh rate the frame pacer doesn't sleep, V-Sync paces. At the 120 FPS setting the owner's PC shows ~113-115: their NVIDIA driver caps frames at 116 for G-Sync (owner confirmed), so that is the expected ceiling there. | Measured; 120 is an optional higher target. |

| G12 | Orthographic projections (HUD) clamp screen Z instead of clipping it. | The RSP clamps Z; OoT's beating heart sits at z = -1.4 in its ortho projection and was clipped (2 of 3 hearts showed). |
| G13 | Not emulated yet: S2DEX object sprites, and the CPU reading rendered pixels (see G14). | Measured: 0 S2DEX object commands across MM boot, gameplay and all four pause pages (the fps log line counts skipped ones per opcode); effects that depend on them may look different. |
| G14 | Framebuffer reads by the RDP stay on the GPU: any image drawn into as colour (including the z-buffer's memory) is remembered; a texture load or S2DEX background whose source lies inside one samples a snapshot of that render target, taken at the point in the draw order where it is read and sampled at full upscaled resolution. Graphics tasks replaced by a newer one before they were shown are still rendered offscreen, in order. Copying pixels back into RDRAM exists but is off (`ZELDA64_FB_WRITEBACK=1`). | MM saves its pause background by drawing the scene into the z-buffer area with BG_COPY in a task that is never presented (it was black); OoT's pause screen does the same. Staying on the GPU keeps the upscaled resolution and costs no stall (59.9 FPS measured through the pause transition); the write-back stalls once per game frame and nothing tested needs it. |

| G15 | Pause-screen capture (MM and OoT): the frame that copies the framebuffer into z-buffer memory is drawn as soon as it arrives and that copy is written back to RDRAM (the game filters it on the CPU next); the frame is drawn only once and not shown, the previous image stays on screen while the game is busy (it skips the buffer swap). Texture loads are tracked per TMEM address, because games load through tile 7 and draw with another tile. | OoT showed a flat brown screen for ~1 s (its coverage pass, which the real console never displays); MM's background was missing while its slow filter ran, then "settled" (owner report: flicker). |
| G16 | Primitive depth is a 15-bit value (0xFFFF = farthest) and screen-space rectangles are never clipped by depth. | MM draws its pause background in 4-line strips at prim depth 0xFFFF; read as 2.0 they were clipped by the GPU and stale pixels showed through. |
| G17 | Widescreen (off by default, menu + launcher): framebuffer-sized render targets get side padding to match the window's aspect (up to 32:9); 3D extends into it (clip test widened), scissors and full-width clears/fades/framebuffer copies are stretched over it, 2D/HUD stays in the centre 4:3. Full-screen pictures (pre-rendered rooms, title art) stay 4:3 with black sides. | Owner plays on a 16:9 4K display. Actors: the games' Actor_CullingVolumeTest (OoT 0x800249DC, MM 0x800BA2FC) is handed a copy of the projected position with x divided by the widescreen factor, so actors are culled against the wider view (copy in free stack space; game data untouched). Verified mechanically (the test runs ~2900 times in 260 MM fields; extra actors drawn); no saved test scene has actors at the side edges to show it visually. `ZELDA64_NO_WIDE_CULL=1` turns it off for comparison. |
| G18 | Framebuffers are identified by address **and width** (plus the rows actually drawn); a texture load only counts as a framebuffer read when its image width matches. | OoT draws Link for the equipment screen into the main framebuffer's memory as a 64x112 image, then copies it out; keyed by address alone, the copy sampled the 320-wide frame and showed its top-left corner (owner report). |

| G19 | Scrolling-texture blending only pairs a draw with the same texture (same TMEM content hash) in the previous frame. | Room pieces share a matrix and combiner, so they are paired by draw order; when the game culls a different set while the camera turns, a piece was paired with another piece's tile origin and its texture slid for one in-between frame (OoT Link's house in the C-Up camera: owner report "background flickers"). |
| G20 | Camera blending interpolates the camera itself (inverse view: eye position + orientation), and display-list culling (G_CULLDL) gets a 1.5x margin while interpolation is on. | In-between frames look partly toward where the camera was; pieces culled against the real camera left a hole at the screen edge (the room's backdrop showed as a green column for one frame). Found by skipping draw calls one range at a time (`ZELDA64_SKIP_CALLS`). |
| G21 | Alpha-as-coverage (ALPHA_CVG_SEL) only drops a pixel when its coverage, alpha x 8 in 3 bits, is zero (alpha < 1/8); partially covered pixels are drawn. | The 50% cut-off punched holes through MM's scenery and models (tree stumps, log walls and trees in the Lost Woods showed the background through patches; owner report "models are kind of see-through"); 16-21% of the pixels of those frames changed. OoT frames are unchanged apart from a few pixels. |
## Audio

| # | Decision | Reason |
|---|----------|--------|
| A1 | Audio: the NEAD alist (ADPCM, resample, envelope mixer, mix, interleave, filter, S8 decode) is done in C# with its own DMEM; resampling uses Catmull-Rom instead of the microcode's coefficient table; the reverb filter is a plain 8-tap FIR. AI buffers go to an SDL audio stream (it resamples 32 kHz to the device). | Measured: OoT title music produces signal (peaks ~23k), 32006 Hz, no underruns. Exactness vs. hardware not verified by ear. |

## Launcher and romhacks

| # | Decision | Reason |
|---|----------|--------|
| L1 | Launcher and pause menu are drawn with SkiaSharp into a layer composited on the Vulkan swapchain; everything is reachable with D-pad/stick + A/B/X/Y (keyboard optional). | Controller-only use was a requirement; same stack as Echoes of Weyard. |
| L2 | A romhack is a .bps in mods/&lt;game&gt;/ (R3): "Add .bps" validates and copies it, drop-ins are picked up by a folder rescan, the patch is applied to the verified clean ROM in memory at every launch, a hack whose file is gone cannot be launched. Saves live in saves/&lt;game&gt;/&lt;hack&gt;/. | Owner's "like DLC" model; patched ROMs never touch the disk. |
| L3 | Hack validation: patch CRC, source CRC against all byte orders of the clean ROM (naming the expected version when it differs), target size, microcode scan (F3DEX3 rejected with an explanation, unknown microcode warned). | Clear rejections instead of crashes. Because the whole game runs on the interpreter, hacks that rebuild the game from source are not rejected for that reason. |
| L4 | While a game runs, the launcher closes its SDL gamepads and waits. | Lets the game own the Steam Controller (lizard mode off, sensors on). |
| L5 | Hacks are not classified as "data only" vs "code changing" at all: every hack runs through the same interpreter, so changed or new code just runs. Rejections are only for things that genuinely can't work (wrong base ROM version, damaged patch, F3DEX3 microcode, > 64 MB). | Result of S3 (interpreter only). Measured: all 26 of the owner's installable patches boot to their menus; OoT Redux and Pumkin Tower (64 MB total conversion) reach gameplay with Link moving. Total conversions rebuilt from the decomp (Missing Link, Sealed Palace, Ultimate Trial, Spaceworld 97, Don't Leave Us) boot too. |
| L6 | Game hooks (gameplay detection, first-person flag, interpolation tags) use fixed addresses of the retail code; in hacks that rebuilt the game they simply don't fire. | Graceful: the hack still runs; gyro aim and gameplay logging need the retail layout. |

## Testing

| # | Decision | Reason |
|---|----------|--------|
| T1 | Verification is done from logs and captured frames: scripted controller input (`--press`), fast-forward (`--benchmark`), save states at checkpoints, full captures, contact sheets (thumbnail every N frames), frame dumps of the draw list, a heartbeat line every 10 s. | The game can't be watched or played by the builder; every claim in the report comes from one of these. |
| T2 | Real-ROM unit tests read their data folders from ZELDA64_TEST_* environment variables. | No local paths (or names) in a public repository. |
| T3 | Test scenes are reached with a developer warp (`--warp`, OoT): it writes PlayState.transitionTrigger (0x11E15) and nextEntranceIndex (0x11E1A) once the player has control, exactly like a loading zone. Offsets confirmed by reading the field first (it held the current entrance). | Scripting walks through rooms blind was slow and unreliable; the warp reaches any scene in seconds and plays its normal entrance (cutscenes included). |