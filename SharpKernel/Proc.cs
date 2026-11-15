unsafe struct Proc
{
    public ulong Id, Pml4, Pages;
    public Thread* Main;
    public ulong Ring;              // physical address of the 2-page ring area (kernel uses the identity map)
    public uint SqHeadK, CqTailK;   // the kernel's own indices
    public WaitQueue Done;          // the main thread waits here during a wait-doorbell
    public Proc* NextReg;           // ring registry link
    public ChanEnd* Chans;          // Channels.Max entries (4c)
    public Surf* Surfs;             // Surfaces.Max entries (4d)
    public FileHandle* Handles;     // Files.Max entries (5): pure data, nothing to detach on teardown
    public uint WaitSlot;           // parked in OpChanWait on slot WaitSlot-1, 0 = not parked (worker thread only)
}

static unsafe class Procs
{
    public static ulong Count;               // live processes
    static ulong nextId = 1;

    static void FreeTables(Proc* p)
    {
        if (p->Chans != null) { Heap.Free(p->Chans); p->Chans = null; }
        if (p->Surfs != null) { Heap.Free(p->Surfs); p->Surfs = null; }
        if (p->Handles != null) { Heap.Free(p->Handles); p->Handles = null; }
    }

    // Empty address space, no threads yet.
    public static Proc* Create()
    {
        Proc* p = (Proc*)Heap.AllocZero((ulong)sizeof(Proc));
        if (p == null) return null;

        p->Chans = (ChanEnd*)Heap.AllocZero((ulong)sizeof(ChanEnd) * Channels.Max);
        p->Surfs = (Surf*)Heap.AllocZero((ulong)sizeof(Surf) * Surfaces.Max);
        p->Handles = (FileHandle*)Heap.AllocZero((ulong)sizeof(FileHandle) * Files.Max);
        if (p->Chans == null || p->Surfs == null || p->Handles == null) { FreeTables(p); Heap.Free(p); return null; }

        p->Pml4 = Paging.NewAddressSpace();
        if (p->Pml4 == 0) { FreeTables(p); Heap.Free(p); return null; }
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

    // Thread context. Sched.Reap calls this once the main thread is gone.
    public static void Destroy(Proc* p)
    {
        Rings.Unregister(p);                 // also drops channel ends and frees surfaces (idempotent)
        if (Cpu.Cr3() == p->Pml4) Sched.Panic("destroying the live address space");
        Paging.FreeAddressSpace(p->Pml4);
        FreeTables(p);                       // channel/surface/handle tables (file handles pin nothing)
        Heap.Free(p);
        Count--;
    }
}
