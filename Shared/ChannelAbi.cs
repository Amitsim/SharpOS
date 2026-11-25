using System.Runtime.InteropServices;

namespace SharpKernel.Abi;

/// <summary>
/// User-space record populated by <see cref="RingOperation.ChannelReceive"/> (64 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 64)]
public unsafe struct ChannelMessageRecord
{
    public uint Type;
    public uint Length;
    public int HandleSlot; // -1 if no handle was attached
    public uint Reserved;
    public fixed byte Data[48];
}
