namespace N64;

/// <summary>
/// High-level boot: does what the PIF boot ROM and the cartridge's IPL3 leave behind, without running either.
/// The game's first 1 MB is copied to its entry point and the CPU starts there with the registers IPL3 sets.
/// Values follow the documented CIC-NUS-6105 boot state (both Zelda games use the 6105 CIC).
/// </summary>
public sealed partial class Machine
{
    public void BootHle()
    {
        var rom = Cart.Rom;
        uint entry = BigEndian.Read32(rom, 8);

        // IPL3 runs from SP DMEM and leaves the ROM header there; some code reads it back.
        Array.Copy(rom, 0, Dmem, 0, 0x1000);
        // The game's boot segment: 1 MB from ROM 0x1000 to the entry point.
        int len = Math.Min(0x100000, rom.Length - 0x1000);
        Array.Copy(rom, 0x1000, Rdram, entry & 0x1FFFFFFF, len);

        // CIC-6105: IPL3 leaves a small routine in IMEM and the CIC seed in PIF RAM that the game uses after reset.
        uint[] imem6105 = [0x3C0DBFC0, 0x8DA807FC, 0x25AD07C0, 0x31080080, 0x5500FFFC, 0x3C0DBFC0, 0x8DA80024, 0x3C0BB000];
        for (int i = 0; i < imem6105.Length; i++) BigEndian.Write32(Imem, (uint)(i * 4), imem6105[i]);
        PifRam[0x24] = 0x00; PifRam[0x25] = 0x02; PifRam[0x26] = 0x91; PifRam[0x27] = 0x3F;

        // Boot-time globals IPL3 / the game's entry code read (osTvType, osRomType, osRomBase, osResetType,
        // osCicId, osVersion, osMemSize). 6105 games read the memory size at 0x3F0 as well.
        BigEndian.Write32(Rdram, 0x300, 1);           // NTSC
        BigEndian.Write32(Rdram, 0x304, 0);           // cartridge
        BigEndian.Write32(Rdram, 0x308, 0xB0000000);  // ROM base
        BigEndian.Write32(Rdram, 0x30C, 0);           // cold reset
        BigEndian.Write32(Rdram, 0x310, 6105);
        BigEndian.Write32(Rdram, 0x314, 0);
        BigEndian.Write32(Rdram, 0x318, RdramSize);
        BigEndian.Write32(Rdram, 0x3F0, RdramSize);

        // PI domain 1 timing from the ROM header's first word (0x80371240).
        _piDom[0] = rom[3]; _piDom[1] = rom[2]; _piDom[2] = (uint)(rom[1] & 0xF); _piDom[3] = (uint)(rom[1] >> 4);

        _spStatus = 1; // RSP halted
        Vi[0] = 0;

        Cpu.ResetForHleBoot(entry);
    }
}
