using System.Runtime.CompilerServices;

namespace SharpKernel.Memory;

/// <summary>
/// Volatile memory-mapped I/O accessors and compiler-reordering barrier.
/// Uses an empty non-inlined barrier instead of <c>PAUSE</c> to avoid stalling the CPU pipeline on hot paths.
/// </summary>
public static unsafe class Mmio
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void CompilerBarrier()
    {
    }

    public static uint Read32(byte* baseAddress, uint offset)
    {
        CompilerBarrier();
        uint value = *(uint*)(baseAddress + offset);
        CompilerBarrier();
        return value;
    }

    public static void Write32(byte* baseAddress, uint offset, uint value)
    {
        CompilerBarrier();
        *(uint*)(baseAddress + offset) = value;
        CompilerBarrier();
    }

    public static uint Read32(uint* register)
    {
        CompilerBarrier();
        uint value = *register;
        CompilerBarrier();
        return value;
    }

    public static void Write32(uint* register, uint value)
    {
        CompilerBarrier();
        *register = value;
        CompilerBarrier();
    }

    public static void Write64(byte* baseAddress, uint offset, ulong value)
    {
        Write32(baseAddress, offset, (uint)value);
        Write32(baseAddress, offset + 4, (uint)(value >> 32));
    }
}
