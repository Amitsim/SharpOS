using System;

namespace UserSpace;

// Driver kit, layer 0. Only what plain C# needs under --stdlib:zero: no classes, no exceptions, no allocation.

public enum Err
{
    Ok = 0,
    Timeout = -100,
    Device = -101,
    Unsupported = -102,
    // negative Abi.E* codes are cast straight in: (Err)Abi.ENoMem
}

// One 32-bit MMIO register. Sys.Barrier() is an opaque call, so the compiler can neither hoist the load out
// of a polling loop nor reorder the store. 64-bit registers are two Reg32 accesses (low first).
public readonly unsafe struct Reg32
{
    readonly uint* p;

    public Reg32(byte* bar, uint off) { p = (uint*)(bar + off); }

    public uint Read() { Sys.Barrier(); return *p; }
    public void Write(uint v) { *p = v; Sys.Barrier(); }
}

// A timeout measured on the kernel's info page (Ticks, 10 ms units), so it needs no syscall.
// Resolution is 10 ms: After(2000) expires between 2000 and 2010 ms from now.
public readonly unsafe struct Deadline
{
    readonly ulong end;

    Deadline(ulong end) { this.end = end; }

    static ulong Ticks()
    {
        Sys.Barrier();
        return *(ulong*)(Abi.InfoVa + 8);
    }

    public static Deadline After(ulong ms) => new Deadline(Ticks() + (ms + 9) / 10 + 1);

    public bool Expired => Ticks() >= end;
}