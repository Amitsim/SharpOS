using System.Runtime.InteropServices;

namespace SharpKernel.Abi;

/// <summary>
/// Operations submitted via <see cref="SubmissionQueueEntry.Op"/>.
/// </summary>
public enum RingOperation : uint
{
    Nop = 0,
    Write = 1,
    Exit = 2,
    Yield = 3,
    Sleep = 4,
    ChannelWait = 5,
    // 6 reserved (obsolete ChannelWake)
    SurfaceCreate = 7,
    SurfaceDestroy = 8,
    SurfacePresent = 9,
    // 10 reserved (legacy Open)
    Read = 11,
    Seek = 12,
    Close = 13,
    ReadDirectory = 14,
    OpenAt = 15,
    ChannelSend = 16,
    ChannelReceive = 17,
    ChannelCreate = 18,
    MemoryCreate = 19,
    MemoryMap = 20,
    MemoryUnmap = 21,
    HandleInfo = 22,
    SetTls = 23,
    ProcessSpawn = 24,
    ProcessWait = 25,
    ProcessKill = 26,
    InputOpen = 27,
    ConsoleClear = 28,
    // 29..32 reserved (legacy disk ops moved to user-space fatd)
    DeviceOpen = 33,
    DeviceInfo = 34,
    DeviceOpenBar = 35,
    DeviceControl = 36,
    InterruptBind = 37,
    InterruptAcknowledge = 38,
    DmaMap = 39,
    WaitAny = 40,
    DeviceList = 41,
    DmaUnmap = 42,
}

public static class KernelMemoryLayout
{
    public const ulong SystemVa = 0x0000010000000000UL; // PML4 slot 2: mapped in every process
    public const ulong StubVa = SystemVa;
    public const ulong RingVa = SystemVa + 0x1000;        // 2 pages: CQ (+0x100) and SQ (+0x1000)
    public const ulong InfoVa = SystemVa + 0x3000;        // Read-only SharedSystemInfo page

    public const ulong UserLow = 1UL << 39;
    public const ulong UserTop = 1UL << 47;
    public const ulong StackTop = SystemVa - 0x1000;
    public const ulong StartBlockVa = StackTop - 8;

    public const ulong MapRangeStart = 1UL << 41;
    public const ulong MapRangeEnd = 1UL << 47;

    public const int WaitAnyParked = 64;
}

/// <summary>
/// Ring submission queue entry (64 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 64)]
public struct SubmissionQueueEntry
{
    public RingOperation Op;
    public uint Flags;
    public ulong UserData;
    public ulong Arg0;
    public ulong Arg1;
    public ulong Arg2;
    public ulong Arg3;
    public ulong Arg4;
    public ulong Arg5;
}

/// <summary>
/// Ring completion queue entry (16 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public struct CompletionQueueEntry
{
    public ulong UserData;
    public int Result;
    public uint Flags;
}

/// <summary>
/// Read-only shared page mapped at <see cref="KernelMemoryLayout.InfoVa"/> (seqlock-protected).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct SharedSystemInfo
{
    public uint Sequence; // Odd while the kernel is updating fields
    private uint _pad0;
    public ulong Ticks;   // 100 Hz ticks
    public ulong TscFrequencyKilohertz;
    public ulong ScreenWidth;
    public ulong ScreenHeight;
    public ulong MouseX;
    public ulong MouseY;
    public ulong LiveProcessCount;
    public ulong ContextSwitches;
    public ulong Doorbells;
    public ulong RingOperations;
    public ulong PixelFormat;
    public uint WriterLock;
}
