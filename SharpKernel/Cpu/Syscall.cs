// Ring-3 syscall entry stub and dispatch handler.
//
// Syscalls run in thread context on the caller's kernel stack with interrupts enabled (IrqDepth == 0).

using SharpKernel.Console;
using SharpKernel.Processes;

namespace SharpKernel.Cpu;

internal static unsafe class Syscall
{
    public const ulong EntryOffset = (ulong)StubOffset.SyscallEntry;
    public const ulong DoorbellNumber = 0x100;
    public const ulong DoorbellWaitNumber = 0x101;

    public static void Emit(byte* codePage)
    {
        void* handler = (void*)(delegate*<ulong, ulong, ulong, ulong, ulong>)&Entry;
        byte* q = Processor.EmitBytes(codePage + EntryOffset,
            "0F01F8 " +
            "6548892425 00000000 " +
            "65488B2425 08000000 " +
            "65FF3425 00000000 " +
            "51 4153 " +
            "53 55 57 56 52 4150 4151 4152 " +
            "4154 4155 4156 4157 " +
            "4889E5 " +
            "4889C1 4989F0 4989F9 " +
            "4883E4F0 4883EC20 " +
            "FB 48B8");
        *(ulong*)q = (ulong)handler;
        q += 8;

        Processor.EmitBytes(q,
            "FFD0 FA 4889EC " +
            "488B4D68 48C1E92F 7408 48C74568 00000000 " +
            "660FEFC0 660FEFC9 660FEFD2 660FEFDB 660FEFE4 660FEFED " +
            "415F 415E 415D 415C 415A 4159 4158 5A 5E 5F 5D 5B " +
            "415B 59 5C 0F01F8 480F07");
    }

    private static ulong Entry(ulong nr, ulong a1, ulong a2, ulong a3)
    {
        if (nr == DoorbellWaitNumber) return RingDispatcher.RingDoorbell(wait: true);
        if (nr == DoorbellNumber) return RingDispatcher.RingDoorbell(wait: false);

        if (nr == 0)
        {
            KernelConsole.Write("  [ring3] exit, thread ");
            KernelConsole.WriteDecimal((uint)Scheduler.Current->Id);
            KernelConsole.Write("\n");
            Scheduler.Exit();
        }

        if (nr == 3)
        {
            Perf.Report = a1;
            KernelConsole.Write("  [ring3] thread "); KernelConsole.WriteDecimal((uint)Scheduler.Current->Id);
            KernelConsole.Write(": "); KernelConsole.WriteDecimal((uint)a1); KernelConsole.Write(" cycles\n");
            return 0;
        }

        if (nr == 1 || nr == 2)
        {
            KernelConsole.Write("  [ring3] thread "); KernelConsole.WriteDecimal((uint)Scheduler.Current->Id);
            KernelConsole.Write(nr == 1 ? " PASS, read back " : " FAIL, read back ");
            KernelConsole.WriteHex(a1); KernelConsole.Write("\n");
            return 0;
        }

        if (nr == 4)
        {
            KernelConsole.Write("  [ring3] thread "); KernelConsole.WriteDecimal((uint)Scheduler.Current->Id);
            KernelConsole.Write(": info page, ticks advanced "); KernelConsole.WriteDecimal((uint)a1);
            KernelConsole.Write(", screen "); KernelConsole.WriteDecimal((uint)a2);
            KernelConsole.Write("x"); KernelConsole.WriteDecimal((uint)a3); KernelConsole.Write("\n");
            return 0;
        }

        if (nr == 5)
        {
            KernelConsole.Write("  [ring3] thread "); KernelConsole.WriteDecimal((uint)Scheduler.Current->Id);
            KernelConsole.Write(": bad channel index caught, avail "); KernelConsole.WriteHex(a1); KernelConsole.Write("\n");
            return 0;
        }

        KernelConsole.Write("  [ring3] unknown syscall ");
        KernelConsole.WriteDecimal((uint)nr);
        KernelConsole.Write("\n");
        return 0xFFFFFFFFFFFFFFFFUL;
    }
}
