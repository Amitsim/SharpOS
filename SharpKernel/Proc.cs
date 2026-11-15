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
    public ulong ExitCode;          // Phase 6: set by OpExit
    public uint ExitKind;           // 0 = no OpExit seen (killed or faulted), 1 = exited
}

// What a finished process leaves behind. The Proc itself is freed by Reap, so the result lives here
// until someone collects it (the shell's `run`; Phase 8's OpWait will use the same idea).
unsafe struct ExitRec { public ulong Id, Code; public uint Kind, Pad; }     // Kind: 1 = exited, 2 = killed

static unsafe class Procs
{
    public static ulong Count;               // live processes
    static ulong nextId = 1;

    const uint ExitSlots = 8;                // power of two
    static ExitRec* exits;
    static uint exitNext;

    // Thread context, after Heap.Init and Locks.Init.
    public static bool Init()
    {
        exits = (ExitRec*)Heap.AllocZero((ulong)sizeof(ExitRec) * ExitSlots);
        return exits != null;
    }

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

    // Zeroed frame mapped at va in p's space, owned by p. exec = false sets NX. Returns its physical
    // address, 0 on failure.
    public static ulong MapNewX(Proc* p, ulong va, bool write, bool exec)
    {
        ulong f = Pmm.AllocPage();
        if (f == 0) return 0;
        Pmm.Zero(f, 1);
        if (Paging.MapUser(p->Pml4, va, f, write, true, exec) != PageResult.Ok) { Pmm.Free(f, 1); return 0; }
        p->Pages++;
        return f;
    }

    // Old behaviour (executable), kept so the hand-assembled tests keep working.
    public static ulong MapNew(Proc* p, ulong va, bool write) => MapNewX(p, va, write, true);

    // Thread context. Sched.Reap calls this once the main thread is gone.
    public static void Destroy(Proc* p)
    {
        Rings.Unregister(p);                 // also drops channel ends and frees surfaces (idempotent)
        if (Cpu.Cr3() == p->Pml4) Sched.Panic("destroying the live address space");
        Paging.FreeAddressSpace(p->Pml4);
        FreeTables(p);                       // channel/surface/handle tables (file handles pin nothing)
        Record(p);
        Heap.Free(p);
        Count--;
    }

    static void Record(Proc* p)
    {
        if (exits == null) return;
        SpinLock* l = Locks.ExitLock();
        ulong f = Lock.Acquire(l);
        ExitRec* r = exits + (exitNext & (ExitSlots - 1));
        exitNext++;
        r->Id = p->Id;
        r->Code = p->ExitCode;
        r->Kind = p->ExitKind == 0 ? 2u : p->ExitKind;
        Lock.Release(l, f);
    }

    // 0 = not finished yet, else 1 (exited, *code valid) or 2 (killed). The record is consumed.
    public static uint TakeExit(ulong id, ulong* code)
    {
        if (exits == null || id == 0) return 0;
        SpinLock* l = Locks.ExitLock();
        ulong f = Lock.Acquire(l);
        uint kind = 0;
        for (uint i = 0; i < ExitSlots; i++)
        {
            ExitRec* r = exits + i;
            if (r->Id != id) continue;
            kind = r->Kind;
            *code = r->Code;
            r->Id = 0;
            break;
        }
        Lock.Release(l, f);
        return kind;
    }
}