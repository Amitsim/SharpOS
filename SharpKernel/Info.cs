// Info.cs - one read-only page every process sees at Rings.InfoVa.
//
// Ring-3 code reads time and system facts with plain loads, no syscall. The kernel is the only
// writer, and it only writes from the timer interrupt (IF=0, one CPU), so there is never more
// than one writer. A seqlock keeps multi-word reads consistent:
//
//     do { s = Seq; if (s & 1) continue; ...read fields...; } while (s != Seq);
//
// Layout (8-byte slots, offsets in bytes):
//   0x00 Seq (u32, odd while the kernel is writing)     0x40 Switches
//   0x08 Ticks (100 Hz)                                  0x48 Doorbells
//   0x10 TscKhz                                          0x50 RingOps
//   0x18 ScreenW                                         0x58 PixelFormat (0 = R,G,B,x  1 = B,G,R,x)
//   0x20 ScreenH
//   0x28 MouseX   (reserved, 0 until there is a mouse)
//   0x30 MouseY   (reserved)
//   0x38 Procs (live processes)

static unsafe class Info
{
    public static ulong Phys;              // the one shared frame, mapped read-only into every process
    static ulong* w;                       // kernel view through the identity map; null until Init is done

    static void Barrier() => Cpu.Pause();  // opaque call: the compiler cannot reorder stores across it

    // Thread context, after Apic.Init (TscKhz) and Gfx.Init.
    public static bool Init()
    {
        ulong pg = Pmm.AllocPage();
        if (pg == 0) return false;
        Pmm.Zero(pg, 1);

        ulong* q = (ulong*)pg;
        q[3] = Gfx.ScreenWidth();
        q[4] = Gfx.ScreenHeight();
        q[11] = Gfx.PixelFormat();

        Phys = pg;
        w = q;                             // publish last: Update() ignores a null w
        Update();
        return true;
    }

    public static void Update()
    {
        ulong* q = w;
        if (q == null) return;
        if (Cpu.Xchg((uint*)(q + 12), 1) != 0) return;     // another CPU is writing, it publishes fresh values
        uint* seq = (uint*)q;
        *seq = *seq + 1;
        Barrier();
        q[1] = Cpu.Ticks; q[2] = Apic.TscKhz; q[7] = Procs.Count;
        q[8] = Sched.Switches; q[9] = Rings.Doorbells; q[10] = Rings.Ops;
        Barrier();
        *seq = *seq + 1;
        *(uint*)(q + 12) = 0;
    }
}
