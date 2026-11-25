using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Ipc;
using SharpKernel.Memory;
using SharpKernel.Processes;
using SharpKernel.Synchronization;

public static unsafe class Stress
{
    private const ulong CodeVa = 0x0000008000000000UL;
    private const ulong StackVa = CodeVa + 0x10000;
    private const string AsmRing = "0010000000010000";
    private const string AsmStub = "0000000000010000";
    private const int MaxTracked = 64;

    private const string ProgBurn = "EBFE";
    private const string ProgFault = "F4 EBFE";
    private const string ProgStorm =
        "48BF " + AsmRing + " 49BA " + AsmStub + " " +
        "FF4704 8B470C 894708 B801010000 41FFD2 EBED";

    private static readonly ulong* s_trackedIds = null; // lazily allocated on KernelHeap
    private static ulong* s_tracked;

    private static void TrackId(ulong id)
    {
        if (id == 0) return;
        if (s_tracked == null)
        {
            s_tracked = KernelHeap.AllocateZeroed<ulong>(MaxTracked);
            if (s_tracked == null) return;
        }

        for (int i = 0; i < MaxTracked; i++)
        {
            if (s_tracked[i] == 0)
            {
                s_tracked[i] = id;
                return;
            }
        }
    }

    public static int MatchArg(char* cmd, int n, string word)
    {
        int len = word.Length;
        if (n < len) return -1;
        for (int i = 0; i < len; i++)
        {
            if (cmd[i] != word[i]) return -1;
        }
        if (n == len) return n;
        if (cmd[len] != ' ') return -1;

        int pos = len;
        while (pos < n && cmd[pos] == ' ') pos++;
        return pos;
    }

    public static bool ParseUInt64(char* cmd, int n, ref int pos, out ulong value)
    {
        int i = pos;
        while (i < n && cmd[i] == ' ') i++;
        ulong result = 0;
        int digits = 0;

        while (i < n && cmd[i] >= '0' && cmd[i] <= '9')
        {
            result = result * 10 + (ulong)(cmd[i] - '0');
            i++;
            digits++;
        }

        value = result;
        if (digits == 0) return false;
        pos = i;
        return true;
    }

    private static uint ParseArgOrDefault(char* cmd, int n, uint defaultValue)
    {
        int pos = 0;
        return ParseUInt64(cmd, n, ref pos, out ulong value) ? (uint)value : defaultValue;
    }

    public static ulong Spawn(string progHex)
    {
        Process* p = Process.Create();
        if (p == null) return 0;
        ulong id = p->Id;

        PhysicalAddress code = p->MapNewPage(new VirtualAddress(CodeVa), writable: false, executable: true);
        PhysicalAddress stack = p->MapNewPage(new VirtualAddress(StackVa), writable: true, executable: false);
        if (code.IsZero || stack.IsZero)
        {
            p->Destroy();
            return 0;
        }

        Processor.PutBytes(code.ToPointer<byte>(), progHex);
        Thread* t = Scheduler.CreateUserIn(p, CodeVa, StackVa + 4096 - 8, 0, 0);
        if (t == null)
        {
            p->Destroy();
            return 0;
        }

        TrackId(id);
        return id;
    }

    public static int KillProcess(ulong processId)
    {
        using (Locks.Registry.Enter())
        {
            Process* p = RingDispatcher.FindProcess(processId);
            if (p != null && !p->IsTrusted && p->MainThread != null && p->MainThread->State != ThreadState.Dead)
            {
                Scheduler.Kill(&p->DoneQueue, p->MainThread);
                return 1;
            }
            return 0;
        }
    }

    public static uint KillAllTracked()
    {
        if (s_tracked == null) return 0;

        uint killed = 0;
        for (int i = 0; i < MaxTracked; i++)
        {
            if (s_tracked[i] == 0) continue;
            killed += (uint)KillProcess(s_tracked[i]);
            s_tracked[i] = 0;
        }
        return killed;
    }

    private static bool DrainProcesses(uint timeoutMs)
    {
        for (uint w = 0; w < timeoutMs / 10; w++)
        {
            Scheduler.Reap();
            if (Process.LiveCount == 0) return true;
            Scheduler.Sleep(10);
        }
        Scheduler.Reap();
        return Process.LiveCount == 0;
    }

    private static uint GetUserFaultCount(bool apOnly)
    {
        uint sum = 0;
        for (uint i = apOnly ? 1u : 0u; i < Processor.Count; i++)
        {
            sum += Processor.Table[i]->UserFaults;
        }
        return sum;
    }

    private static void RunChurnBatch(ulong* ids, uint iteration)
    {
        for (uint i = 0; i < 4; i++)
        {
            ids[i] = Spawn((iteration % 256 == 255 && i == 0) ? ProgFault : ProgBurn);
        }

        Scheduler.Sleep(1 + (iteration * 7) % 25);

        for (uint i = 0; i < 4; i++)
        {
            if (ids[i] != 0) KillProcess(ids[i]);
        }
    }

    private static uint CheckHealth(ulong* lastTicks, ref ulong lastOps, uint cpuCount)
    {
        uint failures = 0;
        for (uint i = 0; i < cpuCount; i++)
        {
            ulong ticks = Processor.Table[i]->Ticks;
            if (ticks - lastTicks[i] < 50)
            {
                KernelConsole.Write("  FAIL cpu "); KernelConsole.WriteDecimal(i);
                KernelConsole.Write(": timer stalled, "); KernelConsole.WriteDecimal((uint)(ticks - lastTicks[i]));
                KernelConsole.Write(" ticks in 1 s (want ~100)\n");
                failures++;
            }
            lastTicks[i] = ticks;
        }

        ulong ops = RingDispatcher.TotalOperations;
        if (ops == lastOps)
        {
            KernelConsole.Write("  FAIL ring worker made no progress\n");
            failures++;
        }
        lastOps = ops;

        if (!KernelHeap.VerifyIntegrity())
        {
            KernelConsole.Write("  FAIL heap walk corrupt\n");
            failures++;
        }

        return failures;
    }

    public static bool Handle(char* cmd, int n)
    {
        int a = MatchArg(cmd, n, "stress");
        if (a >= 0) { RunStress(ParseArgOrDefault(cmd + a, n - a, 60)); return true; }

        a = MatchArg(cmd, n, "burn");
        if (a >= 0) { StartLoad(ParseArgOrDefault(cmd + a, n - a, Processor.Count), 0); return true; }

        a = MatchArg(cmd, n, "storm");
        if (a >= 0) { StartLoad(0, ParseArgOrDefault(cmd + a, n - a, Processor.Count)); return true; }

        a = MatchArg(cmd, n, "killall");
        if (a >= 0)
        {
            uint killed = KillAllTracked();
            KernelConsole.Write("  killed "); KernelConsole.WriteDecimal(killed); KernelConsole.Write(" process(es)\n");
            return true;
        }

        a = MatchArg(cmd, n, "faulttest");
        if (a >= 0) { RunFaultTest(); return true; }

        a = MatchArg(cmd, n, "panictest");
        if (a >= 0) { RunPanicTest(); return true; }

        return false;
    }

    private static void StartLoad(uint burners, uint storms)
    {
        uint b = 0, s = 0;
        for (uint i = 0; i < burners; i++) if (Spawn(ProgBurn) != 0) b++;
        for (uint i = 0; i < storms; i++) if (Spawn(ProgStorm) != 0) s++;

        KernelConsole.Write("  started "); KernelConsole.WriteDecimal(b);
        KernelConsole.Write(" burner(s), "); KernelConsole.WriteDecimal(s);
        KernelConsole.Write(" storm(s). 'killall' stops them.\n");
    }

    private static void RunStress(uint seconds)
    {
        if (seconds == 0 || seconds > 3600) seconds = 60;
        uint cpuCount = Processor.Count;

        if (!DrainProcesses(2000))
        {
            KernelConsole.Write("  processes are still running: 'killall' first\n");
            return;
        }

        KernelConsole.Write("  stress: "); KernelConsole.WriteDecimal(seconds);
        KernelConsole.Write(" s on "); KernelConsole.WriteDecimal(cpuCount); KernelConsole.Write(" cpu(s)\n");

        ulong* ids = stackalloc ulong[8];
        ulong* lastTicks = stackalloc ulong[16];

        for (uint i = 0; i < 20; i++) RunChurnBatch(ids, i);
        if (!DrainProcesses(5000))
        {
            KernelConsole.Write("  FAIL warm-up did not drain\n");
            return;
        }

        ulong baseUsed = KernelHeap.UsedBytes;
        ulong basePmm = PhysicalMemoryAllocator.FreeFrames + PageTableManager.TablePageCount;

        uint started = 0;
        for (uint i = 0; i < cpuCount; i++)
        {
            if (Spawn(ProgBurn) != 0) started++;
            if (Spawn(ProgStorm) != 0) started++;
        }
        KernelConsole.Write("  load: "); KernelConsole.WriteDecimal(started);
        KernelConsole.Write(" long-running processes + churn\n");

        for (uint i = 0; i < cpuCount; i++) lastTicks[i] = Processor.Table[i]->Ticks;
        ulong lastOps = RingDispatcher.TotalOperations;
        ulong db0 = RingDispatcher.TotalDoorbells;
        ulong ops0 = RingDispatcher.TotalOperations;

        uint failures = 0, iter = 0, sec = 0;
        ulong t0 = Processor.Ticks;
        ulong end = t0 + (ulong)seconds * 100;
        ulong next = t0 + 100;

        while (Processor.Ticks < end)
        {
            RunChurnBatch(ids, iter++);
            if (Processor.Ticks < next) continue;
            next += 100;
            sec++;

            failures += CheckHealth(lastTicks, ref lastOps, cpuCount);
            if (Process.LiveCount > 2UL * cpuCount + 24)
            {
                KernelConsole.Write("  FAIL "); KernelConsole.WriteDecimal((uint)Process.LiveCount);
                KernelConsole.Write(" processes alive: dead ones are not being reaped\n");
                failures++;
            }

            if (sec % 10 == 0)
            {
                KernelConsole.Write("  t="); KernelConsole.WriteDecimal(sec);
                KernelConsole.Write("s churn "); KernelConsole.WriteDecimal(iter * 4);
                KernelConsole.Write(" ops "); KernelConsole.WriteDecimal((uint)(RingDispatcher.TotalOperations - ops0));
                KernelConsole.Write(" procs "); KernelConsole.WriteDecimal((uint)Process.LiveCount);
                KernelConsole.Write(" bad "); KernelConsole.WriteDecimal(failures); KernelConsole.Write("\n");
            }
        }

        KillAllTracked();
        bool drained = DrainProcesses(10000);
        bool okHeap = KernelHeap.VerifyIntegrity() && KernelHeap.UsedBytes == baseUsed;
        bool okPmm = PhysicalMemoryAllocator.FreeFrames + PageTableManager.TablePageCount == basePmm;

        KernelConsole.Write("  doorbells "); KernelConsole.WriteDecimal((uint)(RingDispatcher.TotalDoorbells - db0));
        KernelConsole.Write("  ring ops "); KernelConsole.WriteDecimal((uint)(RingDispatcher.TotalOperations - ops0));
        KernelConsole.Write("  user faults "); KernelConsole.WriteDecimal(GetUserFaultCount(apOnly: false)); KernelConsole.Write("\n");
        KernelConsole.Write("  all processes gone : "); KernelConsole.Write(drained ? "OK\n" : "FAIL\n");
        KernelConsole.Write("  heap               : "); KernelConsole.Write(okHeap ? "OK" : "FAIL");
        KernelConsole.Write(" (used "); KernelConsole.WriteDecimal((uint)KernelHeap.UsedBytes);
        KernelConsole.Write(", want "); KernelConsole.WriteDecimal((uint)baseUsed); KernelConsole.Write(")\n");
        KernelConsole.Write("  frames             : "); KernelConsole.Write(okPmm ? "OK" : "FAIL (leak)");
        KernelConsole.Write(" (free+tables "); KernelConsole.WriteDecimal((uint)(PhysicalMemoryAllocator.FreeFrames + PageTableManager.TablePageCount));
        KernelConsole.Write(", want "); KernelConsole.WriteDecimal((uint)basePmm); KernelConsole.Write(")\n");
        KernelConsole.Write(failures == 0 && drained && okHeap && okPmm ? "  stress PASS\n" : "  stress FAIL\n");
    }

    private static void RunFaultTest()
    {
        if (!DrainProcesses(2000))
        {
            KernelConsole.Write("  processes are still running: 'killall' first\n");
            return;
        }

        uint cpuCount = Processor.Count;
        uint f0 = GetUserFaultCount(apOnly: false);
        uint a0 = GetUserFaultCount(apOnly: true);

        for (uint i = 0; i < cpuCount; i++) Spawn(ProgBurn);

        uint started = 0;
        for (uint i = 0; i < 16; i++)
        {
            if (Spawn(ProgFault) != 0) started++;
        }

        Scheduler.Sleep(1500);
        Scheduler.Reap();

        uint faults = GetUserFaultCount(apOnly: false) - f0;
        uint apFaults = GetUserFaultCount(apOnly: true) - a0;
        bool okFaults = faults == started;
        bool okAlive = Process.LiveCount == cpuCount;

        KernelConsole.Write("  faults "); KernelConsole.WriteDecimal(faults);
        KernelConsole.Write(" of "); KernelConsole.WriteDecimal(started);
        KernelConsole.Write(okFaults ? "  OK\n" : "  FAIL\n");

        KernelConsole.Write("  faults taken on an AP: "); KernelConsole.WriteDecimal(apFaults);
        KernelConsole.Write(apFaults != 0 || cpuCount < 2 ? "\n" : "  (none: inconclusive, run again)\n");

        KernelConsole.Write("  burners still alive : "); KernelConsole.WriteDecimal((uint)Process.LiveCount);
        KernelConsole.Write(" of "); KernelConsole.WriteDecimal(cpuCount);
        KernelConsole.Write(okAlive ? "  OK\n" : "  FAIL\n");

        KillAllTracked();
        bool drained = DrainProcesses(5000);
        KernelConsole.Write("  cleanup             : "); KernelConsole.Write(drained ? "OK\n" : "FAIL\n");
        KernelConsole.Write(okFaults && okAlive && drained ? "  faulttest PASS\n" : "  faulttest FAIL\n");
    }

    private static void RunPanicTest()
    {
        KernelConsole.Write("  panictest: load now, kernel panic in 1 s. Every CPU should halt. Reboot afterwards.\n");
        uint cpuCount = Processor.Count;
        for (uint i = 0; i < cpuCount; i++)
        {
            Spawn(ProgBurn);
            Spawn(ProgStorm);
        }

        Scheduler.Sleep(1000);
        Scheduler.Panic("panictest (expected)");
    }
}