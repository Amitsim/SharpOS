// Stress.cs - Phase 8c: SMP stress and fault-injection commands for the kernel shell.
//
//   stress [secs]   the gate: a burner and a doorbell-storm process per CPU, plus continuous process churn
//                   (create / run a few ms / kill, with an occasional faulting process). Every second it
//                   checks that each CPU's timer is ticking, the ring worker is making progress, the heap
//                   walks clean and dead processes are reaped. At the end it kills everything and compares
//                   heap bytes and free frames against a baseline taken after a warm-up.
//   burn [n]        n processes that spin forever (default: one per CPU)
//   storm [n]       n processes that ring the doorbell in a loop (default: one per CPU)
//   killall         kill every process that is not init
//   faulttest       16 faulting processes while every CPU is busy; counts faults, reports how many hit an AP
//   panictest       load, then a kernel panic. Expect every CPU to halt. Reboot afterwards.
//
// Needs no disk and no user programs: all processes are hand-assembled. Run it from the kernel shell
// (type 'exit' in init first).

static unsafe class Stress
{
    const ulong Code = 0x0000008000000000UL;
    const ulong StackVa = Code + 0x10000;
    const string AsmRing = "0010000000010000";      // RingVa 0x10000001000, little-endian imm64
    const string AsmStub = "0000000000010000";      // StubVa 0x10000000000

    // jmp $
    const string ProgBurn = "EBFE";

    // hlt in ring 3 -> #GP -> the process dies
    const string ProgFault = "F4 EBFE";

    // rdi = ring, r10 = stub
    // L: inc dword [rdi+4]        SqTail++   (the zeroed SQ slots are OpNop)
    //    mov eax,[rdi+12]         CqTail
    //    mov [rdi+8],eax          CqHead = CqTail, so the CQ never fills
    //    mov eax,0x101 ; call r10 doorbell + wait
    //    jmp L                    EB ED = -19
    const string ProgStorm =
        "48BF " + AsmRing + " 49BA " + AsmStub + " " +
        "FF4704 8B470C 894708 B801010000 41FFD2 EBED";

    // ------------------------------------------------------------ helpers

    // Process with code + stack and a running thread. Returns its id, 0 on failure.
    public static ulong Spawn(string prog)
    {
        Proc* p = Procs.Create();
        if (p == null) return 0;
        ulong id = p->Id;                                   // p may be gone once the thread dies
        ulong code = Procs.MapNew(p, Code, false);
        ulong stack = Procs.MapNew(p, StackVa, true);
        if (code == 0 || stack == 0) { Procs.Destroy(p); return 0; }
        Cpu.Put((byte*)code, prog);
        Thread* t = Sched.CreateUserIn(p, Code, StackVa + 4096 - 8, 0);
        if (t == null) { Procs.Destroy(p); return 0; }
        return id;
    }

    static uint ArgNum(char* c, int n, uint def)
    {
        int p = 0;
        ulong v = 0;
        return NvmeShell.Num(c, n, &p, &v) ? (uint)v : def;
    }

    // Waits until every process is gone and reaped.
    static bool Drain(uint ms)
    {
        for (uint w = 0; w < ms / 10; w++)
        {
            Sched.Reap();
            if (Procs.Count == 0) return true;
            Sched.Sleep(10);
        }
        Sched.Reap();
        return Procs.Count == 0;
    }

    static uint Faults(bool apOnly)
    {
        uint s = 0;
        for (uint i = apOnly ? 1u : 0u; i < Cpu.Count; i++) s += Cpu.Table[i]->UserFaults;
        return s;
    }

    // One churn step: 4 short-lived processes, killed after a few ms. Every 256th step one of them faults.
    static void Batch(ulong* ids, uint iter)
    {
        for (uint i = 0; i < 4; i++)
        {
            if (iter % 256 == 255 && i == 0) ids[i] = Spawn(ProgFault);
            else ids[i] = Spawn(ProgBurn);
        }
        Sched.Sleep(1 + (iter * 7) % 25);
        for (uint i = 0; i < 4; i++)
            if (ids[i] != 0) Rings.KillId(ids[i]);
    }

    // Once per second. Returns the number of failed checks.
    static uint Health(ulong* lastT, ulong* lastOps, uint ncpu)
    {
        uint bad = 0;
        for (uint i = 0; i < ncpu; i++)
        {
            ulong t = Cpu.Table[i]->Ticks;
            if (t - lastT[i] < 50)
            {
                Efi.Print("  FAIL cpu "); Efi.PrintDec(i); Efi.Print(": timer stalled, ");
                Efi.PrintDec((uint)(t - lastT[i])); Efi.Print(" ticks in 1 s (want ~100)\n");
                bad++;
            }
            lastT[i] = t;
        }
        ulong ops = Rings.Ops;
        if (ops == *lastOps) { Efi.Print("  FAIL ring worker made no progress\n"); bad++; }
        *lastOps = ops;
        if (!Heap.Check()) { Efi.Print("  FAIL heap walk corrupt\n"); bad++; }
        return bad;
    }

    // ------------------------------------------------------------ dispatch

    public static bool Handle(char* cmd, int n)
    {
        int a = NvmeShell.Arg(cmd, n, "stress");
        if (a >= 0) { StressRun(ArgNum(cmd + a, n - a, 60)); return true; }

        a = NvmeShell.Arg(cmd, n, "burn");
        if (a >= 0) { Load(ArgNum(cmd + a, n - a, Cpu.Count), 0); return true; }

        a = NvmeShell.Arg(cmd, n, "storm");
        if (a >= 0) { Load(0, ArgNum(cmd + a, n - a, Cpu.Count)); return true; }

        a = NvmeShell.Arg(cmd, n, "killall");
        if (a >= 0)
        {
            uint k = Rings.KillAll();
            Efi.Print("  killed "); Efi.PrintDec(k); Efi.Print(" process(es)\n");
            return true;
        }

        a = NvmeShell.Arg(cmd, n, "faulttest");
        if (a >= 0) { FaultTest(); return true; }

        a = NvmeShell.Arg(cmd, n, "panictest");
        if (a >= 0) { PanicTest(); return true; }

        return false;
    }

    static void Load(uint burn, uint storm)
    {
        uint b = 0, s = 0;
        for (uint i = 0; i < burn; i++) if (Spawn(ProgBurn) != 0) b++;
        for (uint i = 0; i < storm; i++) if (Spawn(ProgStorm) != 0) s++;
        Efi.Print("  started "); Efi.PrintDec(b); Efi.Print(" burner(s), ");
        Efi.PrintDec(s); Efi.Print(" storm(s). 'killall' stops them.\n");
    }

    // ------------------------------------------------------------ stress

    static void StressRun(uint secs)
    {
        if (secs == 0 || secs > 3600) secs = 60;
        uint ncpu = Cpu.Count;
        if (!Drain(2000)) { Efi.Print("  processes are still running: 'killall' first\n"); return; }

        Efi.Print("  stress: "); Efi.PrintDec(secs); Efi.Print(" s on "); Efi.PrintDec(ncpu); Efi.Print(" cpu(s)\n");

        ulong* ids = stackalloc ulong[8];
        ulong* lastT = stackalloc ulong[16];

        // Warm-up: lazy allocations and page-table splits happen once and are never undone,
        // so take the baseline only after a first round of churn.
        for (uint i = 0; i < 20; i++) Batch(ids, i);
        if (!Drain(5000)) { Efi.Print("  FAIL warm-up did not drain\n"); return; }
        ulong baseUsed = Heap.Used;
        ulong basePmm = Pmm.FreeFrames + Paging.Tables;     // a split moves a frame into a table, the sum holds

        uint started = 0;
        for (uint i = 0; i < ncpu; i++)
        {
            if (Spawn(ProgBurn) != 0) started++;
            if (Spawn(ProgStorm) != 0) started++;
        }
        Efi.Print("  load: "); Efi.PrintDec(started); Efi.Print(" long-running processes + churn\n");

        for (uint i = 0; i < ncpu; i++) lastT[i] = Cpu.Table[i]->Ticks;
        ulong lastOps = Rings.Ops;
        ulong db0 = Rings.Doorbells, ops0 = Rings.Ops;

        uint bad = 0, iter = 0, sec = 0;
        ulong t0 = Cpu.Ticks;
        ulong end = t0 + (ulong)secs * 100;
        ulong next = t0 + 100;
        while (Cpu.Ticks < end)
        {
            Batch(ids, iter++);
            if (Cpu.Ticks < next) continue;
            next += 100;
            sec++;

            bad += Health(lastT, &lastOps, ncpu);
            if (Procs.Count > 2UL * ncpu + 24)
            {
                Efi.Print("  FAIL "); Efi.PrintDec((uint)Procs.Count); Efi.Print(" processes alive: dead ones are not being reaped\n");
                bad++;
            }
            if (sec % 10 == 0)
            {
                Efi.Print("  t="); Efi.PrintDec(sec); Efi.Print("s churn "); Efi.PrintDec(iter * 4);
                Efi.Print(" ops "); Efi.PrintDec((uint)(Rings.Ops - ops0));
                Efi.Print(" procs "); Efi.PrintDec((uint)Procs.Count);
                Efi.Print(" bad "); Efi.PrintDec(bad); Efi.Print("\n");
            }
        }

        Rings.KillAll();
        bool drained = Drain(10000);
        bool okHeap = Heap.Check() && Heap.Used == baseUsed;
        bool okPmm = Pmm.FreeFrames + Paging.Tables == basePmm;

        Efi.Print("  doorbells "); Efi.PrintDec((uint)(Rings.Doorbells - db0));
        Efi.Print("  ring ops "); Efi.PrintDec((uint)(Rings.Ops - ops0));
        Efi.Print("  user faults "); Efi.PrintDec(Faults(false)); Efi.Print("\n");
        Efi.Print("  all processes gone : "); Efi.Print(drained ? "OK\n" : "FAIL\n");
        Efi.Print("  heap               : "); Efi.Print(okHeap ? "OK" : "FAIL");
        Efi.Print(" (used "); Efi.PrintDec((uint)Heap.Used); Efi.Print(", want "); Efi.PrintDec((uint)baseUsed); Efi.Print(")\n");
        Efi.Print("  frames             : "); Efi.Print(okPmm ? "OK" : "FAIL (leak)");
        Efi.Print(" (free+tables "); Efi.PrintDec((uint)(Pmm.FreeFrames + Paging.Tables));
        Efi.Print(", want "); Efi.PrintDec((uint)basePmm); Efi.Print(")\n");
        Efi.Print(bad == 0 && drained && okHeap && okPmm ? "  stress PASS\n" : "  stress FAIL\n");
    }

    // ------------------------------------------------------------ fault injection

    static void FaultTest()
    {
        if (!Drain(2000)) { Efi.Print("  processes are still running: 'killall' first\n"); return; }
        uint ncpu = Cpu.Count;
        uint f0 = Faults(false), a0 = Faults(true);

        for (uint i = 0; i < ncpu; i++) Spawn(ProgBurn);
        uint started = 0;
        for (uint i = 0; i < 16; i++) if (Spawn(ProgFault) != 0) started++;
        Sched.Sleep(1500);
        Sched.Reap();

        uint faults = Faults(false) - f0, ap = Faults(true) - a0;
        bool okFaults = faults == started;
        bool okAlive = Procs.Count == ncpu;                 // only the burners are left

        Efi.Print("  faults "); Efi.PrintDec(faults); Efi.Print(" of "); Efi.PrintDec(started);
        Efi.Print(okFaults ? "  OK\n" : "  FAIL\n");
        Efi.Print("  faults taken on an AP: "); Efi.PrintDec(ap);
        Efi.Print(ap != 0 || ncpu < 2 ? "\n" : "  (none: inconclusive, run again)\n");
        Efi.Print("  burners still alive : "); Efi.PrintDec((uint)Procs.Count); Efi.Print(" of "); Efi.PrintDec(ncpu);
        Efi.Print(okAlive ? "  OK\n" : "  FAIL\n");

        Rings.KillAll();
        bool drained = Drain(5000);
        Efi.Print("  cleanup             : "); Efi.Print(drained ? "OK\n" : "FAIL\n");
        Efi.Print(okFaults && okAlive && drained ? "  faulttest PASS\n" : "  faulttest FAIL\n");
    }

    // Panic with every CPU busy and the ring worker running. Pass = the panic text appears,
    // the machine does not reboot, and the other CPUs stop (QEMU monitor: 'info cpus' shows halted).
    static void PanicTest()
    {
        Efi.Print("  panictest: load now, kernel panic in 1 s. Every CPU should halt. Reboot afterwards.\n");
        uint ncpu = Cpu.Count;
        for (uint i = 0; i < ncpu; i++) { Spawn(ProgBurn); Spawn(ProgStorm); }
        Sched.Sleep(1000);
        Sched.Panic("panictest (expected)");
    }
}