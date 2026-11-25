using System.Runtime.InteropServices;

namespace SharpKernel.Abi;

/// <summary>
/// User-space record populated by <see cref="RingOperation.ReadDirectory"/> (272 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 272)]
public unsafe struct DirectoryEntryRecord
{
    public uint Size;
    public uint Attributes;
    public uint NameLength;
    public fixed byte Name[260];
}
