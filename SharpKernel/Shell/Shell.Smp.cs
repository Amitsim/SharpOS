unsafe struct TestCtl { public Mutex M; public ulong Counter, Seq, Done; }
unsafe struct SleepArg { public TestCtl* C; public ulong Ms; }

static unsafe partial class Shell
{
    static string ThreadStateName(uint s)
    {
        if (s == 0) return "ready";
        if (s == 1) return "running";
        if (s == 2) return "blocked";
        if (s == 3) return "sleeping";
        return "dead";
    }

    static void Ps()
    {
        Sched.Reap();
        Efi.Print("  id  state\n");
        ulong id = 0; uint st = 0;
        for (uint i = 0; Sched.Info(i, &id, &st); i++)
        {
            Efi.Print("  "); Efi.PrintDec((uint)id); Efi.Print("   ");
            Efi.Print(ThreadStateName(st));
            if (id == 0) Efi.Print("  (boot/shell)");
            if (id == 1) Efi.Print("  (idle)");
            Efi.Print("\n");
        }
        Efi.Print("  switches "); Efi.PrintDec((uint)Sched.Switches);
        Efi.Print("  created "); Efi.PrintDec((uint)Sched.Created);
        Efi.Print("  ticks "); Efi.PrintDec((uint)Cpu.Ticks); Efi.Print("\n");
        Efi.Print("  doorbells "); Efi.PrintDec((uint)Rings.Doorbells);
        Efi.Print("  ring ops "); Efi.PrintDec((uint)Rings.Ops); Efi.Print("\n");
    }

    static void TestWorker(ulong arg)
    {
        TestCtl* c = (TestCtl*)arg;
        for (int i = 0; i < 2000; i++)
        {
            Mutex.Acquire(&c->M);
            ulong v = c->Counter;
            for (int k = 0; k < 200; k++) Cpu.Pause();   // long critical section: preemption lands inside it
            c->Counter = v + 1;
            Mutex.Release(&c->M);
        }
        Mutex.Acquire(&c->M);
        c->Done++;
        Mutex.Release(&c->M);
    }

    static void TestSleeper(ulong arg)
    {
        SleepArg* a = (SleepArg*)arg;
        Sched.Sleep((uint)a->Ms);
        Mutex.Acquire(&a->C->M);
        a->C->Seq = a->C->Seq * 1000 + a->Ms;            // records the wake-up order
        a->C->Done++;
        Mutex.Release(&a->C->M);
    }

    static void ThreadTest()
    {
        const ulong Workers = 4, Iters = 2000;
        TestCtl* c = (TestCtl*)Heap.AllocZero((ulong)sizeof(TestCtl));
        SleepArg* sa = (SleepArg*)Heap.AllocZero((ulong)sizeof(SleepArg) * 3);
        if (c == null || sa == null) { Efi.Print("  out of memory\n"); return; }

        for (ulong i = 0; i < Workers; i++)
            if (Sched.Create((void*)(delegate*<ulong, void>)&TestWorker, (ulong)c) == null)
            { Efi.Print("  thread create failed\n"); return; }

        sa[0].C = c; sa[0].Ms = 300;
        sa[1].C = c; sa[1].Ms = 100;
        sa[2].C = c; sa[2].Ms = 200;
        for (ulong i = 0; i < 3; i++)
            Sched.Create((void*)(delegate*<ulong, void>)&TestSleeper, (ulong)(sa + i));

        ulong total = Workers + 3;
        for (int w = 0; w < 1000 && c->Done < total; w++) Sched.Sleep(10);   // up to ~10 s
        Sched.Sleep(50);                                                    // let the last thread finish

        bool okCount = c->Counter == Workers * Iters;
        bool okSleep = c->Seq == 100200300UL;
        bool okDone = c->Done == total;

        Efi.Print("  mutex counter : "); Efi.PrintDec((uint)c->Counter);
        Efi.Print(" / "); Efi.PrintDec((uint)(Workers * Iters)); Efi.Print(okCount ? "  OK\n" : "  FAIL\n");
        Efi.Print("  sleep order   : "); Efi.PrintDec((uint)c->Seq);
        Efi.Print(" (want 100200300)"); Efi.Print(okSleep ? "  OK\n" : "  FAIL\n");
        Efi.Print("  threads done  : "); Efi.PrintDec((uint)c->Done); Efi.Print(" / ");
        Efi.PrintDec((uint)total); Efi.Print("\n");

        if (okDone) { Sched.Reap(); Heap.Free(sa); Heap.Free(c); }     // otherwise leak: threads may still use them
        Efi.Print(okCount && okSleep && okDone ? "  threadtest PASS\n" : "  threadtest FAIL\n");
    }

    static void IpiTest()
    {
        PerCpu* pc = Cpu.This();
        Efi.Print("  cpu "); Efi.PrintDec(pc->Id); Efi.Print(" of "); Efi.PrintDec(Cpu.Count);
        Efi.Print(", apic id "); Efi.PrintDec(pc->ApicId); Efi.Print("\n");
        bool gs = pc->Self == pc && Cpu.Table[pc->Id] == pc;
        bool cur = Cpu.CurrentThread() == pc->Current && pc->Current->OnCpu == 1;
        Efi.Print("  GS per-cpu pointer : "); Efi.Print(gs ? "OK\n" : "FAIL\n");
        Efi.Print("  current thread     : "); Efi.Print(cur ? "OK\n" : "FAIL\n");
        Efi.Print("  irq depth in thread: "); Efi.Print(Cpu.IrqDepth == 0 ? "OK\n" : "FAIL\n");
        if (!Apic.Active) { Efi.Print("  (IPIs need APIC mode)\n"); return; }

        ulong r0 = Cpu.ReschedIpis, t0 = Cpu.TlbIpis;
        Apic.SendSelf((byte)Cpu.VecResched);
        Apic.SendSelf((byte)Cpu.VecTlb);
        for (int i = 0; i < 4000000 && (Cpu.ReschedIpis == r0 || Cpu.TlbIpis == t0); i++) Cpu.Pause();
        bool a = Cpu.ReschedIpis >= r0 + 1, b = Cpu.TlbIpis >= t0 + 1;
        Efi.Print("  reschedule IPI     : "); Efi.Print(a ? "OK\n" : "FAIL\n");
        Efi.Print("  TLB IPI            : "); Efi.Print(b ? "OK\n" : "FAIL\n");
        Efi.Print(gs && cur && a && b ? "  ipitest PASS\n" : "  ipitest FAIL\n");
    }

    static void SmpInfo()
    {
        Efi.Print("  cpus online "); Efi.PrintDec(Cpu.Count); Efi.Print(", failed to start "); Efi.PrintDec(Smp.Failed); Efi.Print("\n");
        for (uint i = 0; i < Cpu.Count; i++)
        {
            PerCpu* pc = Cpu.Table[i];
            Thread* t = pc->Current;
            Efi.Print("  cpu "); Efi.PrintDec(i);
            Efi.Print("  apic "); Efi.PrintDec(pc->ApicId);
            Efi.Print("  ticks "); Efi.PrintDec((uint)pc->Ticks);
            Efi.Print("  switches "); Efi.PrintDec((uint)pc->Switches);
            Efi.Print("  running thread "); Efi.PrintDec((uint)t->Id);
            Efi.Print(t->IsIdle != 0 ? " (idle)\n" : "\n");
        }
    }

    unsafe struct TlbCtl { public ulong Va, Old, New, Phase, Saw, Done, Cpu; }

    static void TlbReader(ulong arg)
    {
        TlbCtl* c = (TlbCtl*)arg;
        ulong fl = Cpu.SaveFlags(); Cpu.Cli();
        c->Cpu = Cpu.This()->Id;
        Cpu.RestoreFlags(fl);
        ulong t0 = Cpu.Ticks;
        while (Cpu.Ticks - t0 < 100)
        {
            ulong v = *(ulong*)c->Va;
            if (v == c->Old) c->Phase = 1;                 // the translation is now cached on this CPU
            else if (v == c->New) { c->Saw = 1; break; }
            Cpu.Pause();
        }
        c->Done = 1;
    }

    // A reader thread on (hopefully) another CPU caches a mapping; we then re-point it at a different frame.
    // If the shootdown is missing, the reader keeps seeing the old value until it times out.
    static void TlbTest()
    {
        if (Cpu.Count < 2) { Efi.Print("  needs 2+ cpus\n"); return; }
        const ulong A = 0x0000400000000000UL;
        ulong f1 = Pmm.AllocPage(), f2 = Pmm.AllocPage();
        TlbCtl* c = (TlbCtl*)Heap.AllocZero((ulong)sizeof(TlbCtl));
        if (f1 == 0 || f2 == 0 || c == null) { Efi.Print("  out of memory\n"); return; }

        *(ulong*)f1 = 0x1111111111111111UL;
        *(ulong*)f2 = 0x2222222222222222UL;
        c->Va = A; c->Old = 0x1111111111111111UL; c->New = 0x2222222222222222UL;
        if (Paging.Map(A, f1, PageFlags.Ram) != PageResult.Ok) { Efi.Print("  map failed\n"); return; }

        Sched.Create((void*)(delegate*<ulong, void>)&TlbReader, (ulong)c);
        for (int w = 0; w < 100 && c->Phase == 0; w++) Sched.Sleep(10);
        if (c->Phase == 0) { Efi.Print("  reader never ran: FAIL\n"); return; }

        Paging.Map(A, f2, PageFlags.Ram);                  // present -> present: must shoot every CPU
        for (int w = 0; w < 300 && c->Done == 0; w++) Sched.Sleep(10);

        Efi.Print("  reader ran on cpu "); Efi.PrintDec((uint)c->Cpu);
        Efi.Print(c->Cpu == 0 ? " (the BSP: inconclusive, run again)\n" : "\n");
        Efi.Print(c->Saw != 0 ? "  tlbtest PASS\n" : "  tlbtest FAIL (stale translation)\n");

        if (c->Done != 0) { Paging.Unmap(A); Pmm.Free(f1, 1); Pmm.Free(f2, 1); Heap.Free(c); }   // else leak: the reader may still use them
    }
}