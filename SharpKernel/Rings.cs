// Rings.cs - Phase 4: per-process SQ/CQ rings, the doorbell, the kernel worker.
// maps the read-only info page. 4c: OpChanWait/OpChanWake, parking. 4d: surface ops + OpPresent.
// Single CPU assumed: the doorbell runs with IF=0, so the worker cannot run between "mark work" and
// "block the app". SMP (Phase 8) needs a real wake-up protocol here.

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
                      OpOpen = 10, OpRead = 11, OpSeek = 12, OpClose = 13, OpReadDir = 14;

    // Error codes
    public const int EInval = -1, EFault = -2, E2Big = -3, EBadObj = -4, ENoMem = -5, ERange = -6, EBusy = -7,
                     ENoVol = -8, EIo = -9, ENoEnt = -10, EType = -11;

    const uint SqEntries = 64, CqEntries = 128;
    const ulong CqOff = 0x100, SqOff = 0x1000;           // inside the 2-page ring area
    const ulong MaxWrite = 4096, Chunk = 128;
    public const ulong UserLow = 1UL << 39, UserTop = 1UL << 47;
    const uint ActNone = 0, ActSleep = 1, ActExit = 2;

    public static ulong Doorbells, Ops;
    static uint workPending;                              // guarded by RingQueue()->Guard
    static ulong stub;                                    // the shared doorbell frame
    static Proc* head;                                    // registry, guarded by RingMutex

    // ------------------------------------------------------------ setup

    public static bool Init()
    {
        stub = Pmm.AllocPage();
        if (stub == 0) return false;
        Pmm.Zero(stub, 1);
        Cpu.Put((byte*)stub, "0F05 C3");                  // syscall ; ret
        if (!Info.Init()) return false;                   // 4b: the shared read-only info page
        return true;
    }

    // Called by Procs.Create. Maps stub + rings + info page into p. False leaves p for Procs.Destroy to clean up.
    public static bool Attach(Proc* p)
    {
        ulong r = Pmm.AllocPages(2);
        if (r == 0) return false;
        Pmm.Zero(r, 2);
        if (Paging.MapUser(p->Pml4, RingVa, r, true, true, false) != PageResult.Ok) { Pmm.Free(r, 2); return false; }
        if (Paging.MapUser(p->Pml4, RingVa + 0x1000, r + 0x1000, true, true, false) != PageResult.Ok)
        { Pmm.Free(r + 0x1000, 1); return false; }        // page 0 is mapped + owned: Destroy frees it
        if (Paging.MapUser(p->Pml4, StubVa, stub, false, false) != PageResult.Ok) return false;   // shared, not owned
        if (Paging.MapUser(p->Pml4, InfoVa, Info.Phys, false, false, false) != PageResult.Ok) return false; // shared, read-only

        p->Ring = r;
        ((uint*)r)[4] = 1;                                // Flags.NEEDS_WAKEUP

        Mutex* m = Locks.RingMutex();
        Mutex.Acquire(m);
        p->NextReg = head; head = p;
        Mutex.Release(m);
        return true;
    }

    // Waits for the worker to finish with p (it drains under the same mutex), then drops everything
    // the kernel shares with other processes: channel ends (waking a parked peer) and surfaces.
    // Safe to call twice.
    public static void Unregister(Proc* p)
    {
        Mutex* m = Locks.RingMutex();
        Mutex.Acquire(m);
        if (head == p) head = p->NextReg;
        else for (Proc* q = head; q != null; q = q->NextReg)
            if (q->NextReg == p) { q->NextReg = p->NextReg; break; }
        p->NextReg = null;
        Channels.DetachAll(p);
        Surfaces.DetachAll(p);
        Mutex.Release(m);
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

    // ------------------------------------------------------------ doorbell (interrupt context)

    // No Heap/Pmm/mutexes here. Returns true to force a reschedule.
    public static bool Doorbell(InterruptFrame* f, bool wait)
    {
        Thread* t = Sched.Current;
        Proc* p = t->Proc;
        if (p == null || p->Ring == 0) { f->Rax = 0xFFFFFFFFFFFFFFFFUL; return false; }

        Doorbells++;
        f->Rax = 0;
        uint* h = (uint*)p->Ring;
        if (p->SqHeadK == h[1]) return false;             // hint only: nothing queued, nothing to wait for

        WaitQueue* wq = Locks.RingQueue();
        ulong fl = Lock.Acquire(&wq->Guard);
        workPending = 1;
        Sched.WakeAllLocked(wq);                          // sets NeedResched (we are in interrupt context)
        Lock.Release(&wq->Guard, fl);

        if (wait) { Sched.BlockCurrentIrq(&p->Done); return true; }
        return false;
    }

    // ------------------------------------------------------------ worker (thread context)

    public static void Worker(ulong arg)
    {
        WaitQueue* wq = Locks.RingQueue();
        while (true)
        {
            ulong f = Lock.Acquire(&wq->Guard);
            if (workPending == 0) { Sched.Wait(wq, f); continue; }
            workPending = 0;
            Lock.Release(&wq->Guard, f);

            Mutex* m = Locks.RingMutex();
            Mutex.Acquire(m);
            for (Proc* p = head; p != null; p = p->NextReg) Drain(p);
            Mutex.Release(m);
        }
    }

    static void Drain(Proc* p)
    {
        Thread* app = p->Main;
        if (app == null || app->State == ThreadState.Dead) return;
        if (p->WaitSlot != 0) return;                     // parked in OpChanWait: it cannot have queued anything,
                                                          // and Complete() below would wake it for nothing

        uint* h = (uint*)p->Ring;
        uint tail = h[1];                                 // each shared word is read ONCE
        uint cqHead = h[2];

        if (tail - p->SqHeadK > SqEntries)                // app lied about SqTail
        {
            Efi.Print("  [ring] proc "); Efi.PrintDec((uint)p->Id); Efi.Print(": corrupt SqTail, killed\n");
            Sched.Complete(&p->Done, app, true, 0);
            return;
        }

        uint action = ActNone;
        ulong sleepTicks = 0;
        Sqe e = default;
        Cqe c = default;

        while (p->SqHeadK != tail)
        {
            if (p->CqTailK - cqHead >= CqEntries) break;  // CQ full (or bogus CqHead): leave the rest queued

            Heap.Copy(&e, (void*)(p->Ring + SqOff + (ulong)(p->SqHeadK & (SqEntries - 1)) * 64), 64);
            p->SqHeadK++;                                 // validate the COPY, never the shared slot

            int res = Execute(p, &e, &action, &sleepTicks);
            Ops++;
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

            if (action == ActExit) break;                 // nothing after Exit runs
        }

        h[0] = p->SqHeadK;                                // publish for the app to read
        h[3] = p->CqTailK;

        if (p->WaitSlot != 0)                             // an OpChanWait found nothing to read
        {
            if (action == ActNone && app->State == ThreadState.Blocked) return;   // park: the peer's wake-up (or death) completes it
            p->WaitSlot = 0;                              // app did not block (async doorbell), or exit/sleep wins
        }
        Sched.Complete(&p->Done, app, action == ActExit, action == ActSleep ? sleepTicks : 0);
    }

    public static string ErrName(int e)
    {
        if (e == EInval) return "bad op or flags";
        if (e == EFault) return "bad user pointer";
        if (e == E2Big) return "too long";
        if (e == EBadObj) return "bad channel or surface slot";
        if (e == ENoMem) return "out of memory";
        if (e == ERange) return "out of range (rectangle outside the surface / seek outside the file)";
        if (e == EBusy) return "no free slot";
        if (e == ENoVol) return "no volume mounted (run 'mount')";
        if (e == EIo) return "disk read failed";
        if (e == ENoEnt) return "no such file or directory";
        if (e == EType) return "wrong object type";
        return "error";
    }

    static int Execute(Proc* p, Sqe* e, uint* action, ulong* sleepTicks)
    {
        if (e->Flags != 0) return EInval;
        if (e->Op == OpNop) return 0;
        if (e->Op == OpWrite) return DoWrite(p, e->A0, e->A1);
        if (e->Op == OpYield) return 0;                   // the doorbell already yielded to the worker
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
            ulong ticks = (ms + 9) / 10 + 1;
            if (*action != ActExit) { *action = ActSleep; if (ticks > *sleepTicks) *sleepTicks = ticks; }
            return 0;
        }
        if (e->Op == OpChanWait) return Channels.Wait(p, e->A0);
        if (e->Op == OpChanWake) return Channels.Wake(p, e->A0);
        if (e->Op == OpSurfCreate) return Surfaces.CreateLocked(p, e->A0, e->A1);   // returns the slot
        if (e->Op == OpSurfDestroy) return Surfaces.DestroyLocked(p, e->A0);
        if (e->Op == OpPresent) return Surfaces.Present(p, e);
        if (e->Op == OpOpen) return Files.DoOpen(p, e->A0, e->A1, e->A2);
        if (e->Op == OpRead) return Files.DoRead(p, e->A0, e->A1, e->A2);
        if (e->Op == OpSeek) return Files.DoSeek(p, e->A0, (long)e->A1, e->A2);
        if (e->Op == OpClose) return Files.DoClose(p, e->A0);
        if (e->Op == OpReadDir) return Files.DoReadDir(p, e->A0, e->A1);
        return EInval;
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
                txt[i] = ch == (byte)'\n' ? '\n' : (ch >= 32 && ch < 127 ? (char)ch : '.');
            }
            txt[n] = '\0';
            Efi.PrintRaw(txt);
            done += n;
        }
        return (int)len;
    }
}
