// ProcRef.cs - Phase 8: process handles. A ProcRef outlives its Proc: it carries the exit state, so a
// parent can wait on a child that has already been reaped, and a child can outlive its parent.
// Refs: one for the Proc itself (dropped in Procs.Record), one per KProc handle (including in-flight ones).
// Everything runs under RingMutex.

unsafe struct ProcRef
{
    public ulong Id, Code;
    public uint Kind;               // 0 = running, 1 = exited, 2 = killed
    public uint Refs;
    public Proc* Live;              // null once the process is gone
    public Proc* Waiter;            // process parked in OpWait on this, at most one
}

static unsafe class ProcRefs
{
    public const uint MaxProcs = 32;
    public const ulong DefaultChildQuota = 2048, MinChildQuota = 64;   // pages

    public static ProcRef* New(Proc* p)
    {
        ProcRef* r = (ProcRef*)Heap.AllocZero((ulong)sizeof(ProcRef));
        if (r == null) return null;
        r->Id = p->Id; r->Refs = 1; r->Live = p;
        return r;
    }

    public static void Unref(ProcRef* r)
    {
        if (r->Refs == 0) return;
        if (--r->Refs == 0) Heap.Free(r);
    }

    static void WakeWaiter(ProcRef* r)
    {
        Proc* w = r->Waiter;
        if (w == null) return;
        r->Waiter = null;
        w->WaitSlot = 0;
        Thread* t = w->Main;
        if (t != null) Sched.Complete(&w->Done, t, false, 0);
    }

    // Called from Procs.Record (takes RingMutex itself via Rings.Enter): the process is gone.
    public static void Finish(Proc* p)
    {
        bool took = Rings.Enter();
        ProcRef* r = p->Ref;
        if (r != null)
        {
            r->Kind = p->ExitKind == 0 ? 2u : p->ExitKind;
            r->Code = p->ExitCode;
            r->Live = null;
            WakeWaiter(r);
            p->Ref = null;
            Unref(r);
        }
        Rings.Leave(took);
    }

    // OpWait: 0 = already finished (OpHandleInfo has kind/code), 1 = parked until it finishes.
    public static int DoWait(Proc* p, ulong slot)
    {
        if (p->WaitSlot != 0) return Rings.EBusy;
        Handle* h = Handles.Get(p, slot);
        if (h == null) return Rings.EBadObj;
        if (h->Kind != Handles.KProc) return Rings.EType;
        if ((h->Rights & Handles.RWait) == 0) return Rings.ENoCap;

        ProcRef* r = (ProcRef*)h->Obj;
        if (r->Kind != 0) return 0;
        if (r->Waiter != null) return Rings.EBusy;
        r->Waiter = p;
        p->WaitSlot = (uint)slot + 1;
        return 1;
    }

    // OpKill
    public static int DoKill(Proc* p, ulong slot)
    {
        Handle* h = Handles.Get(p, slot);
        if (h == null) return Rings.EBadObj;
        if (h->Kind != Handles.KProc) return Rings.EType;
        if ((h->Rights & Handles.RKill) == 0) return Rings.ENoCap;

        ProcRef* r = (ProcRef*)h->Obj;
        Proc* t = r->Live;
        if (r->Kind != 0 || t == null) return 0;                    // already gone: success
        if (t == p) return Rings.EInval;                            // use OpExit
        if (t->Main == null || t->Main->State == ThreadState.Dead) return 0;
        Efi.Print("  [kill] proc "); Efi.PrintDec((uint)p->Id); Efi.Print(" killed proc "); Efi.PrintDec((uint)t->Id); Efi.Print("\n");
        Sched.Complete(&t->Done, t->Main, true, 0);
        return 0;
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
        Handle* f = Handles.Get(p, e->A0);
        if (f == null) return Rings.EBadObj;
        if (f->Kind != Handles.KFile) return Rings.EType;
        if ((f->Rights & Handles.RRead) == 0) return Rings.ENoCap;

        ulong alen = e->A2, hcnt = e->A4;
        if (alen == 0 || hcnt > Handles.Max) return Rings.EInval;
        if (alen > 1024) return Rings.E2Big;
        if (Procs.Count >= MaxProcs) return Rings.EQuota;
        ulong q = e->A5 == 0 ? DefaultChildQuota : e->A5;
        if (q < MinChildQuota) return Rings.EInval;
        Efi.Print(" quota "); Efi.PrintDec((uint)p->Quota); Efi.Print("\n");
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

        uint* pslot = stackalloc uint[16];
        uint* pmask = stackalloc uint[16];
        byte* kind = stackalloc byte[16];
        if (hcnt != 0)
        {
            uint* raw = stackalloc uint[32];
            if (!Rings.UserRange(p->Pml4, e->A3, hcnt * 8) || !Rings.CopyIn(p->Pml4, e->A3, (byte*)raw, hcnt * 8))
                return Rings.EFault;
            for (uint i = 0; i < hcnt; i++)
            {
                Handle* h = Handles.Get(p, raw[i * 2]);
                if (h == null) return Rings.EBadObj;
                if ((h->Rights & Handles.RTransfer) == 0) return Rings.ENoCap;
                for (uint j = 0; j < i; j++) if (pslot[j] == raw[i * 2]) return Rings.EInval;   // twice = a moved end would vanish
                pslot[i] = raw[i * 2];
                pmask[i] = raw[i * 2 + 1] == 0 ? 0xFFFFFFFFu : raw[i * 2 + 1];
                kind[i] = 3;
            }
        }

        Handle fh = *f;                                             // the loader reads through its own copy
        Channel* ic = null;
        ulong id = Elf.Build(&fh, strs, off, argc, (uint)alen, null, kind, (uint)hcnt, -1, false, p, pslot, pmask, &ic, q);
        if (id == 0)
        {
            uint er = Elf.Err;
            if (er == 10 || er == 12) return Rings.ENoMem;
            if (er == 13) return Rings.EIo;
            return Rings.EInval;
        }

        Proc* ch = Rings.FindProc(id);                              // still registered: its Unregister waits for our mutex
        if (ch == null || ch->Ref == null) return Rings.EInval;
        Handle* hd = p->Handles + ps;
        hd->Obj = ch->Ref;
        ch->Ref->Refs++;
        hd->Va = 0;
        hd->Rights = Handles.RWait | Handles.RKill | Handles.RTransfer;
        hd->Kind = Handles.KProc;                                   // last
        return ps;
    }
}