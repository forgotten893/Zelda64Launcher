namespace N64;

public enum SaveType { None, Sram32K, Flash128K }

/// <summary>
/// The game pak: ROM (big-endian image, already patched when a romhack is active) and its save memory.
/// Ocarina of Time uses 32 KB battery SRAM, Majora's Mask a 128 KB Macronix flash chip.
/// </summary>
public sealed class Cartridge
{
    public readonly byte[] Rom;
    public readonly SaveType SaveType;
    public readonly byte[] Save;

    /// <summary>Set whenever save memory changes; the front end clears it after writing the save file.</summary>
    public bool SaveDirty;

    public Cartridge(byte[] bigEndianRom, SaveType saveType, byte[]? save = null)
    {
        // Pad so word reads near the end never run past the array.
        Rom = bigEndianRom.Length % 8 == 0 ? bigEndianRom : PadTo8(bigEndianRom);
        SaveType = saveType;
        int size = saveType switch { SaveType.Sram32K => 0x8000, SaveType.Flash128K => 0x20000, _ => 0 };
        Save = new byte[size];
        if (saveType == SaveType.Flash128K) Array.Fill(Save, (byte)0xFF); // erased flash reads as FF
        if (save != null) Array.Copy(save, Save, Math.Min(save.Length, size));
    }

    private static byte[] PadTo8(byte[] r)
    {
        var p = new byte[(r.Length + 7) & ~7];
        r.CopyTo(p, 0);
        return p;
    }

    // ---- Flash (MX29L1101 as emulators model it) ----
    private enum FlashMode { Idle, Erase, Write, Read, Status }
    private FlashMode _flashMode = FlashMode.Read;
    private ulong _flashStatus;
    private uint _flashOffset;
    private readonly byte[] _flashPage = new byte[128];

    /// <summary>CPU word read in the save domain (0x08000000).</summary>
    public uint ReadSave32(uint offset)
    {
        switch (SaveType)
        {
            case SaveType.Sram32K:
                return offset + 3 < Save.Length ? BigEndian.Read32(Save, offset) : 0;
            case SaveType.Flash128K:
                // The CPU reads the status register (high word) to identify the chip and poll operations.
                return (uint)(_flashStatus >> 32);
            default:
                return 0;
        }
    }

    public void WriteSave32(uint offset, uint value)
    {
        switch (SaveType)
        {
            case SaveType.Sram32K:
                if (offset + 3 < Save.Length) { BigEndian.Write32(Save, offset, value); SaveDirty = true; }
                break;
            case SaveType.Flash128K:
                if (offset >= 0x10000) FlashCommand(value);
                break;
        }
    }

    public void WriteSave8(uint offset, byte value)
    {
        if (SaveType == SaveType.Sram32K && offset < Save.Length) { Save[offset] = value; SaveDirty = true; }
    }

    private void FlashCommand(uint cmd)
    {
        switch (cmd >> 24)
        {
            case 0x4B: // sector erase: set offset (one sector = 128 pages of 128 bytes)
                _flashMode = FlashMode.Erase;
                _flashOffset = (cmd & 0xFFFF) * 128;
                break;
            case 0x78: // chip erase
                _flashMode = FlashMode.Erase;
                _flashOffset = uint.MaxValue;
                _flashStatus = 0x1111800800C2001EUL;
                break;
            case 0xA5: // page program: set offset, then execute
                _flashOffset = (cmd & 0xFFFF) * 128;
                _flashStatus = 0x1111800400C2001EUL;
                break;
            case 0xB4: // load page buffer (data arrives by PI DMA)
                _flashMode = FlashMode.Write;
                break;
            case 0xD2: // execute
                if (_flashMode == FlashMode.Erase)
                {
                    if (_flashOffset == uint.MaxValue) Array.Fill(Save, (byte)0xFF);
                    else if (_flashOffset < Save.Length) Array.Fill(Save, (byte)0xFF, (int)_flashOffset, Math.Min(128 * 128, Save.Length - (int)_flashOffset));
                    SaveDirty = true;
                }
                else if (_flashMode == FlashMode.Write)
                {
                    if (_flashOffset + 128 <= Save.Length) { _flashPage.CopyTo(Save, (int)_flashOffset); SaveDirty = true; }
                }
                break;
            case 0xE1: // read status
                _flashMode = FlashMode.Status;
                _flashStatus = 0x1111800100C2001EUL;
                break;
            case 0xF0: // read array
                _flashMode = FlashMode.Read;
                _flashStatus = 0x11118004F0000000UL;
                break;
        }
    }

    internal void WriteState(BinaryWriter w)
    {
        w.Write(Save.Length); w.Write(Save);
        w.Write((int)_flashMode); w.Write(_flashStatus); w.Write(_flashOffset); w.Write(_flashPage);
    }

    internal void ReadState(BinaryReader r)
    {
        int n = r.ReadInt32();
        var data = r.ReadBytes(n);
        Array.Copy(data, Save, Math.Min(n, Save.Length));
        _flashMode = (FlashMode)r.ReadInt32(); _flashStatus = r.ReadUInt64(); _flashOffset = r.ReadUInt32();
        r.ReadExactly(_flashPage);
    }

    /// <summary>PI DMA from the save domain into RDRAM.</summary>
    public void DmaRead(uint offset, byte[] dst, uint dstAddr, int length)
    {
        for (int i = 0; i < length; i++)
        {
            byte b = 0;
            switch (SaveType)
            {
                case SaveType.Sram32K:
                    uint so = (offset + (uint)i) & 0x7FFF;
                    b = Save[so];
                    break;
                case SaveType.Flash128K:
                    if (_flashMode == FlashMode.Status)
                        b = (byte)(_flashStatus >> (56 - ((i & 7) * 8)));
                    else
                    {
                        // In read-array mode the PI address counts 16-bit units: byte offset = address * 2.
                        uint fo = ((offset & 0xFFFF) * 2 + (uint)i);
                        b = fo < Save.Length ? Save[fo] : (byte)0xFF;
                    }
                    break;
            }
            dst[(dstAddr + i) & (Machine.RdramSize - 1)] = b;
        }
    }

    /// <summary>PI DMA from RDRAM into the save domain.</summary>
    public void DmaWrite(uint offset, byte[] src, uint srcAddr, int length)
    {
        switch (SaveType)
        {
            case SaveType.Sram32K:
                for (int i = 0; i < length; i++)
                    Save[(offset + (uint)i) & 0x7FFF] = src[(srcAddr + i) & (Machine.RdramSize - 1)];
                SaveDirty = true;
                break;
            case SaveType.Flash128K:
                if (_flashMode == FlashMode.Write)
                    for (int i = 0; i < Math.Min(length, 128); i++)
                        _flashPage[i] = src[(srcAddr + i) & (Machine.RdramSize - 1)];
                break;
        }
    }
}
