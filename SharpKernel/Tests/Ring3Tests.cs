using SharpKernel.Abi;
using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Memory;
using SharpKernel.Processes;

public static unsafe class Ring3Tests
{
    public const ulong CodeVa = KernelMemoryLayout.UserLow;
    public const ulong StackVa = CodeVa + 0x10000;

    private const string AsmInfo = "0030000000010000"; // KernelMemoryLayout.InfoVa 0x10000003000

    private const string ProgInfoRead =
        "48BD" + AsmInfo + " " +
        "8B4500 A801 75F9 488B5D08 3B4500 75F0 " +
        "8B4500 A801 75F9 488B5508 488B7518 488B7D20 3B4500 75E8 " +
        "4829DA 4883FA32 72DF " +
        "B804000000 0F05 31C0 0F05 EBFE";

    private const string ProgInfoWrite = "48BD" + AsmInfo + " 48C7450800000000 EBFE";

    public static bool Handle(char* cmd, int n)
    {
        if (Stress.MatchArg(cmd, n, "ring3info") >= 0)
        {
            RunInfo();
            return true;
        }
        return false;
    }

    public static Process* Spawn(string progHex, out PhysicalAddress codePhys)
    {
        codePhys = PhysicalAddress.Zero;
        Process* p = Process.Create();
        if (p == null)
        {
            KernelConsole.Write("  out of memory\n");
            return null;
        }

        PhysicalAddress code = p->MapNewPage(new VirtualAddress(CodeVa), writable: false, executable: true);
        PhysicalAddress stack = p->MapNewPage(new VirtualAddress(StackVa), writable: true, executable: false);
        if (code.IsZero || stack.IsZero)
        {
            p->Destroy();
            KernelConsole.Write("  out of pages\n");
            return null;
        }

        Processor.PutBytes(code.ToPointer<byte>(), progHex);
        codePhys = code;
        return p;
    }

    public static bool Go(Process* p)
    {
        Thread* t = Scheduler.CreateUserIn(p, CodeVa, StackVa + 4096 - 8, 0, 0);
        if (t == null)
        {
            p->Destroy();
            KernelConsole.Write("  thread create failed\n");
            return false;
        }

        KernelConsole.Write("  process ");
        KernelConsole.WriteDecimal((uint)p->Id);
        KernelConsole.Write(" thread ");
        KernelConsole.WriteDecimal((uint)t->Id);
        KernelConsole.Write("\n");
        return true;
    }

    public static ulong GetTotalFramesAndTables() =>
        PhysicalMemoryAllocator.FreeFrames + PageTableManager.TablePageCount;

    public static void Settle(ulong procsBefore, ulong framesBefore, ulong heapBefore)
    {
        for (int i = 0; i < 100 && Process.LiveCount != procsBefore; i++)
        {
            Scheduler.Sleep(100);
            Scheduler.Reap();
        }
        Scheduler.Sleep(50);
        Scheduler.Reap();

        ulong framesAfter = GetTotalFramesAndTables();
        ulong heapAfter = KernelHeap.UsedBytes;

        KernelConsole.Write("  processes    : ");
        KernelConsole.WriteDecimal((uint)Process.LiveCount);
        KernelConsole.Write(Process.LiveCount == procsBefore ? "  (all gone)\n" : "  (STILL ALIVE)\n");

        KernelConsole.Write("  frames+tables: ");
        KernelConsole.WriteDecimal((uint)framesBefore);
        KernelConsole.Write(" -> ");
        KernelConsole.WriteDecimal((uint)framesAfter);
        KernelConsole.Write(framesAfter == framesBefore ? "  (no leak)\n" : "  (LEAK!)\n");

        KernelConsole.Write("  heap used    : ");
        KernelConsole.WriteDecimal((uint)heapBefore);
        KernelConsole.Write(" -> ");
        KernelConsole.WriteDecimal((uint)heapAfter);
        KernelConsole.Write(heapAfter == heapBefore ? "  (no leak)\n" : "  (LEAK!)\n");
    }

    private static void RunInfo()
    {
        ulong procsBefore = Process.LiveCount;
        ulong framesBefore = GetTotalFramesAndTables();
        ulong heapBefore = KernelHeap.UsedBytes;

        Process* reader = Spawn(ProgInfoRead, out _);
        if (reader == null) return;

        Process* writer = Spawn(ProgInfoWrite, out _);
        if (writer == null)
        {
            reader->Destroy();
            return;
        }

        KernelConsole.Write("  reader: waits 50 ticks and reads the screen size, zero syscalls until its report\n");
        if (!Go(reader))
        {
            writer->Destroy();
            return;
        }

        KernelConsole.Write("  writer: stores to the read-only info page, expect #PF err 0x7 and nothing else dying\n");
        if (!Go(writer)) return;

        Settle(procsBefore, framesBefore, heapBefore);
    }
}