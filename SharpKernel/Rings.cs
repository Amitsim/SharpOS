// Rings.cs - per-process SQ/CQ rings and the doorbell.
//
// A doorbell is a syscall (see Syscall.cs). The kernel runs the queued ops ON THE CALLING THREAD, in thread
// context, under RingMutex. There is no worker thread: nothing blocks, wakes or switches for a doorbell that
// can be answered at once. Only an op that has to wait parks the caller (OpChanWait / OpWait), and only
// OpSleep / OpYield / OpExit act on the caller after the batch.
//
// Locking: RingMutex covers every op, the process registry and handle teardown (Locks.cs). A thread that is
// inside Doorbell is marked (Sched.BeginKernelOp) so that a kill is deferred until it holds no lock.
unsafe struct Sqe { public uint Op, Flags; public ulong UserData, A0, A1, A2, A3, A4, A5; }   // 64 bytes
unsafe struct Cqe { public ulong UserData; public int Result; public uint Flags; }            // 16 bytes

static unsafe class Rings
{
    public const ulong SysVa = 0x0000010000000000UL;     // PML4 slot 2: same address in every process
    public const ulong StubVa = SysVa;
    public const ulong RingVa = SysVa + 0x1000;          // two pages: +0x1000 and +0x2000
    public const ulong InfoVa = SysVa + 0x3000;          // NOT +0x2000: that is the second ring page (SQ)

    // Operation codes (user-visible, in SQEs).
    public const uint OpNop = 0, OpWrite = 1, OpExit = 2, OpYield = 3, OpSleep = 4,
                      OpChanWait = 5, OpChanWake = 6, OpSurfCreate = 7, OpSurfDestroy = 8, OpPresent = 9,
                      OpOpen = 10, OpRead = 11, OpSeek = 12, OpClose = 13, OpReadDir = 14,
                      OpOpenAt = 15, OpChanSend = 16, OpChanRecv = 17, OpChanCreate = 18,
                      OpMemCreate = 19, OpMemMap = 20, OpMemUnmap = 21, OpHandleInfo = 22, OpSetTls = 23,
                      OpSpawn = 24, OpWait = 25, OpKill = 26, OpInputOpen = 27, OpClear = 28,
                      OpFCreate = 29, OpFWrite = 30, OpFTrunc = 31, OpUnlink = 32,
                      OpDevOpen = 33, OpDevInfo = 34, OpDevBar = 35, OpDevCtl = 36,
                      OpIrqBind = 37, OpIrqAck = 38, OpDmaMap = 39, OpWaitAny = 40,
                      OpDevList = 41, OpDmaUnmap = 42;
    // OpChanWake (6) is obsolete: OpChanSend wakes the receiver itself. It now returns EInval.
    // OpSurfDestroy (8) is OpClose for a surface handle.

    // Error codes
    public const int EInval = -1, EFault = -2, E2Big = -3, EBadObj = -4, ENoMem = -5, ERange = -6, EBusy = -7,
                     ENoVol = -8, EIo = -9, ENoEnt = -10, EType = -11, ENoCap = -12, EClosed = -13,
                     EQuota = -14, EFull = -15,
                     EExist = -16, ENoSpc = -17, ERoFs = -18, ENotEmpty = -19;

    const uint SqEntries = 64, CqEntries = 128;
    const ulong CqOff = 0x100, SqOff = 0x1000;           // inside the 2-page ring area
    const ulong MaxWrite = 4096, Chunk = 128;
    public const ulong UserLow = 1UL << 39, UserTop = 1UL << 47;
    const uint ActNone = 0, ActSleep = 1, ActExit = 2;
    const uint FlYield = 1;

    static ulong* stats;                                   // [0] doorbells, [1] ops
    public static ulong Doorbells => stats == null ? 0 : stats[0];
    public static ulong Ops => stats == null ? 0 : stats[1];
    static ulong stub;                                    // the shared doorbell frame
    static Proc* head;                                    // registry, guarded by RingMutex

    // ------------------------------------------------------------ setup

    public static bool Init()
    {
        if (!Heap.TryAllocZero(2, out stats)) return false;
        stub = Pmm.AllocPage();
        if (stub == 0) return false;
        Pmm.Zero(stub, 1);
        Cpu.Put((byte*)stub, "0F05 C3");                  // syscall ; ret
        Cpu.Put((byte*)stub + 0x10, "89F8 0F05 C3");      // mov eax,edi ; syscall ; ret   -> doorbell(nr) for compiled code
        Cpu.Put((byte*)stub + 0x20, "F390 C3");           // pause ; ret   -> Sys.Barrier()
        if (!Info.Init()) return false;                   // the shared read-only info page
        return true;
    }

    // Called by Procs.Create. Maps stub + rings + info page into p. False leaves p for Procs.Destroy to clean up.
    public static bool Attach(Proc* p)
    {
        ulong r = Pmm.AllocPages(2);
        if (r == 0) return false;
        Pmm.Zero(r, 2);
        if (Paging.MapUser(p->Pml4, RingVa, r, UserMap.Write | UserMap.Owned) != PageResult.Ok) { Pmm.Free(r, 2); return false; }
        if (Paging.MapUser(p->Pml4, RingVa + 0x1000, r + 0x1000, UserMap.Write | UserMap.Owned) != PageResult.Ok)
        { Pmm.Free(r + 0x1000, 1); return false; }        // page 0 is mapped + owned: Destroy frees it
        if (Paging.MapUser(p->Pml4, StubVa, stub, UserMap.Exec) != PageResult.Ok) return false;   // shared, not owned
        if (Paging.MapUser(p->Pml4, InfoVa, Info.Phys, UserMap.None) != PageResult.Ok) return false; // shared, read-only

        p->Ring = r;
        ((uint*)r)[4] = 1;                                // Flags.NEEDS_WAKEUP (reserved for a future polling mode)

        Mutex* m = Locks.RegMutex();
        Mutex.Acquire(m);
        p->NextReg = head; head = p;
        Mutex.Release(m);
        return true;
    }

    // Takes RingMutex (so it waits for an op of p that is still running), then closes every handle:
    // channel ends (waking a parked peer), memory objects (freeing them when this was the last holder).
    // Safe to call twice.
    public static void Unregister(Proc* p)
    {
        Mutex* m = Locks.RegMutex();
        Mutex.Acquire(m);
        if (head == p) head = p->NextReg;
        else for (Proc* q = head; q != null; q = q->NextReg)
            if (q->NextReg == p) { q->NextReg = p->NextReg; break; }
        p->NextReg = null;
        Mutex.Release(m);

        p->WaitSet = 0; p->WaitMask = 0;
        Handles.CloseAll(p);

        if (p->Reserved != 0)
        {
            Mutex.Acquire(m);
            Proc* par = FindProc(p->ParentId);
            if (par != null) Procs.Refund(par, p->Reserved);
            Mutex.Release(m);
            p->Reserved = 0;
        }
    }

    // RingMutex held. A registered process by id, or null (it is gone, or not registered yet).
    public static Proc* FindProc(ulong id)
    {
        for (Proc* q = head; q != null; q = q->NextReg)
            if (q->Id == id) return q;
        return null;
    }

    // RingMutex held. The process that holds an end of channel c, or null.
    public static Proc* HolderOf(Channel* c)
    {
        for (Proc* q = head; q != null; q = q->NextReg)
        {
            if (q->Handles == null) continue;
            for (uint i = 0; i < Handles.Max; i++)
            {
                Handle* h = q->Handles + i;
                if (h->Is(HandleKind.Channel) && h->Obj == (void*)c) return q;
            }
        }
        return null;
    }

    // Thread context. Kills one process (not init). 1 = killed, 0 = gone or already dead.
    public static int KillId(ulong id)
    {
        Mutex* m = Locks.RegMutex();
        Mutex.Acquire(m);
        Proc* p = FindProc(id);
        int r = 0;
        if (p != null && p->Trusted == 0 && p->Main != null && p->Main->State != ThreadState.Dead)
        { Sched.Kill(&p->Done, p->Main); r = 1; }
        Mutex.Release(m);
        return r;
    }

    // Thread context. Kills every process except init. Returns how many.
    public static uint KillAll()
    {
        Mutex* m = Locks.RegMutex();
        Mutex.Acquire(m);
        uint n = 0;
        for (Proc* q = head; q != null; q = q->NextReg)
        {
            if (q->Trusted != 0 || q->Main == null || q->Main->State == ThreadState.Dead) continue;
            Sched.Kill(&q->Done, q->Main);
            n++;
        }
        Mutex.Release(m);
        return n;
    }

    // Test helper: writes SQE idx without publishing it (the app bumps SqTail).
    public static void Prefill(Proc* p, uint idx, uint op, uint flags, ulong user, ulong a0, ulong a1)
    {
        Sqe* e = (Sqe*)(p->Ring + SqOff + (ulong)(idx & (SqEntries - 1)) * 64);
        e->Op = op; e->Flags = flags; e->UserData = user; e->A0 = a0; e->A1 = a1;
    }

    // Same, with four arguments (OpPresent needs them).
    public static void Prefill4(Proc* p, uint idx, uint op, ulong user, ulong a0, ulong a1, ulong a2, ulong a3)
    {
        Sqe* e = (Sqe*)(p->Ring + SqOff + (ulong)(idx & (SqEntries - 1)) * 64);
        e->Op = op; e->Flags = 0; e->UserData = user; e->A0 = a0; e->A1 = a1; e->A2 = a2; e->A3 = a3;
    }

    // ------------------------------------------------------------ doorbell

    // Runs the ops queued by the calling process. RingMutex held. Never takes a lock itself.
    static void RunBatch(Proc* p, uint tail, uint cqHead, uint* action, ulong* sleepTicks, uint* fl)
    {
        Sqe e = default;
        Cqe c = default;

        while (p->SqHeadK != tail)
        {
            if (p->CqTailK - cqHead >= CqEntries) break;      // CQ full: the app must reap it and ring again

            Heap.Copy(&e, (void*)(p->Ring + SqOff + (ulong)(p->SqHeadK & (SqEntries - 1)) * 64), 64);
            p->SqHeadK++;                                     // validate the COPY, never the shared slot
            if (e.Op == OpYield) *fl |= FlYield;

            int res = Execute(p, &e, action, sleepTicks);
            Cpu.Xadd(stats + 1, 1UL);
            if (res < 0)
            {
                Efi.Print("  [ring] proc "); Efi.PrintDec((uint)p->Id);
                Efi.Print(" ud "); Efi.PrintDec((uint)e.UserData);
                Efi.Print(" op "); Efi.PrintDec(e.Op);
                Efi.Print(" rejected: "); Efi.Print(ErrName(res)); Efi.Print("\n");
            }

            c.UserData = e.UserData; c.Result = res; c.Flags = 0;
            Heap.Copy((void*)(p->Ring + CqOff + (ulong)(p->CqTailK & (CqEntries - 1)) * 16), &c, 16);
            p->CqTailK++;

            if (*action == ActExit || p->WaitSet != 0) break;   // nothing after Exit or a parked wait runs
        }
    }

    // Thread context, IF on, on the caller's kernel stack (called from Syscall.Entry).
    // wait: doorbell 0x101 = block while an OpChanWait / OpWait has nothing to report yet;
    //       0x100 = never block for that (the wait is cancelled, the CQE says "parked" as before).
    // Returns 0, or -1 if the process has no ring.
    public static ulong Doorbell(bool wait)
    {
        Thread* t = Sched.Current;
        Proc* p = t->Proc;
        if (p == null || p->Ring == 0) return ~0UL;

        uint* h = (uint*)p->Ring;
        if (p->SqHeadK == h[1]) return 0;                     // nothing queued: no lock, ordinary syscall cost

        if (!Sched.BeginKernelOp(t)) { while (true) Sched.Yield(); }

        uint action = ActNone, fl = 0;
        ulong sleepTicks = 0;
        bool selfKill = false, park = false;

        if (t->KillPending != 0) selfKill = true;
        else
        {
            Cpu.Xadd(stats, 1UL);                             // doorbells
            uint tail = h[1];
            uint cqHead = h[2];

            if (tail - p->SqHeadK > SqEntries)
            {
                Efi.Print("  [ring] proc "); Efi.PrintDec((uint)p->Id); Efi.Print(": corrupt SqTail, killed\n");
                selfKill = true;
            }
            else
            {
                RunBatch(p, tail, cqHead, &action, &sleepTicks, &fl);
                h[0] = p->SqHeadK;
                h[3] = p->CqTailK;
            }
        }

        if (p->WaitSet != 0)
        {
            if (wait && action == ActNone && !selfKill && t->KillPending == 0 && p->WaitMask != 0)
                park = Sched.ParkIf(&p->Done, &p->WaitMask);
            if (park) Sched.Yield();                       // returns once woken or killed
            Channels.Unpark(p);                            // a waker removes only its own registration: drop the others
        }

        // ---- no lock held from here on ----
        if (action == ActExit || selfKill) Sched.Exit();      // never returns (ExitKind 1 = exited, 0 = killed)
        if (Sched.EndKernelOp(t)) { while (true) Sched.Yield(); }   // a kill arrived meanwhile: we are Dead now

        if (action == ActSleep) Sched.SleepMs((uint)sleepTicks);
        else if ((fl & FlYield) != 0) Sched.Yield();
        return 0;
    }

    // ------------------------------------------------------------ ops

    public static string ErrName(int e)
    {
        if (e == EInval) return "bad op or flags";
        if (e == EFault) return "bad user pointer";
        if (e == E2Big) return "too long";
        if (e == EBadObj) return "bad handle slot";
        if (e == ENoMem) return "out of memory";
        if (e == ERange) return "out of range (rectangle outside the surface / seek outside the file / address outside the map area)";
        if (e == EBusy) return "no free slot (or already mapped)";
        if (e == ENoVol) return "no volume mounted (run 'mount')";
        if (e == EIo) return "disk read failed";
        if (e == ENoEnt) return "no such file or directory";
        if (e == EType) return "wrong object type";
        if (e == ENoCap) return "no capability for this operation (not granted)";
        if (e == EClosed) return "peer closed the channel";
        if (e == EQuota) return "over the process memory quota";
        if (e == EFull) return "channel queue full";
        if (e == EExist) return "already exists";
        if (e == ENoSpc) return "no space left on the volume";
        if (e == ERoFs) return "volume is not armed for writing";
        if (e == ENotEmpty) return "directory not empty";
        return "error";
    }

    static int Execute(Proc* p, Sqe* e, uint* action, ulong* sleepTicks)
    {
        if (e->Flags != 0) return EInval;
        if (e->Op == OpNop) return 0;
        if (e->Op == OpWrite) return DoWrite(p, e->A0, e->A1);
        if (e->Op == OpYield) return 0;                   // Doorbell yields once the whole batch is done
        if (e->Op == OpExit)
        {
            p->ExitCode = e->A0; p->ExitKind = 1;
            Efi.Print("  [ring] proc "); Efi.PrintDec((uint)p->Id); Efi.Print(" exit, code ");
            Efi.PrintDec((uint)e->A0); Efi.Print("\n");
            *action = ActExit;
            return 0;
        }
        if (e->Op == OpSleep)
        {
            ulong ms = e->A0 > 60000 ? 60000UL : e->A0;
            if (*action != ActExit) { *action = ActSleep; if (ms > *sleepTicks) *sleepTicks = ms; }
            return 0;
        }
        if (e->Op == OpChanWait) return Channels.Wait(p, e->A0);
        if (e->Op == OpChanWake) return EInval;           // obsolete
        if (e->Op == OpSurfCreate) return Surfaces.CreateLocked(p, e->A0, e->A1);   // returns the slot
        if (e->Op == OpSurfDestroy) return Surfaces.DestroyLocked(p, e->A0);
        if (e->Op == OpPresent) return Surfaces.Present(p, e);
        if (e->Op == OpOpen) return Files.DoOpen(p, e->A0, e->A1, e->A2);
        if (e->Op == OpRead) return Files.DoRead(p, e->A0, e->A1, e->A2);
        if (e->Op == OpSeek) return Files.DoSeek(p, e->A0, (long)e->A1, e->A2);
        if (e->Op == OpClose) return Handles.DoClose(p, e->A0);
        if (e->Op == OpReadDir) return Files.DoReadDir(p, e->A0, e->A1);
        if (e->Op == OpOpenAt) return Files.DoOpenAt(p, e->A0, e->A1, e->A2, e->A3);
        if (e->Op == OpChanSend) return Channels.DoSend(p, e);
        if (e->Op == OpChanRecv) return Channels.DoRecv(p, e->A0, e->A1);
        if (e->Op == OpChanCreate) return Channels.DoCreate(p);
        if (e->Op == OpMemCreate) return MemObjs.DoCreate(p, e->A0, e->A1);
        if (e->Op == OpMemMap) return MemObjs.DoMap(p, e->A0, e->A1, e->A2);
        if (e->Op == OpMemUnmap) return MemObjs.DoUnmap(p, e->A0);
        if (e->Op == OpHandleInfo) return Handles.DoInfo(p, e->A0, e->A1);
        if (e->Op == OpSetTls) return DoSetTls(p, e->A0);
        if (e->Op == OpSpawn) return ProcRefs.DoSpawn(p, e);
        if (e->Op == OpWait) return ProcRefs.DoWait(p, e->A0);
        if (e->Op == OpKill) return ProcRefs.DoKill(p, e->A0);
        if (e->Op == OpInputOpen) return Input.DoOpen(p);
        if (e->Op == OpClear) { Efi.Clear(); return 0; }
        if (e->Op == OpFCreate) return Files.DoFCreate(p, e->A0, e->A1, e->A2, e->A3);
        if (e->Op == OpFWrite) return Files.DoFWrite(p, e->A0, e->A1, e->A2);
        if (e->Op == OpFTrunc) return Files.DoFTrunc(p, e->A0, e->A1);
        if (e->Op == OpUnlink) return Files.DoUnlink(p, e->A0, e->A1, e->A2, e->A3);

        // Device operations (Phase 1)
        if (e->Op == OpDevOpen) return Devices.DoOpen(p, e->A0, e->A1, e->A2);
        if (e->Op == OpDevInfo) return Devices.DoInfo(p, e->A0, e->A1);
        if (e->Op == OpDevBar) return Devices.DoBar(p, e->A0, e->A1);
        if (e->Op == OpDevCtl) return Devices.DoCtl(p, e->A0, e->A1);
        if (e->Op == OpDevList) return Devices.DoList(p, e->A0, e->A1);
        if (e->Op == OpDmaMap) return Devices.DoDma(p, e->A0, e->A1, e->A2, e->A3);
        if (e->Op == OpDmaUnmap) return Devices.DoDmaUnmap(p, e->A0, e->A1);
        if (e->Op == OpWaitAny) return WaitAnyOp.Do(p, e->A0);
        if (e->Op == OpIrqBind) return Devices.DoIrqBind(p, e->A0, e->A1);
        if (e->Op == OpIrqAck) return Irqs.DoAck(p, e->A0);

        return EInval;
    }

    // The process's main thread gets this value in FS_BASE from its next switch-in on. 0 clears it.
    static int DoSetTls(Proc* p, ulong va)
    {
        if (va >= UserTop) return ERange;                 // user addresses only; also keeps it canonical
        Thread* t = p->Main;
        if (t == null) return EInval;
        t->FsBase = va;
        return 0;
    }

    // ------------------------------------------------------------ user memory

    // Every page of [va, va+len) must be mapped with the user bit, inside slot 1..255, no wrap-around.
    public static bool UserRange(ulong pml4, ulong va, ulong len)
    {
        if (va < UserLow || va >= UserTop || len > UserTop - va) return false;
        ulong ph = 0, fl = 0;
        for (ulong a = va & ~0xFFFUL; a < va + len; a += 4096)
            if (!Paging.Translate(pml4, a, &ph, &fl) || (fl & 4) == 0) return false;
        return true;
    }

    public static bool CopyIn(ulong pml4, ulong va, byte* dst, ulong n)
    {
        while (n > 0)
        {
            ulong ph = 0, fl = 0;
            if (!Paging.Translate(pml4, va, &ph, &fl)) return false;     // ph includes the page offset
            ulong k = 4096 - (va & 0xFFF);
            if (k > n) k = n;
            Heap.Copy(dst, (void*)ph, k);
            dst += k; va += k; n -= k;
        }
        return true;
    }

    static int DoWrite(Proc* p, ulong va, ulong len)
    {
        if (len > MaxWrite) return E2Big;
        if (!UserRange(p->Pml4, va, len)) return EFault;

        byte* tmp = stackalloc byte[(int)Chunk];
        char* txt = stackalloc char[(int)Chunk + 1];
        ulong done = 0;
        while (done < len)
        {
            ulong n = len - done;
            if (n > Chunk) n = Chunk;
            if (!CopyIn(p->Pml4, va + done, tmp, n)) return EFault;
            for (ulong i = 0; i < n; i++)
            {
                byte ch = tmp[i];
                txt[i] = (ch == (byte)'\n' || ch == (byte)'\b') ? (char)ch : (ch >= 32 && ch < 127 ? (char)ch : '.');
            }
            txt[n] = '\0';
            Efi.PrintRaw(txt);
            done += n;
        }
        return (int)len;
    }
}