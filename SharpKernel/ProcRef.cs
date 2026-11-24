// ProcRef.cs - process handles. A ProcRef outlives its Proc: it carries the exit state, so a
// parent can wait on a child that has already been reaped, and a child can outlive its parent.
// Refs: one for the Proc itself (dropped in Procs.Record), one per KProc handle (including in-flight ones).
// Everything runs under RingMutex.

unsafe struct ProcRef
{
    public Mutex Mu;                // guards Kind/Code/Waiter
    public ulong Id, Code;
    public uint Kind, Refs;         // Refs is atomic
    public Proc* Live;              // unused now (kill goes through the registry)
    public Proc* Waiter;
}

static unsafe class ProcRefs
{
    public const uint MaxProcs = 32;
    public const ulong DefaultChildQuota = 2048, MinChildQuota = 64;   // pages

    public static ProcRef* New(Proc* p)
    {
        if (!Heap.TryAllocZero(out ProcRef* r)) return null;
        r->Id = p->Id; r->Refs = 1; r->Live = p;
        return r;
    }

    public static void Unref(ProcRef* r)
    {
        if (Cpu.Xadd(&r->Refs, 0xFFFFFFFFu) == 1) Heap.Free(r);
    }

    // A KProc handle is gone. p = its process (null if it was in flight).
    public static void Detach(Proc* p, ProcRef* r)
    {
        if (p != null)
        {
            Mutex.Acquire(&r->Mu);
            if (r->Waiter == p) r->Waiter = null;
            Mutex.Release(&r->Mu);
        }
        Unref(r);
    }

    public static void CancelWait(Proc* p, ProcRef* r)
    {
        Mutex.Acquire(&r->Mu);
        if (r->Waiter == p) r->Waiter = null;
        Mutex.Release(&r->Mu);
    }

    // r->Mu held.
    static void WakeWaiter(ProcRef* r)
    {
        Proc* w = r->Waiter;
        if (w == null) return;
        r->Waiter = null;
        Thread* t = w->Main;
        if (t != null) Sched.WakeClear(&w->Done, t, &w->WaitMask);
        else w->WaitMask = 0;
    }

    // Procs.Record: the process is gone.
    public static void Finish(Proc* p)
    {
        ProcRef* r = p->Ref;
        if (r == null) return;
        p->Ref = null;
        Mutex.Acquire(&r->Mu);
        r->Code = p->ExitCode;                          // Code first: lock-free readers (DoInfo) read Kind first
        r->Kind = p->ExitKind == 0 ? 2u : p->ExitKind;
        r->Live = null;
        WakeWaiter(r);
        Mutex.Release(&r->Mu);
        Unref(r);
    }

    public static int DoWait(Proc* p, ulong slot)
    {
        if (p->WaitSet != 0) return Rings.EBusy;
        if (!Handles.TryGet(p, slot, out Handle* h))
            return Rings.EBadObj;
        if (!h->Is(HandleKind.Process)) return Rings.EType;
        if (!h->Has(Right.Wait)) return Rings.ENoCap;

        ProcRef* r = (ProcRef*)h->Obj;
        int res;
        Mutex.Acquire(&r->Mu);
        if (r->Kind != 0) res = 0;
        else if (r->Waiter != null) res = Rings.EBusy;
        else { r->Waiter = p; p->WaitMask = 1UL << (int)slot; p->WaitSet = p->WaitMask; res = 1; }
        Mutex.Release(&r->Mu);
        return res;
    }

    public static int ArmOrReady(Proc* p, ProcRef* r)
    {
        int res;
        Mutex.Acquire(&r->Mu);
        if (r->Kind != 0) res = 1;
        else if (r->Waiter != null && r->Waiter != p) res = Rings.EBusy;
        else { r->Waiter = p; res = 0; }
        Mutex.Release(&r->Mu);
        return res;
    }

    public static int DoKill(Proc* p, ulong slot)
    {
        if (!Handles.TryGet(p, slot, out Handle* h))
            return Rings.EBadObj;
        if (!h->Is(HandleKind.Process)) return Rings.EType;
        if (!h->Has(Right.Kill)) return Rings.ENoCap;

        ProcRef* r = (ProcRef*)h->Obj;
        int res = 0;
        Mutex* rm = Locks.RegMutex();
        Mutex.Acquire(rm);                              // a registered process cannot be freed while we hold this
        Proc* t = Rings.FindProc(r->Id);
        if (t != null && r->Kind == 0)
        {
            if (t == p) res = Rings.EInval;
            else if (t->Main != null && t->Main->State != ThreadState.Dead)
            {
                Efi.Print("  [kill] proc "); Efi.PrintDec((uint)p->Id); Efi.Print(" killed proc "); Efi.PrintDec((uint)t->Id); Efi.Print("\n");
                Sched.Kill(&t->Done, t->Main);
            }
        }
        Mutex.Release(rm);
        return res;
    }

    // ------------------------------------------------------------ OpSpawn
    //   A0 = file slot (the ELF, needs RRead)
    //   A1 = va of the argument block: NUL-terminated strings back to back, argv[0] first (<= 1024 bytes, <= 16 strings)
    //   A2 = length of that block, including the last NUL
    //   A3 = va of the handle list: A4 entries of { u32 slot, u32 rights mask (0 = keep all) }, child slot i = entry i
    //   A4 = number of entries (<= 16)
    //   A5 = child quota in pages (0 = default 2048)
    //   -> slot of a KProc handle (RWait | RKill | RTransfer)
    // Files, dirs, memory objects and process handles are COPIED, channel ends are MOVED, each needs RTransfer,
    // rights only shrink. The child has no ambient open and no keyboard. All validation happens before anything moves.
    public static int DoSpawn(Proc* p, Sqe* e)
    {
        if (p->Handles == null) return Rings.EInval;
        if (!Handles.TryGet(p, e->A0, out Handle* f))
            return Rings.EBadObj;
        if (!f->Is(HandleKind.File)) return Rings.EType;
        if (!f->Has(Right.Read)) return Rings.ENoCap;

        ulong alen = e->A2, hcnt = e->A4;
        if (alen == 0 || hcnt > Handles.Max) return Rings.EInval;
        if (alen > 1024) return Rings.E2Big;
        if (Procs.Count >= MaxProcs) return Rings.EQuota;
        ulong q = e->A5 == 0 ? DefaultChildQuota : e->A5;
        if (q < MinChildQuota) return Rings.EInval;
        if (p->Pages + q > p->Quota) return Rings.EQuota;
        int ps = Handles.Alloc(p);
        if (ps < 0) return Rings.EBusy;

        byte* strs = stackalloc byte[1024];
        uint* off = stackalloc uint[16];
        if (!Rings.UserRange(p->Pml4, e->A1, alen) || !Rings.CopyIn(p->Pml4, e->A1, strs, alen)) return Rings.EFault;
        if (strs[alen - 1] != 0) return Rings.EInval;

        uint argc = 0;
        bool start = true;
        for (ulong i = 0; i < alen; i++)
        {
            if (start) { if (argc == 16) return Rings.E2Big; off[argc++] = (uint)i; start = false; }
            if (strs[i] == 0) start = true;
        }

        uint* pslot = stackalloc uint[64];
        uint* pmask = stackalloc uint[64];
        byte* kind = stackalloc byte[64];
        if (hcnt != 0)
        {
            uint* raw = stackalloc uint[128];
            if (!Rings.UserRange(p->Pml4, e->A3, hcnt * 8) || !Rings.CopyIn(p->Pml4, e->A3, (byte*)raw, hcnt * 8))
                return Rings.EFault;
            for (uint i = 0; i < hcnt; i++)
            {
                if (!Handles.TryGet(p, raw[i * 2], out Handle* h))
                    return Rings.EBadObj;
                if (!h->Has(Right.Transfer)) return Rings.ENoCap;
                for (uint j = 0; j < i; j++) if (pslot[j] == raw[i * 2]) return Rings.EInval;   // twice = a moved end would vanish
                pslot[i] = raw[i * 2];
                pmask[i] = raw[i * 2 + 1] == 0 ? 0xFFFFFFFFu : raw[i * 2 + 1];
                kind[i] = 3;
            }
        }

                Handle fh = *f;
        ElfLaunch l = default;
        l.Fh = &fh;
        l.Strs = strs;
        l.Off = off;
        l.Argc = argc;
        l.ArgBytes = (uint)alen;
        l.Kinds = kind;
        l.HandleCount = (uint)hcnt;
        l.InputSlot = -1;
        l.Ambient = false;
        l.Parent = p;
        l.ParentSlots = pslot;
        l.ParentMasks = pmask;
        l.Quota = q;

        Channel* ic = null;
        ProcRef* rf = null;
        uint er = 0;
        ulong id = Elf.Build(&l, &ic, &rf, &er);
        if (id == 0)
        {
            if (rf != null) Unref(rf);
            if (er == 10 || er == 12) return Rings.ENoMem;
            if (er == 13) return Rings.EIo;
            return Rings.EInval;
        }

        Handle* hd = p->Handles + ps;
        hd->Obj = rf;                                       // reference taken inside Build, before the child could run
        hd->Va = 0;
        hd->Rights = Right.Wait | Right.Kill | Right.Transfer;
        hd->Kind = HandleKind.Process;                           // last
        return ps;
    }
}
