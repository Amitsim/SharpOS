// HandleTests.cs - kernel-level checks for the object model: per-process handle tables, channels that
// carry handles, memory objects (map / rights / refcount / quota), surfaces as memory objects,
// confinement of ambient authority, hostile slots, and a leak check at the end.
//
// No ring-3 code: two Procs are built without threads and the ring op functions are called directly
// under RingMutex, exactly as the ring worker would. Shell command: handletest
//
// Slot bookkeeping (A = first process, B = second):
//   start      A[0] = pair end 0, B[0] = pair end 1
//   after Move A[1] = kept end of a new channel, B[1] = the moved end of it

static unsafe class HandleTests
{
    const ulong D = 0x0000008000001000UL;           // one RW data page in each test process
    static uint fails, checks;
    static Proc* A;
    static Proc* B;
    static ulong DA, DB;                            // kernel view of each process's data page
    static ulong baseline;                          // A.Pages before any memory object exists

    public static bool Dispatch(char* cmd, int n)
    {
        int a = NvmeShell.Arg(cmd, n, "handletest");
        if (a < 0) return false;
        Run();
        return true;
    }

    // ------------------------------------------------------------ reporting

    static void PrintInt(int v)
    {
        if (v < 0) { Efi.Print("-"); Efi.PrintDec((uint)(-v)); }
        else Efi.PrintDec((uint)v);
    }

    static void Check(string name, bool ok)
    {
        checks++;
        if (ok) return;
        fails++;
        Efi.Print("  FAIL: "); Efi.Print(name); Efi.Print("\n");
    }

    static void Expect(string name, int got, int want)
    {
        checks++;
        if (got == want) return;
        fails++;
        Efi.Print("  FAIL: "); Efi.Print(name);
        Efi.Print(" (got "); PrintInt(got); Efi.Print(", want "); PrintInt(want); Efi.Print(")\n");
    }

    static void Section(string name)
    {
        Efi.Print("  - "); Efi.Print(name); Efi.Print("\n");
    }

    // Physical address behind a user va of p (0 if unmapped). Includes the page offset.
    static ulong Phys(Proc* p, ulong va, ulong* flags)
    {
        ulong ph = 0, fl = 0;
        if (!Paging.Translate(p->Pml4, va, &ph, &fl)) return 0;
        if (flags != null) *flags = fl;
        return ph;
    }

    // SQE for OpChanSend: no payload unless len > 0, handle slot hs (>= 16 = none), rights mask.
    static Sqe Send(ulong slot, ulong payloadVa, ulong len, ulong type, ulong hs, ulong mask)
    {
        Sqe e = default;
        e.A0 = slot; e.A1 = payloadVa; e.A2 = len; e.A3 = type; e.A4 = hs; e.A5 = mask;
        return e;
    }

    // ------------------------------------------------------------ driver

    static void Run()
    {
        fails = 0; checks = 0;
        ulong fr0 = Pmm.FreeFrames, hu0 = Heap.Used, pc0 = Procs.Count;

        A = Procs.Create();
        B = Procs.Create();
        if (A == null || B == null)
        {
            Efi.Print("  out of memory\n");
            if (A != null) Procs.Destroy(A);
            if (B != null) Procs.Destroy(B);
            return;
        }

        DA = Procs.MapNew(A, D, true);
        DB = Procs.MapNew(B, D, true);
        Handle h0 = default, h1 = default;
        if (DA == 0 || DB == 0 || !Channels.CreatePair(&h0, &h1))
        {
            Efi.Print("  setup failed\n");
            Procs.Destroy(A); Procs.Destroy(B);
            return;
        }
        A->Handles[0] = h0;
        B->Handles[0] = h1;
        baseline = A->Pages;

        Mutex* m = Locks.RingMutex();
        Mutex.Acquire(m);

        Section("channel queue limits"); QueueLimits();
        Section("memory objects: share + rights"); MemoryShare();
        Section("channel end moves"); ChannelMove();
        Section("surfaces are memory objects"); Surface();
        Section("authority + table limits"); Authority();
 Section("process handles");               ProcessHandles();
        Section("closing + hostile slots"); ClosingAndHostile();

        Mutex.Release(m);

        Procs.Destroy(A);
        Procs.Destroy(B);
        Check("no frame leak", Pmm.FreeFrames == fr0);
        Check("no heap leak", Heap.Used == hu0);
        Check("process count back", Procs.Count == pc0);

        Efi.Print("  "); Efi.PrintDec(checks); Efi.Print(" checks, "); Efi.PrintDec(fails); Efi.Print(" failed\n");
        Efi.Print(fails == 0 ? "  handletest PASS\n" : "  handletest FAIL\n");
    }

    // ------------------------------------------------------------ sections

    // 16 messages fit, the 17th is EFull, the receiver drains exactly 16.
    static void QueueLimits()
    {
        Sqe e = Send(0, 0, 0, 1, 16, 0);
        uint sent = 0;
        for (int i = 0; i < 16; i++) if (Channels.DoSend(A, &e) == 0) sent++;
        Expect("16 sends fit", (int)sent, 16);
        Expect("17th send is EFull", Channels.DoSend(A, &e), Rings.EFull);

        uint got = 0;
        for (int i = 0; i < 16; i++) if (Channels.DoRecv(B, 0, D + 0x100) == 1) got++;
        Expect("16 recvs", (int)got, 16);
        Expect("queue empty", Channels.DoRecv(B, 0, D + 0x100), 0);
    }

    // Create, map, send with reduced rights, verify shared frames, refcount, refund.
    static void MemoryShare()
    {
        Expect("mem create slot", MemObjs.DoCreate(A, 4, 0), 1);
        Expect("map in A", MemObjs.DoMap(A, 1, MemObjs.MapLow, 1), 0);

        for (uint i = 0; i < 4; i++)
        {
            byte* pg = (byte*)Phys(A, MemObjs.MapLow + i * 4096UL, null);
            if (pg == null) { Check("A mapping present", false); continue; }
            pg[0] = (byte)(0xA0 + i);
            pg[4095] = 0x5A;
        }

        Expect("second object slot", MemObjs.DoCreate(A, 1, 0), 2);
        Expect("map below MapLow", MemObjs.DoMap(A, 2, 0x1000, 1), Rings.ERange);
        Expect("map overlapping", MemObjs.DoMap(A, 2, MemObjs.MapLow, 1), Rings.EBusy);
        Expect("bad map flags", MemObjs.DoMap(A, 2, MemObjs.MapLow + 0x100000, 2), Rings.EInval);
        Expect("unmap never-mapped", MemObjs.DoUnmap(A, 2), Rings.EInval);
        Expect("close throwaway", Handles.DoClose(A, 2), 0);
        Expect("object too big", MemObjs.DoCreate(A, 9000, 0), Rings.E2Big);
        Expect("zero pages", MemObjs.DoCreate(A, 0, 0), Rings.EInval);
        Expect("reserved create flags", MemObjs.DoCreate(A, 1, 1), Rings.EInval);

        ulong q = A->Quota;
        A->Quota = A->Pages + 2;
        Expect("over quota (memory object)", MemObjs.DoCreate(A, 8, 0), Rings.EQuota);
        A->Quota = A->Pages;
        Check("over quota (MapNew)", Procs.MapNew(A, D + 0x1000, true) == 0);
        A->Quota = q;

        byte* pa = (byte*)DA;
        pa[0] = (byte)'p'; pa[1] = (byte)'i'; pa[2] = (byte)'n'; pa[3] = (byte)'g';
        Sqe e = Send(0, D, 4, 7, 1, Handles.RRead | Handles.RTransfer);
        Expect("send mem handle", Channels.DoSend(A, &e), 0);
        MemObj* o = (MemObj*)A->Handles[1].Obj;
        Check("refs = 2 while in flight", o->Refs == 2);

        Expect("recv", Channels.DoRecv(B, 0, D + 0x100), 1);
        byte* rec = (byte*)(DB + 0x100);
        uint ns = *(uint*)(rec + 8);
        Check("type 7", *(uint*)rec == 7);
        Check("len 4", *(uint*)(rec + 4) == 4);
        Check("payload", rec[16] == (byte)'p' && rec[17] == (byte)'i' && rec[18] == (byte)'n' && rec[19] == (byte)'g');
        Check("handle slot valid", ns < Handles.Max);

        Expect("info", Handles.DoInfo(B, ns, D + 0x200), 0);
        uint* info = (uint*)(DB + 0x200);
        Check("info kind = mem", info[0] == Handles.KMem);
        Check("info rights = R|T", info[1] == (Handles.RRead | Handles.RTransfer));
        Check("info pages = 4", info[2] == 4);

        Expect("write map refused", MemObjs.DoMap(B, ns, MemObjs.MapLow, 1), Rings.ENoCap);
        Expect("read-only map", MemObjs.DoMap(B, ns, MemObjs.MapLow, 0), 0);
        Expect("second map of one handle", MemObjs.DoMap(B, ns, MemObjs.MapLow + 0x100000, 0), Rings.EBusy);

        for (uint i = 0; i < 4; i++)
        {
            ulong fa = 0, fb = 0;
            ulong pha = Phys(A, MemObjs.MapLow + i * 4096UL, &fa);
            ulong phb = Phys(B, MemObjs.MapLow + i * 4096UL, &fb);
            Check("same frame in both", pha != 0 && pha == phb);
            Check("A writable", (fa & 2) != 0);
            Check("B read-only", (fb & 2) == 0);
            Check("B sees A's pattern", phb != 0 && ((byte*)phb)[0] == (byte)(0xA0 + i) && ((byte*)phb)[4095] == 0x5A);
        }

        Expect("A closes its handle", Handles.DoClose(A, 1), 0);
        Check("refs = 1", o->Refs == 1);
        byte* still = (byte*)Phys(B, MemObjs.MapLow, null);
        Check("B still reads after A closed", still != null && still[0] == 0xA0);
        Expect("B closes (last ref)", Handles.DoClose(B, ns), 0);
        Check("B mapping gone", Phys(B, MemObjs.MapLow, null) == 0);
        Check("quota refunded to A", A->Pages == baseline);
    }

    // A channel end is MOVED through a channel; both sides can talk afterwards.
    static void ChannelMove()
    {
        Expect("new channel slots", Channels.DoCreate(A), 1 | (2 << 16));
        Sqe e = Send(0, 0, 0, 8, 2, 0);                              // send end 1 (slot 2) to B
        Expect("send channel end", Channels.DoSend(A, &e), 0);
        Check("sender's slot emptied", A->Handles[2].Kind == Handles.KNone);

        Expect("recv channel end", Channels.DoRecv(B, 0, D + 0x100), 1);
        uint ns = *(uint*)(DB + 0x108);
        Check("B holds side 1", ns == 1 && B->Handles[ns].Kind == Handles.KChan && B->Handles[ns].Side == 1);

        byte* pb = (byte*)DB;
        pb[0] = (byte)'p'; pb[1] = (byte)'o'; pb[2] = (byte)'n'; pb[3] = (byte)'g';
        e = Send(ns, D, 4, 9, 16, 0);
        Expect("send on moved end", Channels.DoSend(B, &e), 0);
        Expect("recv on kept end", Channels.DoRecv(A, 1, D + 0x100), 1);
        byte* r = (byte*)(DA + 0x100);
        Check("reply type 9", *(uint*)r == 9);
        Check("reply payload", r[16] == (byte)'p' && r[17] == (byte)'o' && r[18] == (byte)'n' && r[19] == (byte)'g');
    }

    // A surface is a contiguous memory object with W x H, mapped by the kernel at Va(slot).
    static void Surface()
    {
        int s = Surfaces.CreateLocked(A, 16, 16);
        Expect("surface slot", s, 2);
        Check("surface mapped at Va(slot)", s >= 0 && Phys(A, Surfaces.Va((uint)s), null) != 0);
        Check("quota charged", A->Pages == baseline + 1);

        Expect("info", Handles.DoInfo(A, (ulong)s, D + 0x200), 0);
        uint* info = (uint*)(DA + 0x200);
        Check("info is mem", info[0] == Handles.KMem);
        Check("info W|H<<16", info[3] == (16u | (16u << 16)));

        int plain = MemObjs.DoCreate(A, 1, 0);
        Expect("plain object slot", plain, 3);
        Expect("destroy on a non-surface", Surfaces.DestroyLocked(A, 3), Rings.EType);
        Expect("destroy surface", Surfaces.DestroyLocked(A, 2), 0);
        Check("surface unmapped", Phys(A, Surfaces.Va(2), null) == 0);
        Expect("close plain object", Handles.DoClose(A, 3), 0);
        Check("quota back", A->Pages == baseline);
        Expect("bad size", Surfaces.CreateLocked(A, 0, 10), Rings.EInval);
        Expect("too wide", Surfaces.CreateLocked(A, 5000, 10), Rings.EInval);
    }

    // No ambient open without permission, wrong handle kinds, missing RTransfer, full tables.
    static void Authority()
    {
        A->Ambient = 0;
        Expect("OpOpen without ambient", Files.DoOpen(A, D, 1, 0), Rings.ENoCap);
        A->Ambient = 1;

        Expect("mem object slot", MemObjs.DoCreate(A, 1, 0), 2);
        Expect("OpOpenAt on a memory handle", Files.DoOpenAt(A, 2, D, 1, 0), Rings.EType);
        Expect("OpRead on a memory handle", Files.DoRead(A, 2, D, 1), Rings.EType);

        A->Handles[2].Rights = Handles.RRead | Handles.RWrite;       // strip RTransfer
        Sqe e = Send(0, 0, 0, 1, 2, 0);
        Expect("send without RTransfer", Channels.DoSend(A, &e), Rings.ENoCap);
        e = Send(0, 0, 0, 1, 0, 0);                                  // an end of this very channel
        Expect("send own channel end through itself", Channels.DoSend(A, &e), Rings.EInval);
        e = Send(0, 0, 0, 1, 77, 0);                                 // 77 >= Max means no handle: plain send works
        Expect("handle slot >= Max means none", Channels.DoSend(A, &e), 0);
        Expect("receiver gets it", Channels.DoRecv(B, 0, D + 0x100), 1);
        Check("no handle attached", *(uint*)(DB + 0x108) == 0xFFFFFFFFu);
        Expect("close mem", Handles.DoClose(A, 2), 0);

        uint made = 0;
        for (int i = 0; i < 20; i++) if (MemObjs.DoCreate(A, 1, 0) >= 0) made++;
        Expect("fill the handle table", (int)made, (int)(Handles.Max - 2));
        Expect("table full -> EBusy", MemObjs.DoCreate(A, 1, 0), Rings.EBusy);
        Expect("channel create needs 2 free slots", Channels.DoCreate(A), Rings.EBusy);
        for (uint i = 2; i < Handles.Max; i++) Handles.DoClose(A, i);
        Check("quota back after table test", A->Pages == baseline);
    }

    // Peer close is visible as EClosed on both recv and send; bad slots are rejected.
    static void ClosingAndHostile()
    {
        Sqe e = Send(1, 0, 0, 1, 16, 0);                             // B's moved end is B[1]
        Expect("A closes kept end", Handles.DoClose(A, 1), 0);
        Expect("recv after peer closed", Channels.DoRecv(B, 1, D + 0x100), Rings.EClosed);
        Expect("send after peer closed", Channels.DoSend(B, &e), Rings.EClosed);
        Expect("A closes pair end", Handles.DoClose(A, 0), 0);
        Expect("pair: recv after close", Channels.DoRecv(B, 0, D + 0x100), Rings.EClosed);

        Expect("close empty slot", Handles.DoClose(A, 15), Rings.EBadObj);
        Expect("close slot out of range", Handles.DoClose(A, 99), Rings.EBadObj);
        Expect("recv on empty slot", Channels.DoRecv(A, 5, D + 0x100), Rings.EBadObj);
        Expect("map on a channel handle", MemObjs.DoMap(B, 0, MemObjs.MapLow, 0), Rings.EType);
        Expect("recv with bad buffer", Channels.DoRecv(B, 0, 0x1000), Rings.EClosed);   // closed is reported first
    }

    // A waits for a child that has no thread. Destroying the child (with RingMutex held, as Reap would
    // from the worker) must release the waiter and leave the exit state readable through the handle.
    static void ProcessHandles()
    {
        Proc* c = Procs.Create();
        if (c == null) { Check("child created", false); return; }

        int slot = Handles.Alloc(B);
        Handle* h = B->Handles + slot;
        h->Obj = c->Ref;
        c->Ref->Refs++;
        h->Rights = Handles.RWait | Handles.RKill | Handles.RTransfer;
        h->Kind = Handles.KProc;

        Expect("wait on a running child parks", ProcRefs.DoWait(B, (ulong)slot), 1);
        Expect("second wait while parked", ProcRefs.DoWait(B, (ulong)slot), Rings.EBusy);
        Expect("kill a child without a thread", ProcRefs.DoKill(B, (ulong)slot), 0);

        Procs.Destroy(c);                                           // killed: ExitKind stays 0 -> Kind 2
        Check("waiter released", B->WaitSlot == 0);
        Expect("wait after exit", ProcRefs.DoWait(B, (ulong)slot), 0);

        Expect("info", Handles.DoInfo(B, (ulong)slot, D + 0x200), 0);
        uint* info = (uint*)(DB + 0x200);
        Check("info kind = proc", info[0] == Handles.KProc);
        Check("state = killed", info[2] == 2);

        Handles.Get(B, (ulong)slot)->Rights = Handles.RRead;        // no RWait
        Expect("wait without RWait", ProcRefs.DoWait(B, (ulong)slot), Rings.ENoCap);
        Expect("wait on a channel handle", ProcRefs.DoWait(B, 0), Rings.EType);

        Sqe spawnE0 = default;
        Expect("spawn from a non-file", ProcRefs.DoSpawn(B, &spawnE0), Rings.EType);
        Expect("close proc handle", Handles.DoClose(B, (ulong)slot), 0);   // last ref: ProcRef freed (heap check at the end)
    }
}