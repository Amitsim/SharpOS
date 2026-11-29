using System;
using System.Runtime.InteropServices;

namespace SharpKernel.Abi;

public enum HandleKind : uint
{
    None = 0,
    File = 1,
    Directory = 2,
    Channel = 3,
    Memory = 4,
    Process = 5,
    Device = 6,
    Irq = 7,
    InputSink = 8,
    Timer = 9,
}
public enum HandleRights : uint
{
    None = 0,
    Read = 1 << 0,
    Lookup = 1 << 1,
    Write = 1 << 2,
    Send = 1 << 3,
    Receive = 1 << 4,
    Transfer = 1 << 5,
    Wait = 1 << 6,
    Kill = 1 << 7,
    Map = 1 << 8,
    Dma = 1 << 9,
    Irq = 1 << 10,
    Control = 1 << 11,
    All = 0xFFFFFFFFu,
}

/// <summary>
/// User-space record populated by <see cref="RingOperation.GetHandleInfo"/> (16 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public struct HandleInfoRecord
{
    public HandleKind Kind;
    public HandleRights Rights;
    public uint Data0;
    public uint Data1;
}
