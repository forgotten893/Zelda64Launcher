using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace N64;

/// <summary>
/// Big-endian access to byte arrays. All N64 memories (RDRAM, SP DMEM/IMEM, cartridge, PIF RAM) are stored as the
/// console sees them, byte for byte, so DMA is a plain copy and ROM bytes never need swizzling.
/// </summary>
internal static class BigEndian
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Read32(byte[] m, uint a) =>
        BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<uint>(ref m[a]));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort Read16(byte[] m, uint a) =>
        BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ushort>(ref m[a]));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Read64(byte[] m, uint a) =>
        BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ulong>(ref m[a]));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Write32(byte[] m, uint a, uint v) =>
        Unsafe.WriteUnaligned(ref m[a], BinaryPrimitives.ReverseEndianness(v));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Write16(byte[] m, uint a, ushort v) =>
        Unsafe.WriteUnaligned(ref m[a], BinaryPrimitives.ReverseEndianness(v));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Write64(byte[] m, uint a, ulong v) =>
        Unsafe.WriteUnaligned(ref m[a], BinaryPrimitives.ReverseEndianness(v));
}
