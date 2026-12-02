// Volatile 32-bit MMIO register accessor and info-page deadline timer.

using SharpKernel.Abi;

namespace SharpOS;

public readonly unsafe struct MmioRegister32
{
    private readonly uint* _register;

    public MmioRegister32(byte* baseAddress, uint offset)
    {
        _register = (uint*)(baseAddress + offset);
    }

    /// <summary>
    /// Reads the value from the MMIO register
    /// </summary>
    public uint Read()
    {
        Syscall.MemoryBarrier();
        return *_register;
    }

    /// <summary>
    /// Writes <paramref name="value"/> to the MMIO register
    /// </summary>
    /// <param name="value"></param>
    public void Write(uint value)
    {
        *_register = value;
        Syscall.MemoryBarrier();
    }
}

public readonly unsafe struct Deadline
{
    private readonly ulong _endTicks;

    private Deadline(ulong endTicks) => _endTicks = endTicks;

    public static ulong CurrentTicks
    {
        get
        {
            Syscall.MemoryBarrier();
            return ((SharedSystemInfo*)MemoryLayout.InfoVa)->Ticks;
        }
    }

    /// <summary>
    /// Creates a deadline that expires after the specified number of <paramref name="milliseconds"/> from now.
    /// </summary>
    /// <param name="milliseconds"></param>
    /// <returns></returns>
    public static Deadline AfterMilliseconds(ulong milliseconds) =>
        new(CurrentTicks + (milliseconds + 9) / 10 + 1);

    public bool IsExpired => CurrentTicks >= _endTicks;
}
