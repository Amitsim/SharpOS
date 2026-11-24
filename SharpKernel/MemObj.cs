// MemObj.cs - memory objects. The only way a process gets more memory after launch.
//
// An object is a list of physical frames (not necessarily contiguous). It is created by OpMemCreate,
// mapped by OpMemMap at an address the PROCESS chooses, shared by sending its handle through a channel,
// and freed when the last handle is closed. No sbrk, no kernel-chosen addresses: a user-space allocator
// (malloc) sits on top of this.
//
// Quota: creating an object charges its pages to the creator (Proc.Pages vs Proc.Quota, the same
// counter the ELF loader uses for image + stack). Over quota -> EQuota, and nothing else in the system
// is affected. The charge stays with the object while it lives and is refunded to the creator when the
// object is freed (if the creator is still alive).
//
// Surfaces are memory objects too: contiguous, with W/H set, mapped by the kernel at Surfaces.Va(slot).
//
//   OpMemCreate  A0 = pages (1..8192), A1 = flags (0)                         -> slot
//   OpMemMap     A0 = slot, A1 = va (page aligned, in [MapLow, MapHigh)), A2 = 1 writable / 0 read-only  -> 0
//   OpMemUnmap   A0 = slot                                                    -> 0
//
// Everything here runs under RingMutex (ring worker), or the caller took it.

unsafe struct MemObj
{
    public ulong* Frames;           // Pages physical frame addresses (heap)
    public uint Pages, Refs, W, H, Contig, Mmio;    // Mmio = 1: frames are a device BAR, never freed, not charged
    public ulong OwnerId;
    public void* Dev;                                // Mmio: the Device* holding a ref           // creator's process id, for the quota refund
}

static unsafe class MemObjs
{
    public const ulong MaxPages = 8192;                              // 32 MiB per object
    public const ulong MapLow = 1UL << 41, MapHigh = 1UL << 47;      // where OpMemMap may put things

    // Charges `pages` to p. On failure returns null and sets *err to a negative Rings.E* code.
    public static MemObj* Create(Proc* p, ulong pages, bool contig, int* err)
    {
        if (pages == 0) { *err = Rings.EInval; return null; }
        if (pages > MaxPages) { *err = Rings.E2Big; return null; }
        if (p->Pages + pages > p->Quota) { *err = Rings.EQuota; return null; }

        if (!Heap.TryAllocZero(out MemObj* o)) { *err = Rings.ENoMem; return null; } // zero so W/H/Contig are 0
        if (!Heap.TryAlloc(pages, out o->Frames)) { Heap.Free(o); *err = Rings.ENoMem; return null; }

        if (contig)
        {
            ulong b = Pmm.AllocPages(pages);
            if (b == 0) { Heap.Free(o->Frames); Heap.Free(o); *err = Rings.ENoMem; return null; }
            Pmm.Zero(b, pages);
            for (ulong i = 0; i < pages; i++) o->Frames[i] = b + i * 4096;
            o->Contig = 1;
        }
        else
        {
            for (ulong i = 0; i < pages; i++)
            {
                ulong f = Pmm.AllocPage();
                if (f == 0)
                {
                    for (ulong j = 0; j < i; j++) Pmm.Free(o->Frames[j], 1);
                    Heap.Free(o->Frames); Heap.Free(o);
                    *err = Rings.ENoMem;
                    return null;
                }
                Pmm.Zero(f, 1);
                o->Frames[i] = f;
            }
        }

        o->Pages = (uint)pages;
        o->Refs = 1;
        o->OwnerId = p->Id;
        Cpu.Xadd(&p->Pages, pages);
        return o;
    }

    // RingMutex held. Drops one reference; the last one frees the frames and refunds the creator.
    public static void Unref(MemObj* o)
    {
        if (Cpu.Xadd(&o->Refs, 0xFFFFFFFFu) != 1) return;
        if (o->Mmio != 0)
        {
            Device* dv = (Device*)o->Dev;
            Heap.Free(o->Frames);
            Heap.Free(o);
            Devices.Unref(dv);
            return;
        }

        if (o->Contig != 0) Pmm.Free(o->Frames[0], o->Pages);
        else for (uint i = 0; i < o->Pages; i++) Pmm.Free(o->Frames[i], 1);

        Mutex* rm = Locks.RegMutex();
        Mutex.Acquire(rm);
        Proc* owner = Rings.FindProc(o->OwnerId);       // null if the creator is gone
        if (owner != null) Procs.Refund(owner, o->Pages);
        Mutex.Release(rm);

        Heap.Free(o->Frames);
        Heap.Free(o);
    }

    // Maps every page of o at va (user, NX). All or nothing.
    public static bool MapPages(Proc* p, MemObj* o, ulong va, bool write)
    {
        UserMap fl = write ? UserMap.Write : UserMap.None;
        if (o->Mmio != 0) fl |= UserMap.Uncached;
        for (ulong i = 0; i < o->Pages; i++)
        {
            if (o->Frames[i] == 0) continue;                                   // hole
            if (Paging.MapUser(p->Pml4, va + i * 4096, o->Frames[i], fl) == PageResult.Ok) continue;
            for (ulong j = 0; j < i; j++) Paging.Unmap(p->Pml4, va + j * 4096);   // unmapping a hole is harmless
            return false;
        }
        return true;
    }

    public static void UnmapPages(Proc* p, ulong va, ulong pages)
    {
        for (ulong i = 0; i < pages; i++) Paging.Unmap(p->Pml4, va + i * 4096);
    }

    // ------------------------------------------------------------ ring ops

    public static int DoCreate(Proc* p, ulong pages, ulong flags)
    {
        if (p->Handles == null || flags > 1) return Rings.EInval;
        int slot = Handles.Alloc(p);
        if (slot < 0) return Rings.EBusy;

        int err = 0;
        MemObj* o = Create(p, pages, (flags & 1) != 0, &err);
        if (o == null) return err;

        Handle* h = p->Handles + slot;
        h->Obj = o;
        h->Va = 0;
        h->Rights = Right.Read | Right.Write | Right.Transfer;
        h->Kind = HandleKind.Mem;                                     // last
        return slot;
    }

    public static int DoMap(Proc* p, ulong slot, ulong va, ulong flags)
    {
        if (!Handles.TryGet(p, slot, out Handle* h))
            return Rings.EBadObj;
        if (!h->Is(HandleKind.Mem)) return Rings.EType;
        if (flags > 1) return Rings.EInval;

        MemObj* o = (MemObj*)h->Obj;
        bool write = flags == 1;
        if (!h->Has(write ? (Right.Read | Right.Write) : Right.Read)) return Rings.ENoCap;
        if (h->Va != 0) return Rings.EBusy;                         // one mapping per handle

        ulong len = (ulong)o->Pages * 4096;
        if ((va & 0xFFF) != 0 || va < MapLow || va >= MapHigh || len > MapHigh - va) return Rings.ERange;

        ulong ph = 0, fl = 0;
        for (ulong a = va; a < va + len; a += 4096)                 // nothing may be mapped there already
            if (Paging.Translate(p->Pml4, a, &ph, &fl)) return Rings.EBusy;

        if (!MapPages(p, o, va, write)) return Rings.ENoMem;
        h->Va = va;
        return 0;
    }

    public static int DoUnmap(Proc* p, ulong slot)
    {
        if (!Handles.TryGet(p, slot, out Handle* h))
            return Rings.EBadObj;
        if (!h->Is(HandleKind.Mem)) return Rings.EType;
        if (h->Va == 0) return Rings.EInval;

        MemObj* o = (MemObj*)h->Obj;
        UnmapPages(p, h->Va, o->Pages);
        h->Va = 0;
        return 0;
    }
}