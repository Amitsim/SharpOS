unsafe struct Proc
{
    public ulong Id, Pml4, Pages;
    public Thread* Main;
    public ulong Ring;              // physical address of the 2-page ring area (kernel uses the identity map)
    public uint SqHeadK, CqTailK;   // the kernel's own indices
    public WaitQueue Done;          // the main thread waits here during a wait-doorbell
    public Proc* NextReg;           // ring registry link
}

static unsafe class Procs
{
    public static ulong Count;               // live processes
    static ulong nextId = 1;

    // Empty address space, no threads yet.
    public static Proc* Create()
    {
        Proc* p = (Proc*)Heap.AllocZero((ulong)sizeof(Proc));
        if (p == null) return null;
        p->Pml4 = Paging.NewAddressSpace();
        if (p->Pml4 == 0) { Heap.Free(p); return null; }
        p->Id = nextId++;
        Count++;
        if (!Rings.Attach(p)) { Destroy(p); return null; }
        return p;
    }

    // Zeroed frame mapped at va in p's space, owned by p. Returns its physical address, 0 on failure.
    public static ulong MapNew(Proc* p, ulong va, bool write)
    {
        ulong f = Pmm.AllocPage();
        if (f == 0) return 0;
        Pmm.Zero(f, 1);
        if (Paging.MapUser(p->Pml4, va, f, write, true) != PageResult.Ok) { Pmm.Free(f, 1); return 0; }
        p->Pages++;
        return f;
    }

    // Thread context only. Sched.Reap calls this once the main thread is gone.
    public static void Destroy(Proc* p)
    {
        Rings.Unregister(p);
        if (Cpu.Cr3() == p->Pml4) Sched.Panic("destroying the live address space");
        Paging.FreeAddressSpace(p->Pml4);
        Heap.Free(p);
        Count--;
    }
}