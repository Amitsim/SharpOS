using System.Runtime.CompilerServices;

namespace SharpKernel.Memory;

/// <summary>
/// Volatile memory-mapped I/O accessors and compiler-reordering barrier.
/// Uses an empty non-inlined barrier instead of <c>PAUSE</c> to avoid stalling the CPU pipeline on hot paths.
/// </summary>
internal static unsafe class Mmio
{
    /// <summary>Prevents the compiler from reordering memory accesses across the call site.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void CompilerBarrier()
    {
    }

    /// <summary>Reads a 32-bit register at <paramref name="baseAddress"/> + <paramref name="offset"/> with compiler barriers.</summary>
    public static uint ReadUInt32(byte* baseAddress, uint offset)
    {
        CompilerBarrier();
        uint value = *(uint*)(baseAddress + offset);
        CompilerBarrier();
        return value;
    }

    /// <summary>Writes a 32-bit register at <paramref name="baseAddress"/> + <paramref name="offset"/> with compiler barriers.</summary>
    public static void WriteUInt32(byte* baseAddress, uint offset, uint value)
    {
        CompilerBarrier();
        *(uint*)(baseAddress + offset) = value;
        CompilerBarrier();
    }

    /// <summary>Reads a 32-bit MMIO register pointer with compiler barriers.</summary>
    public static uint ReadUInt32(uint* register)
    {
        CompilerBarrier();
        uint value = *register;
        CompilerBarrier();
        return value;
    }

    /// <summary>Writes a 32-bit MMIO register pointer with compiler barriers.</summary>
    public static void WriteUInt32(uint* register, uint value)
    {
        CompilerBarrier();
        *register = value;
        CompilerBarrier();
    }

    /// <summary>Writes a 64-bit MMIO register as two 32-bit writes (low dword then high dword).</summary>
    public static void WriteUInt64(byte* baseAddress, uint offset, ulong value)
    {
        WriteUInt32(baseAddress, offset, (uint)value);
        WriteUInt32(baseAddress, offset + 4, (uint)(value >> 32));
    }
}
