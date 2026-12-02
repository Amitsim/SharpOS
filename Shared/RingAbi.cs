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
    WaitForChannel = 5,
    // 6 reserved (obsolete ChannelWake)
    CreateSurface = 7,
    DestroySurface = 8,
    PresentSurface = 9,
    // 10 reserved (legacy Open)
    Read = 11,
    Seek = 12,
    Close = 13,
    ReadDirectory = 14,
    OpenAt = 15,
    SendChannel = 16,
    ReceiveChannel = 17,
    CreateChannel = 18,
    CreateMemory = 19,
    MapMemory = 20,
    UnmapMemory = 21,
    GetHandleInfo = 22,
    SetTls = 23,
    SpawnProcess = 24,
    WaitForProcess = 25,
    KillProcess = 26,
    OpenInput = 27,
    ClearConsole = 28,
    // 29..32 reserved (legacy disk ops moved to user-space fatd)
    OpenDevice = 33,
    GetDeviceInfo = 34,
    OpenDeviceBar = 35,
    SetDeviceControl = 36,
    BindInterrupt = 37,
    AcknowledgeInterrupt = 38,
    MapDma = 39,
    WaitAny = 40,
    GetDeviceList = 41,
    UnmapDma = 42,
    OpenInputSink = 43,
    PostInputEvent = 44,
    GetDeviceConfig = 45,
    CreateTimer = 46,
    SetTimer = 47,
    MapAnonymous = 48,      // Arg0 = va, Arg1 = pages, Arg2 = flags (bit0 = writable)
    UnmapAnonymous = 49,    // Arg0 = va, Arg1 = pages
}

public static class MemoryLayout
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

public enum RingFlags : uint
{
    None = 0,
    NeedsWakeup = 1 << 0,
}

/// <summary>
/// Shared ring control header mapped at <see cref="MemoryLayout.RingVa"/> (64 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 64)]
public unsafe struct RingHeader
{
    public uint SubmissionQueueHead;
    public uint SubmissionQueueTail;
    public uint CompletionQueueHead;
    public uint CompletionQueueTail;
    public RingFlags Flags;
    private fixed uint _reserved[11];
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
/// Read-only shared page mapped at <see cref="MemoryLayout.InfoVa"/> (seqlock-protected).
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
    private uint _pad1;
    public ulong MouseButtons;  // bit0 left, bit1 right, bit2 middle
    public ulong MouseWheel;    // accumulated, signed (cast to long)
    public ulong MousePackets;  // increments on every decoded packet
}
