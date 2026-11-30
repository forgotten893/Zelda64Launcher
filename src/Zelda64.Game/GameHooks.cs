using System.Buffers.Binary;
using N64;
using Zelda64.Platform;

namespace Zelda64.Game;

/// <summary>
/// Game-specific knowledge: addresses of functions in each game's static code (NTSC-U 1.0 OoT, NTSC-U MM), taken
/// from the decompilation projects' symbol maps during development (the maps themselves are not part of this
/// repo). Used to log progress (entering gameplay) and, later, for interpolation tags, camera cuts and aiming.
/// </summary>
public sealed class GameHooks
{
    private readonly GameInfo _game;
    private readonly Machine _m;
    private readonly Dictionary<uint, Action<Vr4300>> _handlers = [];

    /// <summary>True once the game has entered its gameplay state (Play_Init ran).</summary>
    public bool InGameplay { get; private set; }
    public long GameplayStartedField { get; private set; } = -1;
    public int PlayInits { get; private set; }

    public uint PlayInit => _game.Id == "oot" ? 0x8009A750u : 0x8016A2C8u;
    // gSaveContext (OoT 0x8011A5D0, MM 0x801EF670): save.entrance at +0, gameMode at +0x135C (OoT) / +0x3CA8 (MM).
    private uint SaveContext => _game.Id == "oot" ? 0x8011A5D0u : 0x801EF670u;
    private uint GameModeAddr => SaveContext + (_game.Id == "oot" ? 0x135Cu : 0x3CA8u);

    public int GameMode => (int)_m.Read32(GameModeAddr & 0x1FFFFFFF);
    public int Entrance => _game.Id == "oot" ? (int)_m.Read32(SaveContext & 0x1FFFFFFF) : (int)_m.Read32(SaveContext & 0x1FFFFFFF);

    /// <summary>After loading a save state: restore the play state pointer saved next to it.</summary>
    public void Resync(uint play)
    {
        if (play != 0) Play = play;
        if (GameMode == 0 && Play != 0) { InGameplay = true; if (GameplayStartedField < 0) GameplayStartedField = _m.Fields; }
    }

    /// <summary>PlayState pointer captured at Play_Init (valid while in that play state).</summary>
    public uint Play { get; private set; }

    // PlayState offsets (decomp): actorCtx.actorLists[ACTORCAT_PLAYER].head, csCtx.state; Actor.world.pos at +0x24.
    private uint PlayerPtrOffset => _game.Id == "oot" ? 0x1C44u : 0x1CCCu; // MM list entries are 12 bytes
    private uint CsStateOffset => _game.Id == "oot" ? 0x1D6Cu : 0x1F2Cu;

    private uint Ram32(uint va) => _m.Read32(va & 0x1FFFFFFF);
    private float RamF(uint va) => BitConverter.UInt32BitsToSingle(Ram32(va));

    /// <summary>Link's world position, or null when no player actor exists.</summary>
    public System.Numerics.Vector3? PlayerPosition
    {
        get
        {
            if (Play == 0) return null;
            uint player = Ram32(Play + PlayerPtrOffset);
            if ((player & 0xFF000000) != 0x80000000) return null;
            return new System.Numerics.Vector3(RamF(player + 0x24), RamF(player + 0x28), RamF(player + 0x2C));
        }
    }

    /// <summary>Player.stateFlags1 bit 20: first-person view (aiming the slingshot, bow, hookshot, looking around).</summary>
    public bool IsFirstPerson
    {
        get
        {
            if (Play == 0) return false;
            uint player = Ram32(Play + PlayerPtrOffset);
            if ((player & 0xFF000000) != 0x80000000) return false;
            uint flags = Ram32(player + (_game.Id == "oot" ? 0x67Cu : 0xA6Cu));
            return (flags & (1u << 20)) != 0;
        }
    }

    /// <summary>Cutscene state (0 = no cutscene).</summary>
    public int CutsceneState => Play == 0 ? -1 : _m.Rdram[(Play + CsStateOffset) & 0x7FFFFF];

    /// <summary>The player is in normal gameplay with no cutscene running.</summary>
    public bool PlayerHasControl => InGameplay && GameMode == 0 && CutsceneState == 0 && PlayerPosition != null;

    private static string ModeName(int mode) => mode switch
    {
        0 => "normal", 1 => "title screen", 2 => "file select", 3 => "end credits", 4 => "owl save", _ => "?",
    };

    /// <summary>Widescreen: how much wider than 4:3 the view is (1 = off). Actors are culled against that wider
    /// view so they don't pop in at the side edges.</summary>
    public float WideFactor { get; set; } = 1;
    /// <summary>Calls of the actor culling test seen (diagnostics).</summary>
    public long CullingTests { get; private set; }

    /// <summary>Testing: start a scene transition to an entrance, as a door or loading zone would
    /// (PlayState.transitionTrigger = TRANS_TRIGGER_START, PlayState.nextEntranceIndex). OoT only for now.
    /// Returns a description of the fields before writing (for checking the offsets), or null if unsupported.</summary>
    public string? Warp(int entrance)
    {
        if (_game.Id != "oot" || Play == 0) return null;
        uint trig = (Play + 0x11E15) & 0x7FFFFF, next = (Play + 0x11E1A) & 0x7FFFFF;
        var ram = _m.Rdram;
        string before = $"transitionTrigger {(sbyte)ram[trig]}, nextEntranceIndex 0x{BinaryPrimitives.ReadUInt16BigEndian(ram.AsSpan((int)next)):X4}";
        BinaryPrimitives.WriteUInt16BigEndian(ram.AsSpan((int)next), (ushort)entrance);
        ram[trig] = 0x14; // TRANS_TRIGGER_START
        return before;
    }

    /// <summary>Actor_CullingVolumeTest(play, actor, Vec3f* projPos, f32 projW) of the retail games.</summary>
    public uint ActorCullingVolumeTest => _game.Id == "oot" ? 0x800249DCu : 0x800BA2FCu;

    public GameHooks(GameInfo game, Machine m)
    {
        _game = game;
        _m = m;
        _handlers[ActorCullingVolumeTest] = cpu =>
        {
            CullingTests++;
            if (WideFactor <= 1.001f) return;
            // The test compares the projected x against the view edge. Hand it a copy of the projected position
            // with x shrunk by the widescreen factor (the game's own data is left alone): the copy lives in free
            // stack space well below the caller's frame (the function is a leaf with a small frame).
            uint src = (uint)cpu.Gpr[6], sp = (uint)cpu.Gpr[29];
            if ((src & 0xFF000000) != 0x80000000 || (sp & 0xFF000000) != 0x80000000) return;
            uint copy = (sp - 0x400) & ~0xFu;
            var ram = _m.Rdram;
            uint s = src & 0x7FFFFF, d = copy & 0x7FFFFF;
            if (s + 12 > ram.Length || d + 12 > ram.Length) return;
            float x = BinaryPrimitives.ReadSingleBigEndian(ram.AsSpan((int)s));
            BinaryPrimitives.WriteSingleBigEndian(ram.AsSpan((int)d), x / WideFactor);
            ram.AsSpan((int)s + 4, 8).CopyTo(ram.AsSpan((int)d + 4));
            cpu.Gpr[6] = (ulong)(long)(int)copy;
        };
        _handlers[PlayInit] = cpu =>
        {
            PlayInits++;
            Play = (uint)cpu.Gpr[4];
            int mode = GameMode;
            // The title screen and attract demos are play states too; gameMode 0 means the player is in control.
            if (mode == 0 && !InGameplay) { InGameplay = true; GameplayStartedField = _m.Fields; }
            Log.Info($"Play_Init #{PlayInits} at field {_m.Fields}: gameMode {mode} ({ModeName(mode)}), entrance 0x{Entrance:X4}" +
                     (mode == 0 ? " -> GAMEPLAY" : ""));
        };
        m.Cpu.HookAddresses = [.. _handlers.Keys];
        m.Cpu.FunctionHook = (cpu, pc) =>
        {
            if (_handlers.TryGetValue(pc, out var h)) h(cpu);
            return false; // observe only: the game's own code still runs
        };
    }
}
