using SharpKernel.Abi;
using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Memory;
using SharpKernel.Processes;

public static unsafe partial class Shell
{
    private const ulong Ring3CodeVa = KernelMemoryLayout.UserLow;
    private const ulong Ring3StackVa = Ring3CodeVa + 0x10000;
    private const string AsmRing = "0010000000010000";
    private const string AsmStub = "0000000000010000";

    private const string ProgBatch =
        "0F31 48C1E220 4809D0 4889C3 " +
        "48BF " + AsmRing + " 49BA " + AsmStub + " " +
        "C74704 32000000 " +
        "B801010000 41FFD2 " +
        "0F31 48C1E220 4809D0 4829D8 4889C2 " +
        "B803000000 0F05 31C0 0F05 EBFE";

    private const string ProgSeparate =
        "0F31 48C1E220 4809D0 4889C3 " +
        "48BF " + AsmRing + " 49BA " + AsmStub + " " +
        "41BC32000000 " +
        "FF4704 B801010000 41FFD2 41FFCC 75F0 " +
        "0F31 48C1E220 4809D0 4829D8 4889C2 " +
        "B803000000 0F05 31C0 0F05 EBFE";

    private const string ProgIo =
        "48BF " + AsmRing + " 49BA " + AsmStub + " " +
        "C74704 07000000 " +
        "B801010000 41FFD2 " +
        "31C0 0F05 EBFE";

    private static PhysicalAddress s_r3Code;
    private static PhysicalAddress s_r3Stack;
    private static PhysicalAddress s_crashCode;
    private static PhysicalAddress s_crashStack;

    private static void RunRing3Test()
    {
        var codeVa = new VirtualAddress(0x0000008000000000UL);
        var stackVa = codeVa + 0x10000;

        if (s_r3Code.IsZero)
        {
            s_r3Code = PhysicalMemoryAllocator.AllocatePage();
            s_r3Stack = PhysicalMemoryAllocator.AllocatePage();
            if (s_r3Code.IsZero || s_r3Stack.IsZero)
            {
                KernelConsole.Write("  out of pages\n");
                s_r3Code = PhysicalAddress.Zero;
                return;
            }

            PhysicalMemoryAllocator.ZeroPages(s_r3Code, 1);
            PhysicalMemoryAllocator.ZeroPages(s_r3Stack, 1);

            if (PageTableManager.MapUser(PageTableManager.KernelPml4, codeVa, s_r3Code, UserMappingFlags.Executable) != PageResult.Ok ||
                PageTableManager.MapUser(PageTableManager.KernelPml4, stackVa, s_r3Stack, UserMappingFlags.Write) != PageResult.Ok)
            {
                KernelConsole.Write("  user mapping failed\n");
                s_r3Code = PhysicalAddress.Zero;
                return;
            }
        }

        byte* c = s_r3Code.ToPointer<byte>();
        c[0] = 0xB8; c[1] = 42; c[2] = 0; c[3] = 0; c[4] = 0;
        c[5] = 0x0F; c[6] = 0x05;
        c[7] = 0xB9; c[8] = 0; c[9] = 0; c[10] = 0; c[11] = 0x40;
        c[12] = 0xFF; c[13] = 0xC9;
        c[14] = 0x75; c[15] = 0xFC;
        c[16] = 0x31; c[17] = 0xC0;
        c[18] = 0x0F; c[19] = 0x05;
        c[20] = 0xEB; c[21] = 0xFE;

        Thread* t = Scheduler.CreateUserIn(null, codeVa.Value, stackVa.Value + 4096 - 8, 0, 0);
        if (t == null)
        {
            KernelConsole.Write("  thread create failed\n");
            return;
        }

        KernelConsole.Write("  ring 3 thread ");
        KernelConsole.WriteDecimal((uint)t->Id);
        KernelConsole.Write(" created\n");
    }

    private static void RunRing3Crash()
    {
        var codeVa = new VirtualAddress(0x0000008000100000UL);
        var stackVa = codeVa + 0x10000;

        if (s_crashCode.IsZero)
        {
            s_crashCode = PhysicalMemoryAllocator.AllocatePage();
            s_crashStack = PhysicalMemoryAllocator.AllocatePage();
            if (s_crashCode.IsZero || s_crashStack.IsZero)
            {
                KernelConsole.Write("  out of pages\n");
                s_crashCode = PhysicalAddress.Zero;
                return;
            }

            PhysicalMemoryAllocator.ZeroPages(s_crashCode, 1);
            PhysicalMemoryAllocator.ZeroPages(s_crashStack, 1);

            if (PageTableManager.MapUser(PageTableManager.KernelPml4, codeVa, s_crashCode, UserMappingFlags.Executable) != PageResult.Ok ||
                PageTableManager.MapUser(PageTableManager.KernelPml4, stackVa, s_crashStack, UserMappingFlags.Write) != PageResult.Ok)
            {
                KernelConsole.Write("  user mapping failed\n");
                s_crashCode = PhysicalAddress.Zero;
                return;
            }

            byte* c = s_crashCode.ToPointer<byte>();
            Processor.PutBytes(c + 0x00, "31C0 C60001 EBFE");
            Processor.PutBytes(c + 0x20, "FA EBFE");
            Processor.PutBytes(c + 0x40, "F4 EBFE");
            Processor.PutBytes(c + 0x60, "66BAF803 EC EBFE");
            Processor.PutBytes(c + 0x80, "66BA8000 B000 EE EBFE");
            Processor.PutBytes(c + 0xA0, "488B0425 00001000 EBFE");
        }

        for (int i = 0; i < 6; i++)
        {
            if (Scheduler.CreateUserIn(null, codeVa.Value + (ulong)i * 0x20, stackVa.Value + 4096 - 8, 0, 0) == null)
            {
                KernelConsole.Write("  thread create failed\n");
                return;
            }
        }
        KernelConsole.Write("  6 crashers started, run 'ps'\n");
    }

    private static void RunRing3Two(bool killSecond)
    {
        const ulong CodeVa = 0x0000008000000000UL;
        const ulong DataVa = CodeVa + 0x1000;
        const ulong StackVa = CodeVa + 0x10000;

        const string Checker =
            "4889CB 48BE 0010000080000000 48891E B900000010 FFC9 75FC " +
            "488B16 B801000000 4839DA 7405 B802000000 0F05 31C0 0F05 EBFE";
        const string Dies =
            "4889CB 48BE 0010000080000000 48891E B900000001 FFC9 75FC F4 EBFE";

        for (ulong i = 0; i < 2; i++)
        {
            Process* p = Process.Create();
            if (p == null) { KernelConsole.Write("  out of memory\n"); return; }

            PhysicalAddress code = p->MapNewPage(new VirtualAddress(CodeVa), writable: false, executable: true);
            PhysicalAddress data = p->MapNewPage(new VirtualAddress(DataVa), writable: true, executable: false);
            PhysicalAddress stack = p->MapNewPage(new VirtualAddress(StackVa), writable: true, executable: false);
            if (code.IsZero || data.IsZero || stack.IsZero)
            {
                p->Destroy();
                KernelConsole.Write("  out of pages\n");
                return;
            }

            Processor.PutBytes(code.ToPointer<byte>(), (killSecond && i == 1) ? Dies : Checker);
            Thread* t = Scheduler.CreateUserIn(p, CodeVa, StackVa + 4096 - 8, 0x1111 * (i + 1), 0);
            if (t == null)
            {
                p->Destroy();
                KernelConsole.Write("  thread create failed\n");
                return;
            }

            KernelConsole.Write("  process "); KernelConsole.WriteDecimal((uint)p->Id);
            KernelConsole.Write(" thread "); KernelConsole.WriteDecimal((uint)t->Id);
            KernelConsole.Write("\n");
        }
    }

    private static Process* CreateRingTestProcess(string programHex, out PhysicalAddress msgFrame)
    {
        msgFrame = PhysicalAddress.Zero;
        Process* p = Process.Create();
        if (p == null)
        {
            KernelConsole.Write("  out of memory\n");
            return null;
        }

        PhysicalAddress code = p->MapNewPage(new VirtualAddress(Ring3CodeVa), writable: false, executable: true);
        PhysicalAddress msg = p->MapNewPage(new VirtualAddress(Ring3CodeVa + 0x1000), writable: true, executable: false);
        PhysicalAddress stack = p->MapNewPage(new VirtualAddress(Ring3StackVa), writable: true, executable: false);
        if (code.IsZero || msg.IsZero || stack.IsZero)
        {
            p->Destroy();
            KernelConsole.Write("  out of pages\n");
            return null;
        }

        Processor.PutBytes(code.ToPointer<byte>(), programHex);
        msgFrame = msg;
        return p;
    }

    private static bool StartRingTestProcess(Process* p)
    {
        Thread* t = Scheduler.CreateUserIn(p, Ring3CodeVa, Ring3StackVa + 4096 - 8, 0, 0);
        if (t == null)
        {
            p->Destroy();
            KernelConsole.Write("  thread create failed\n");
            return false;
        }

        KernelConsole.Write("  process "); KernelConsole.WriteDecimal((uint)p->Id);
        KernelConsole.Write(" thread "); KernelConsole.WriteDecimal((uint)t->Id);
        KernelConsole.Write("\n");
        return true;
    }

    private static void PrefillSqe(
        Process* process,
        uint index,
        RingOperation op,
        uint flags,
        ulong userData,
        ulong arg0,
        ulong arg1)
    {
        var sq = (SubmissionQueueEntry*)(process->RingPhysical.Value + 0x1000);
        sq[index & 63] = new SubmissionQueueEntry
        {
            Op = op,
            Flags = flags,
            UserData = userData,
            Arg0 = arg0,
            Arg1 = arg1,
        };
    }

    private static void RunRing3Io()
    {
        Process* p = CreateRingTestProcess(ProgIo, out PhysicalAddress msg);
        if (p == null) return;

        string text = "hello from ring 3\n";
        byte* dest = msg.ToPointer<byte>();
        for (int i = 0; i < text.Length; i++) dest[i] = (byte)text[i];

        ulong msgVa = Ring3CodeVa + 0x1000;
        ulong len = (ulong)text.Length;

        PrefillSqe(p, 0, RingOperation.Write, 0, 100, msgVa, len);
        PrefillSqe(p, 1, RingOperation.Write, 0, 101, 0x100000, 16);
        PrefillSqe(p, 2, RingOperation.Write, 0, 102, 0xFFFFFFFFFFFFFFF0UL, 32);
        PrefillSqe(p, 3, RingOperation.Write, 0, 103, 0x0000008000500000UL, 16);
        PrefillSqe(p, 4, RingOperation.Write, 0, 104, msgVa, 0x10000);
        PrefillSqe(p, 5, RingOperation.Nop, 1, 105, 0, 0);
        PrefillSqe(p, 6, RingOperation.Write, 0, 106, msgVa, len);
        StartRingTestProcess(p);
    }

    private static void RunRing3Rings()
    {
        for (int round = 0; round < 2; round++)
        {
            Process* p = CreateRingTestProcess(round == 0 ? ProgBatch : ProgSeparate, out _);
            if (p == null) return;

            for (uint i = 0; i < 50; i++)
            {
                PrefillSqe(p, i, RingOperation.Nop, 0, i, 0, 0);
            }

            KernelConsole.Write(round == 0 ? "  one doorbell for 50 ops:\n" : "  50 doorbells, one op each:\n");
            if (!StartRingTestProcess(p)) return;
            Scheduler.Sleep(1000);
        }
    }
}