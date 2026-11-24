unsafe struct Proc
{
    public ulong Id, Pml4, Pages;   // Pages = frames charged to the quota (image, stack, TLS, memory objects)
    public Thread* Main;
    public ulong Ring;              // physical address of the 2-page ring area (kernel uses the identity map)
    public uint SqHeadK, CqTailK;   // the kernel's own indices
    public WaitQueue Done;          // the main thread waits here during a wait-doorbell
    public Proc* NextReg;           // ring registry link
    public Handle* Handles;         // Handles.Max entries the ONLY thing a process can touch
    public ulong WaitMask;          // armed: the thread parks while != 0. The WAKER clears it under Done.Guard (ParkIf / WakeClear)
    public ulong WaitSet;           // registered: bit i = a Waiter pointer to this process exists on handle slot i. Owner thread only
    public ulong ExitCode;
    public uint ExitKind;           // 0 = no OpExit seen (killed or faulted), 1 = exited
    public ulong Quota;             // max Pages
    public uint Ambient;            // 1 = OpOpen (path from the volume root) allowed
    public ProcRef* Ref;            // exit state, outlives this Proc
    public uint Trusted;            // 1 = init: may call OpInputOpen, ctrl-c is delivered to it, not fatal
    public ulong ParentId;          // spawner, for the quota refund
    public ulong Reserved;          // pages reserved against the parent's budget, refunded in Unregister
}

unsafe struct ExitRec { public ulong Id, Code; public uint Kind, Pad; }     // Kind: 1 = exited, 2 = killed

static unsafe class Procs
{
    public static ulong Count;
    static ulong nextId = 1;
    static ulong NextId()
    {
        Mutex* m = Locks.RegMutex();
        Mutex.Acquire(m);
        ulong id = nextId++;
        Mutex.Release(m);
        return id;
    }

    static void Bump(int d)
    {
        Mutex* m = Locks.RegMutex();
        Mutex.Acquire(m);
        if (d > 0) Count++; else Count--;
        Mutex.Release(m);
    }

    // Quota refunds come from other threads (object freed elsewhere, child exit), so they are atomic.
    public static void Refund(Proc* p, ulong pages)
    {
        if (p->Pages >= pages) Cpu.Xadd(&p->Pages, 0UL - pages);
    }


    public const ulong DefaultQuota = 16384;   // 64 MiB: a full 8192-page image + stack + TLS + room for memory objects

    const uint ExitSlots = 8;                  // power of two
    static ExitRec* exits;
    static uint exitNext;

    // Thread context, after Heap.Init and Locks.Init.
    public static bool Init()
    {
        if ((ulong)sizeof(Handle) != Handles.Size) return false;   // channel messages embed a Handle at a fixed layout
        exits = Heap.AllocZero<ExitRec>(ExitSlots);
        return exits != null;
    }

    static void FreeTables(Proc* p)
    {
        if (p->Handles != null) { Heap.Free(p->Handles); p->Handles = null; }
    }

    // Empty address space, no threads yet. Ambient = 1 by default (old test helpers rely on it);
    // Elf.Start overrides it.
    public static Proc* Create()
    {
        if (!Heap.TryAllocZero(out Proc* p)) return null;

        if (!Heap.TryAllocZero(Handles.Max, out p->Handles)) { Heap.Free(p); return null; }

        p->Pml4 = Paging.NewAddressSpace();
        if (p->Pml4 == 0) { FreeTables(p); Heap.Free(p); return null; }
        p->Quota = DefaultQuota;
        p->Ambient = 1;
        p->Id = NextId();
        p->Ref = ProcRefs.New(p);
        if (p->Ref == null) { FreeTables(p); Paging.FreeAddressSpace(p->Pml4); Heap.Free(p); return null; }
        Bump(1);
        if (!Rings.Attach(p)) { Destroy(p); return null; }
        return p;
    }

    // Zeroed frame mapped at va in p's space, owned by p, charged to the quota.
    // exec = false sets NX. Returns its physical address, 0 on failure or over quota.
    public static ulong MapNewX(Proc* p, ulong va, bool write, bool exec)
    {
        if (p->Pages + 1 > p->Quota) return 0;
        ulong f = Pmm.AllocPage();
        if (f == 0) return 0;
        Pmm.Zero(f, 1);
        UserMap flags = UserMap.Owned;
        if (write)
            flags |= UserMap.Write;
        if (exec)
            flags |= UserMap.Exec;

        if (Paging.MapUser(p->Pml4, va, f, flags) != PageResult.Ok)
        {
            Pmm.Free(f, 1);
            return 0;
        }
        Cpu.Xadd(&p->Pages, 1UL);
        return f;
    }

    // Old behaviour (executable), kept so the hand-assembled tests keep working.
    public static ulong MapNew(Proc* p, ulong va, bool write) => MapNewX(p, va, write, true);

    // Thread context. Sched.Reap calls this once the main thread is gone.
    public static void Destroy(Proc* p)
    {
        Rings.Unregister(p);                 // closes every handle (channels, memory objects) - idempotent
        if (Cpu.PmlInUse(p->Pml4)) Sched.Panic("destroying the live address space");
        Paging.FreeAddressSpace(p->Pml4);
        FreeTables(p);
        Record(p);
        Heap.Free(p);
        Bump(-1);
    }

    static void Record(Proc* p)
    {
        ProcRefs.Finish(p);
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