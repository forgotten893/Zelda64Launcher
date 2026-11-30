namespace N64;

/// <summary>An N64 controller port: buttons, analog stick and an optional Rumble Pak.</summary>
public sealed class Controller
{
    // Button bits as the joybus "read buttons" reply sends them.
    public const ushort A = 0x8000, B = 0x4000, Z = 0x2000, Start = 0x1000;
    public const ushort DUp = 0x0800, DDown = 0x0400, DLeft = 0x0200, DRight = 0x0100;
    public const ushort L = 0x0020, R = 0x0010, CUp = 0x0008, CDown = 0x0004, CLeft = 0x0002, CRight = 0x0001;

    public bool Connected = true;
    public bool HasRumblePak = true;
    public ushort Buttons;
    public sbyte StickX, StickY;

    /// <summary>Rumble motor state as the game last set it.</summary>
    public bool Rumble { get; internal set; }
    public event Action<bool>? RumbleChanged;
    internal void SetRumble(bool on) { if (on != Rumble) { Rumble = on; RumbleChanged?.Invoke(on); } }
}

/// <summary>PIF: joybus commands to the controllers, exchanged through the 64-byte PIF RAM by SI DMA.</summary>
public sealed partial class Machine
{
    /// <summary>Joybus command blocks processed (for logs).</summary>
    public long PifCommandsProcessed;

    private void OnPifRamWrittenByCpu() { }

    private void ProcessPifCommands()
    {
        if ((PifRam[63] & 1) == 0) return;
        PifCommandsProcessed++;
        int channel = 0;
        int i = 0;
        while (i < 63)
        {
            byte tx = PifRam[i];
            if (tx == 0xFE) break;            // end of commands
            if (tx == 0xFF || tx == 0xFD) { i++; continue; } // padding
            if (tx == 0x00) { channel++; i++; continue; }    // skip this channel
            int txLen = tx & 0x3F;
            if (i + 1 >= 63) break;
            int rxIndex = i + 1;
            int rxLen = PifRam[rxIndex] & 0x3F;
            int cmdIndex = i + 2;
            int dataIndex = cmdIndex + txLen;
            if (dataIndex + rxLen > 64) break;
            bool ok = channel < 4 && Joybus(channel, cmdIndex, txLen, dataIndex, rxLen);
            if (!ok) PifRam[rxIndex] |= 0x80; // no device / no response
            i = dataIndex + rxLen;
            channel++;
        }
        PifRam[63] &= 0xFE;
    }

    private bool Joybus(int channel, int cmd, int txLen, int rx, int rxLen)
    {
        var pad = Controllers[channel];
        if (!pad.Connected || txLen == 0) return false;
        switch (PifRam[cmd])
        {
            case 0x00: // info
            case 0xFF: // reset + info
                if (rxLen < 3) return true;
                PifRam[rx] = 0x05; PifRam[rx + 1] = 0x00;
                PifRam[rx + 2] = (byte)(pad.HasRumblePak ? 0x01 : 0x02);
                return true;
            case 0x01: // read buttons
                if (rxLen < 4) return true;
                PifRam[rx] = (byte)(pad.Buttons >> 8);
                PifRam[rx + 1] = (byte)pad.Buttons;
                PifRam[rx + 2] = (byte)pad.StickX;
                PifRam[rx + 3] = (byte)pad.StickY;
                return true;
            case 0x02: // read controller pak: 2 address bytes, 32 data bytes + CRC reply
            {
                if (!pad.HasRumblePak) return false;
                int address = (PifRam[cmd + 1] << 8 | PifRam[cmd + 2]) & 0xFFE0;
                // Rumble Pak: the identification area (0x8000) reads 0x80, everything else 0.
                byte fill = address is >= 0x8000 and < 0x9000 ? (byte)0x80 : (byte)0x00;
                for (int k = 0; k < 32 && k < rxLen; k++) PifRam[rx + k] = fill;
                if (rxLen > 32) PifRam[rx + 32] = PakDataCrc(PifRam, rx, 32);
                return true;
            }
            case 0x03: // write controller pak
            {
                if (!pad.HasRumblePak) return false;
                int address = (PifRam[cmd + 1] << 8 | PifRam[cmd + 2]) & 0xFFE0;
                if (address == 0xC000) pad.SetRumble(PifRam[cmd + 3] != 0);
                if (rxLen > 0) PifRam[rx] = PakDataCrc(PifRam, cmd + 3, 32);
                return true;
            }
            default:
                return false;
        }
    }

    /// <summary>Controller Pak data CRC (polynomial 0x85, as the console computes it).</summary>
    private static byte PakDataCrc(byte[] data, int start, int length)
    {
        int crc = 0;
        for (int i = 0; i <= length; i++)
        {
            for (int mask = 0x80; mask >= 1; mask >>= 1)
            {
                int xor = (crc & 0x80) != 0 ? 0x85 : 0;
                crc <<= 1;
                if (i < length && (data[start + i] & mask) != 0) crc |= 1;
                crc ^= xor;
            }
        }
        return (byte)crc;
    }
}
