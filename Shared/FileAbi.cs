using System.Runtime.InteropServices;

namespace SharpKernel.Abi;

public enum FileAttributes : uint
{
    None = 0,
    ReadOnly = 0x01,
    Hidden = 0x02,
    System = 0x04,
    VolumeId = 0x08,
    Directory = 0x10,
    Archive = 0x20,
}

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
