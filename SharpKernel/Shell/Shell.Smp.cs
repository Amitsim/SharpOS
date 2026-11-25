using System.Runtime.InteropServices;
using SharpKernel.Abi;
using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Ipc;
using SharpKernel.Memory;
using SharpKernel.Processes;
using SharpKernel.Synchronization;

[StructLayout(LayoutKind.Sequential)]
internal struct ThreadTestControl
{
    public Mutex Lock;
    public ulong Counter;
    public ulong Sequence;
    public ulong DoneCount;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ThreadSleepArgs
{
    public ThreadTestControl* Control;
    public ulong Milliseconds;
}

[StructLayout(LayoutKind.Sequential)]
internal struct TlbTestControl
{
    public ulong VirtualAddr;
    public ulong OldValue;
    public ulong NewValue;
    public ulong Phase;
    public ulong SawNew;
    public ulong Done;
    public ulong CpuId;
}

public static unsafe partial class Shell
{
    private static string GetThreadStateName(ThreadState state) => state switch
    {
        ThreadState.Ready => "ready",
        ThreadState.Running => "running",
        ThreadState.Blocked => "blocked",
        ThreadState.Sleeping => "sleeping",
        _ => "dead",
    };

    private static void PrintThreadList()
    {
        Scheduler.Reap();
        KernelConsole.Write("  id  state\n");

        for (uint i = 0; Scheduler.TryGetInfo(i, out ulong id, out ThreadState state); i++)
        {
            KernelConsole.Write("  "); KernelConsole.WriteDecimal((uint)id);
            KernelConsole.Write("   "); KernelConsole.Write(GetThreadStateName(state));
            if (id == 0) KernelConsole.Write("  (boot/shell)");
            if (id == 1) KernelConsole.Write("  (idle)");
            KernelConsole.Write("\n");
        }

        KernelConsole.Write("  switches "); KernelConsole.WriteDecimal((uint)Scheduler.Switches);
        KernelConsole.Write("  created "); KernelConsole.WriteDecimal((uint)Scheduler.CreatedCount);
        KernelConsole.Write("  ticks "); KernelConsole.WriteDecimal((uint)Processor.Ticks); KernelConsole.Write("\n");
        KernelConsole.Write("  doorbells "); KernelConsole.WriteDecimal((uint)RingDispatcher.TotalDoorbells);
        KernelConsole.Write("  ring ops "); KernelConsole.WriteDecimal((uint)RingDispatcher.TotalOperations); KernelConsole.Write("\n");
    }

    private static void ThreadWorkerProc(ulong arg)
    {
        var ctl = (ThreadTestControl*)arg;
        for (int i = 0; i < 2000; i++)
        {
            using (Mutex.Enter(&ctl->Lock))
            {
                ulong v = ctl->Counter;
                for (int k = 0; k < 200; k++) Processor.Pause();
                ctl->Counter = v + 1;
            }
        }

        using (Mutex.Enter(&ctl->Lock))
        {
            ctl->DoneCount++;
        }
    }

    private static void ThreadSleeperProc(ulong arg)
    {
        var args = (ThreadSleepArgs*)arg;
        Scheduler.Sleep((uint)args->Milliseconds);

        using (Mutex.Enter(&args->Control->Lock))
        {
            args->Control->Sequence = args->Control->Sequence * 1000 + args->Milliseconds;
            args->Control->DoneCount++;
        }
    }

    private static void RunThreadTest()
    {
        const ulong Workers = 4, Iterations = 2000;
        var ctl = KernelHeap.AllocateZeroed<ThreadTestControl>();
        var sleepers = KernelHeap.AllocateZeroed<ThreadSleepArgs>(3);
        if (ctl == null || sleepers == null)
        {
            KernelConsole.Write("  out of memory\n");
            return;
        }

        for (ulong i = 0; i < Workers; i++)
        {
            if (Scheduler.Create((void*)(delegate*<ulong, void>)&ThreadWorkerProc, (ulong)ctl) == null)
            {
                KernelConsole.Write("  thread create failed\n");
                return;
            }
        }

        sleepers[0] = new ThreadSleepArgs { Control = ctl, Milliseconds = 300 };
        sleepers[1] = new ThreadSleepArgs { Control = ctl, Milliseconds = 100 };
        sleepers[2] = new ThreadSleepArgs { Control = ctl, Milliseconds = 200 };

        for (ulong i = 0; i < 3; i++)
        {
            Scheduler.Create((void*)(delegate*<ulong, void>)&ThreadSleeperProc, (ulong)(sleepers + i));
        }

        ulong total = Workers + 3;
        for (int wait = 0; wait < 1000 && ctl->DoneCount < total; wait++)
        {
            Scheduler.Sleep(10);
        }
        Scheduler.Sleep(50);

        bool okCount = ctl->Counter == Workers * Iterations;
        bool okSleep = ctl->Sequence == 100200300UL;
        bool okDone = ctl->DoneCount == total;

        KernelConsole.Write("  mutex counter : "); KernelConsole.WriteDecimal((uint)ctl->Counter);
        KernelConsole.Write(" / "); KernelConsole.WriteDecimal((uint)(Workers * Iterations));
        KernelConsole.Write(okCount ? "  OK\n" : "  FAIL\n");

        KernelConsole.Write("  sleep order   : "); KernelConsole.WriteDecimal((uint)ctl->Sequence);
        KernelConsole.Write(" (want 100200300)"); KernelConsole.Write(okSleep ? "  OK\n" : "  FAIL\n");

        KernelConsole.Write("  threads done  : "); KernelConsole.WriteDecimal((uint)ctl->DoneCount);
        KernelConsole.Write(" / "); KernelConsole.WriteDecimal((uint)total); KernelConsole.Write("\n");

        if (okDone)
        {
            Scheduler.Reap();
            KernelHeap.Free(sleepers);
            KernelHeap.Free(ctl);
        }

        KernelConsole.Write(okCount && okSleep && okDone ? "  threadtest PASS\n" : "  threadtest FAIL\n");
    }

    private static void RunIpiTest()
    {
        PerCpu* cpu = Processor.Current;
        KernelConsole.Write("  cpu "); KernelConsole.WriteDecimal(cpu->Id);
        KernelConsole.Write(" of "); KernelConsole.WriteDecimal(Processor.Count);
        KernelConsole.Write(", apic id "); KernelConsole.WriteDecimal(cpu->ApicId); KernelConsole.Write("\n");

        bool gsOk = cpu->Self == cpu && Processor.Table[cpu->Id] == cpu;
        bool curOk = Processor.CurrentThread == cpu->Current && cpu->Current->OnCpu == 1;
        bool depthOk = Processor.IrqDepth == 0;

        KernelConsole.Write("  GS per-cpu pointer : "); KernelConsole.Write(gsOk ? "OK\n" : "FAIL\n");
        KernelConsole.Write("  current thread     : "); KernelConsole.Write(curOk ? "OK\n" : "FAIL\n");
        KernelConsole.Write("  irq depth in thread: "); KernelConsole.Write(depthOk ? "OK\n" : "FAIL\n");

        if (!LocalApic.IsActive)
        {
            KernelConsole.Write("  (IPIs need APIC mode)\n");
            return;
        }

        ulong r0 = Processor.RescheduleIpis;
        ulong t0 = Processor.TlbIpis;
        LocalApic.SendToSelf((byte)Processor.RescheduleVector);
        LocalApic.SendToSelf((byte)Processor.TlbShootdownVector);

        for (int i = 0; i < 4_000_000 && (Processor.RescheduleIpis == r0 || Processor.TlbIpis == t0); i++)
        {
            Processor.Pause();
        }

        bool reschedOk = Processor.RescheduleIpis >= r0 + 1;
        bool tlbOk = Processor.TlbIpis >= t0 + 1;
        KernelConsole.Write("  reschedule IPI     : "); KernelConsole.Write(reschedOk ? "OK\n" : "FAIL\n");
        KernelConsole.Write("  TLB IPI            : "); KernelConsole.Write(tlbOk ? "OK\n" : "FAIL\n");
        KernelConsole.Write(gsOk && curOk && reschedOk && tlbOk ? "  ipitest PASS\n" : "  ipitest FAIL\n");
    }

    private static void PrintSmpInfo()
    {
        KernelConsole.Write("  cpus online "); KernelConsole.WriteDecimal(Processor.Count);
        KernelConsole.Write(", failed to start "); KernelConsole.WriteDecimal(Smp.FailedCount); KernelConsole.Write("\n");

        for (uint i = 0; i < Processor.Count; i++)
        {
            PerCpu* cpu = Processor.Table[i];
            Thread* t = cpu->Current;
            KernelConsole.Write("  cpu "); KernelConsole.WriteDecimal(i);
            KernelConsole.Write("  apic "); KernelConsole.WriteDecimal(cpu->ApicId);
            KernelConsole.Write("  ticks "); KernelConsole.WriteDecimal((uint)cpu->Ticks);
            KernelConsole.Write("  switches "); KernelConsole.WriteDecimal((uint)cpu->Switches);
            KernelConsole.Write("  running thread "); KernelConsole.WriteDecimal((uint)t->Id);
            KernelConsole.Write(t->IsIdle != 0 ? " (idle)\n" : "\n");
        }
    }

    private static void TlbReaderProc(ulong arg)
    {
        var ctl = (TlbTestControl*)arg;
        ulong flags = Processor.SaveFlags();
        Processor.Cli();
        ctl->CpuId = Processor.Current->Id;
        Processor.RestoreFlags(flags);

        ulong t0 = Processor.Ticks;
        while (Processor.Ticks - t0 < 100)
        {
            ulong value = *(ulong*)ctl->VirtualAddr;
            if (value == ctl->OldValue) ctl->Phase = 1;
            else if (value == ctl->NewValue) { ctl->SawNew = 1; break; }
            Processor.Pause();
        }
        ctl->Done = 1;
    }

    private static void RunTlbTest()
    {
        if (Processor.Count < 2)
        {
            KernelConsole.Write("  needs 2+ cpus\n");
            return;
        }

        var va = new VirtualAddress(0x0000400000000000UL);
        PhysicalAddress f1 = PhysicalMemoryAllocator.AllocatePage();
        PhysicalAddress f2 = PhysicalMemoryAllocator.AllocatePage();
        var ctl = KernelHeap.AllocateZeroed<TlbTestControl>();

        if (f1.IsZero || f2.IsZero || ctl == null)
        {
            KernelConsole.Write("  out of memory\n");
            return;
        }

        *f1.ToPointer<ulong>() = 0x1111111111111111UL;
        *f2.ToPointer<ulong>() = 0x2222222222222222UL;
        ctl->VirtualAddr = va.Value;
        ctl->OldValue = 0x1111111111111111UL;
        ctl->NewValue = 0x2222222222222222UL;

        if (PageTableManager.Map(PageTableManager.KernelPml4, va, f1, PageTableFlags.Ram) != PageResult.Ok)
        {
            KernelConsole.Write("  map failed\n");
            return;
        }

        Scheduler.Create((void*)(delegate*<ulong, void>)&TlbReaderProc, (ulong)ctl);
        for (int wait = 0; wait < 100 && ctl->Phase == 0; wait++) Scheduler.Sleep(10);
        if (ctl->Phase == 0)
        {
            KernelConsole.Write("  reader never ran: FAIL\n");
            return;
        }

        PageTableManager.Map(PageTableManager.KernelPml4, va, f2, PageTableFlags.Ram);
        for (int wait = 0; wait < 300 && ctl->Done == 0; wait++) Scheduler.Sleep(10);

        KernelConsole.Write("  reader ran on cpu ");
        KernelConsole.WriteDecimal((uint)ctl->CpuId);
        KernelConsole.Write(ctl->CpuId == 0 ? " (the BSP: inconclusive, run again)\n" : "\n");
        KernelConsole.Write(ctl->SawNew != 0 ? "  tlbtest PASS\n" : "  tlbtest FAIL (stale translation)\n");

        if (ctl->Done != 0)
        {
            PageTableManager.Unmap(PageTableManager.KernelPml4, va);
            PhysicalMemoryAllocator.Free(f1, 1);
            PhysicalMemoryAllocator.Free(f2, 1);
            KernelHeap.Free(ctl);
        }
    }

    private static void TickWorkerProc(ulong arg)
    {
        var ctl = (ThreadTestControl*)arg;
        ulong flags = Processor.SaveFlags();
        Processor.Cli();
        uint cpu = Processor.Current->Id;
        Processor.RestoreFlags(flags);

        ulong end = SystemClock.GetMilliseconds() + 25;
        while (SystemClock.GetMilliseconds() < end) Processor.Pause();

        using (Mutex.Enter(&ctl->Lock))
        {
            ctl->Counter |= 1UL << (int)cpu;
            ctl->DoneCount++;
        }
    }

    private static void RunTickTest()
    {
        KernelConsole.Write("  clock ready: "); KernelConsole.Write(SystemClock.IsReady ? "yes" : "NO");
        KernelConsole.Write(", tickless: ");
        KernelConsole.Write(LocalApic.IsTickless ? (LocalApic.UsesTscDeadline ? "TSC-deadline\n" : "one-shot\n") : "no (100 Hz)\n");

        if (!SystemClock.IsReady)
        {
            KernelConsole.Write("  ticktest FAIL (SystemClock not ready)\n");
            return;
        }

        ulong m0 = SystemClock.GetMilliseconds();
        Scheduler.Sleep(5);
        ulong dt5 = SystemClock.GetMilliseconds() - m0;

        ulong m1 = SystemClock.GetMilliseconds();
        Scheduler.Sleep(200);
        ulong dt200 = SystemClock.GetMilliseconds() - m1;

        bool okSleep = dt5 >= 4 && dt5 < 40 && dt200 >= 190 && dt200 < 270;
        KernelConsole.Write("  Sleep(5)   : "); KernelConsole.WriteDecimal((uint)dt5); KernelConsole.Write(" ms\n");
        KernelConsole.Write("  Sleep(200) : "); KernelConsole.WriteDecimal((uint)dt200); KernelConsole.Write(" ms");
        KernelConsole.Write(okSleep ? "  OK\n" : "  FAIL\n");

        bool okIdle = true;
        if (Processor.Count >= 2)
        {
            ulong ap0 = 0, ap1 = 0;
            for (uint i = 1; i < Processor.Count; i++) ap0 += Processor.Table[i]->Ticks;
            ulong c0 = SystemClock.GetMilliseconds();
            Scheduler.Sleep(500);
            ulong dc = SystemClock.GetMilliseconds() - c0;
            for (uint i = 1; i < Processor.Count; i++) ap1 += Processor.Table[i]->Ticks;
            ulong apIrqs = ap1 - ap0;

            if (LocalApic.IsTickless) okIdle = apIrqs <= 4 && dc >= 480;
            KernelConsole.Write("  idle 500ms : clock +"); KernelConsole.WriteDecimal((uint)dc);
            KernelConsole.Write(" ms, AP timer IRQs "); KernelConsole.WriteDecimal((uint)apIrqs);
            KernelConsole.Write(okIdle ? "  OK\n" : "  FAIL\n");
        }

        var ctl = KernelHeap.AllocateZeroed<ThreadTestControl>();
        if (ctl == null)
        {
            KernelConsole.Write("  out of memory\n");
            return;
        }

        ulong total = Processor.Count * 2;
        for (ulong i = 0; i < total; i++)
        {
            Scheduler.Create((void*)(delegate*<ulong, void>)&TickWorkerProc, (ulong)ctl);
        }

        for (int wait = 0; wait < 200 && ctl->DoneCount < total; wait++) Scheduler.Sleep(10);
        bool okSteal = ctl->DoneCount == total && (Processor.Count < 2 || (ctl->Counter & (ctl->Counter - 1)) != 0);

        KernelConsole.Write("  work-steal : "); KernelConsole.WriteDecimal((uint)ctl->DoneCount);
        KernelConsole.Write("/"); KernelConsole.WriteDecimal((uint)total);
        KernelConsole.Write(" done, cpu mask "); KernelConsole.WriteHex(ctl->Counter);
        KernelConsole.Write(okSteal ? "  OK\n" : "  FAIL\n");

        if (ctl->DoneCount == total)
        {
            Scheduler.Reap();
            KernelHeap.Free(ctl);
        }

        KernelConsole.Write(okSleep && okIdle && okSteal ? "  ticktest PASS\n" : "  ticktest FAIL\n");
    }

    private static void RunPcidTest()
    {
        KernelConsole.Write("  PCID enabled : ");
        KernelConsole.Write(PageTableManager.IsPcidEnabled ? "yes\n" : "no (fallback PCID 0)\n");

        bool okWrap = true;
        for (int i = 0; i < 80; i++)
        {
            PhysicalAddress pml = PageTableManager.CreateAddressSpace();
            if (pml.IsZero) { okWrap = false; break; }
            PageTableManager.FreeAddressSpace(pml);
        }
        KernelConsole.Write("  80 AS wrap   : "); KernelConsole.Write(okWrap ? "OK\n" : "FAIL\n");

        PhysicalAddress f1 = PhysicalMemoryAllocator.AllocatePage();
        PhysicalAddress f2 = PhysicalMemoryAllocator.AllocatePage();
        if (f1.IsZero || f2.IsZero)
        {
            KernelConsole.Write("  out of memory\n");
            return;
        }

        *f1.ToPointer<ulong>() = 0x1111111111111111UL;
        *f2.ToPointer<ulong>() = 0x2222222222222222UL;

        Process* p1 = Process.Create();
        Process* p2 = Process.Create();
        if (p1 == null || p2 == null)
        {
            KernelConsole.Write("  proc create failed\n");
            return;
        }

        const ulong CodeVa = KernelMemoryLayout.UserLow;
        const ulong StackVa = CodeVa + 0x1000;
        const ulong DataVa = CodeVa + 0x2000;
        const ulong FlagVa = CodeVa + 0x3000;

        PhysicalAddress c1 = p1->MapNewPage(new VirtualAddress(CodeVa), writable: true, executable: true);
        PhysicalAddress s1 = p1->MapNewPage(new VirtualAddress(StackVa), writable: true, executable: false);
        PhysicalAddress flg = p1->MapNewPage(new VirtualAddress(FlagVa), writable: true, executable: false);
        bool m1 = !c1.IsZero && !s1.IsZero && !flg.IsZero &&
                  PageTableManager.MapUser(p1->PageMapAddress, new VirtualAddress(DataVa), f1, UserMappingFlags.None) == PageResult.Ok;

        PhysicalAddress c2 = p2->MapNewPage(new VirtualAddress(CodeVa), writable: true, executable: true);
        PhysicalAddress s2 = p2->MapNewPage(new VirtualAddress(StackVa), writable: true, executable: false);
        if (!m1 || c2.IsZero || s2.IsZero)
        {
            KernelConsole.Write("  map failed\n");
            return;
        }

        Processor.PutBytes(c1.ToPointer<byte>(),
            "488B81 00200000 " +
            "483B81 10300000 " +
            "75 0F " +
            "48C781 00300000 01000000 " +
            "F390 " +
            "EB E1 " +
            "483B81 18300000 " +
            "75 D8 " +
            "48C781 08300000 01000000 " +
            "31C0 0F05 EBFE");

        Processor.PutBytes(c2.ToPointer<byte>(), "31C0 0F05 EBFE");

        ulong* fp = flg.ToPointer<ulong>();
        fp[0] = 0; fp[1] = 0;
        fp[2] = 0x1111111111111111UL;
        fp[3] = 0x2222222222222222UL;

        ulong id1 = p1->Id, id2 = p2->Id;
        PhysicalAddress pml1 = p1->PageMapAddress;

        if (Scheduler.CreateUserIn(p1, CodeVa, StackVa + 4096, CodeVa, 0) == null)
        {
            KernelConsole.Write("  thread1 failed\n");
            return;
        }

        for (int wait = 0; wait < 100 && fp[0] == 0; wait++) Scheduler.Sleep(5);

        if (Scheduler.CreateUserIn(p2, CodeVa, StackVa + 4096, 0, 0) != null)
        {
            for (int wait = 0; wait < 100 && Process.TakeExitRecord(id2, out _) == ProcessExitKind.Running; wait++)
            {
                Scheduler.Sleep(5);
            }
        }

        PageTableManager.MapUser(pml1, new VirtualAddress(DataVa), f2, UserMappingFlags.None);

        ProcessExitKind exit1 = ProcessExitKind.Running;
        for (int wait = 0; wait < 200; wait++)
        {
            exit1 = Process.TakeExitRecord(id1, out _);
            if (exit1 != ProcessExitKind.Running) break;
            Scheduler.Sleep(5);
        }

        bool sawNew = fp[1] != 0;
        if (exit1 == ProcessExitKind.Running)
        {
            Stress.KillProcess(id1);
            for (int wait = 0; wait < 100 && exit1 == ProcessExitKind.Running; wait++)
            {
                exit1 = Process.TakeExitRecord(id1, out _);
                Scheduler.Sleep(5);
            }
        }

        if (exit1 != ProcessExitKind.Running)
        {
            PhysicalMemoryAllocator.Free(f1, 1);
            PhysicalMemoryAllocator.Free(f2, 1);
        }

        KernelConsole.Write("  user shoot   : old cached="); KernelConsole.Write(fp[0] != 0 ? "yes" : "NO");
        KernelConsole.Write(", new seen="); KernelConsole.Write(sawNew ? "yes" : "NO");
        KernelConsole.Write(sawNew ? "  OK\n" : "  FAIL\n");
        KernelConsole.Write(okWrap && sawNew ? "  pcidtest PASS\n" : "  pcidtest FAIL\n");
    }
}