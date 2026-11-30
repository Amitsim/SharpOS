using System.Runtime.InteropServices;

namespace SharpKernel.Abi;

public enum ProcessExitKind : uint
{
    Running = 0,
    Exited = 1,
    Killed = 2,
}

/// <summary>
/// Handle transfer descriptor passed to <see cref="RingOperation.SpawnProcess"/> (8 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 8)]
public struct SpawnHandleEntry
{
    public uint Slot;
    public HandleRights RightsMask;
}
