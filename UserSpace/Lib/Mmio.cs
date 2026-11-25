// Volatile 32-bit MMIO register accessor and info-page deadline timer.

using SharpKernel.Abi;

namespace UserSpace;

public readonly unsafe struct MmioRegister32
{
    private readonly uint* _register;

    public MmioRegister32(byte* baseAddress, uint offset)
    {
        _register = (uint*)(baseAddress + offset);
    }

    public uint Read()
    {
        Syscall.MemoryBarrier();
        return *_register;
    }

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
            return *(ulong*)(KernelMemoryLayout.InfoVa + 8);
        }
    }

    public static Deadline AfterMilliseconds(ulong milliseconds) =>
        new(CurrentTicks + (milliseconds + 9) / 10 + 1);

    public bool IsExpired => CurrentTicks >= _endTicks;
}
