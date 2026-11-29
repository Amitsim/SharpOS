// Application Processor (AP) startup via INIT-SIPI-SIPI trampoline below 1 MiB.

using SharpKernel.Boot;
using SharpKernel.Console;
using SharpKernel.Memory;

namespace SharpKernel.Cpu;

/// <summary>Symmetric multiprocessing (SMP) application-processor startup via INIT-SIPI-SIPI trampoline.</summary>
internal static unsafe class Smp
{
    public const uint MaxCpus = 16;

    private const uint DataStack = 0xF00;
    private const uint DataEntry = 0xF08;
    private const uint DataCr3 = 0xF10;
    private const uint DataCr0 = 0xF18;
    private const uint DataCr4 = 0xF20;

    private static PerCpu* s_pendingAp;

    public static ulong TrampolineAddress { get; private set; }
    public static uint FailedCount { get; private set; }

    /// <summary>Reserves two contiguous 4 KiB pages below 1 MiB from UEFI boot services for the AP real-mode trampoline.</summary>
    public static void ReserveTrampoline(EfiBootServices* bootServices)
    {
        for (ulong addr = 0x9E000; addr >= 0x2000; addr -= 0x1000)
        {
            ulong candidate = addr;
            if (!EfiStatus.IsError(bootServices->AllocatePages(EfiAllocateType.Address, EfiMemoryType.LoaderCode, 2, &candidate)))
            {
                TrampolineAddress = addr;
                return;
            }
        }
    }

    /// <summary>Brings all secondary processors online using ACPI MADT entries and the AP trampoline.</summary>
    public static void Start()
    {
        if (TrampolineAddress == 0)
        {
            KernelConsole.Write("smp: no low memory for the trampoline, 1 cpu\n");
            return;
        }

        if (!LocalApic.IsActive)
        {
            KernelConsole.Write("smp: needs APIC mode, 1 cpu\n");
            return;
        }

        EmitTrampoline();

        for (uint i = 0; Processor.Count < MaxCpus; i++)
        {
            byte* entry = Acpi.GetMadtEntry(0, i);
            if (entry == null) break;
            if ((*(uint*)(entry + 4) & 3) == 0) continue;

            uint apicId = entry[3];
            if (apicId == LocalApic.BootstrapApicId) continue;

            if (StartProcessor(apicId))
            {
                KernelConsole.Write("smp: cpu ");
                KernelConsole.WriteDecimal(Processor.Count - 1);
                KernelConsole.Write(" online, apic id ");
                KernelConsole.WriteDecimal(apicId);
                KernelConsole.Write("\n");
            }
            else
            {
                FailedCount++;
                KernelConsole.Write("smp: apic id ");
                KernelConsole.WriteDecimal(apicId);
                KernelConsole.Write(" did not start\n");
            }
        }

        KernelConsole.Write("smp: ");
        KernelConsole.WriteDecimal(Processor.Count);
        KernelConsole.Write(" cpu(s) online");
        if (FailedCount != 0)
        {
            KernelConsole.Write(", ");
            KernelConsole.WriteDecimal(FailedCount);
            KernelConsole.Write(" failed to start");
        }
        KernelConsole.Write("\n");
    }

    private static void EmitTrampoline()
    {
        byte* p = (byte*)TrampolineAddress;
        PhysicalMemoryAllocator.ZeroPages(new PhysicalAddress(TrampolineAddress), 2);
        uint baseAddr = (uint)TrampolineAddress;

        byte* q = Processor.EmitBytes(p, "FA FC 0E 1F 31C0 8EC0 8ED0 0F0116");
        *(ushort*)q = 0xC0; q += 2;
        q = Processor.EmitBytes(q, "0F20C0 0C01 0F22C0 66EA");
        *(uint*)q = baseAddr + 0x20; q += 4;
        *(ushort*)q = 0x08;

        q = Processor.EmitBytes(p + 0x20, "B810000000 8ED8 8EC0 8ED0 8EE0 8EE8 A1");
        *(uint*)q = baseAddr + DataCr4; q += 4;
        q = Processor.EmitBytes(q, "0D20000000 0F22E0 B8");
        *(uint*)q = baseAddr + 0x1000; q += 4;
        q = Processor.EmitBytes(q, "0F22D8 B9800000C0 0F32 0D00090000 0F30 0F20C0 0D00000080 0F22C0 EA");
        *(uint*)q = baseAddr + 0x70; q += 4;
        *(ushort*)q = 0x18;

        q = Processor.EmitBytes(p + 0x70, "488B0425"); *(uint*)q = baseAddr + DataCr0; q += 4;
        q = Processor.EmitBytes(q, "0F22C0 488B0425"); *(uint*)q = baseAddr + DataCr3; q += 4;
        q = Processor.EmitBytes(q, "0F22D8 488B2425"); *(uint*)q = baseAddr + DataStack; q += 4;
        q = Processor.EmitBytes(q, "31ED 488B0425"); *(uint*)q = baseAddr + DataEntry; q += 4;
        Processor.EmitBytes(q, "4883EC20 FFD0 F4 EBFD");

        *(ushort*)(p + 0xC0) = 4 * 8 - 1;
        *(uint*)(p + 0xC2) = baseAddr + 0xD0;
        ulong* gdt = (ulong*)(p + 0xD0);
        gdt[0] = 0;
        gdt[1] = 0x00CF9A000000FFFFUL;
        gdt[2] = 0x00CF92000000FFFFUL;
        gdt[3] = 0x00AF9A000000FFFFUL;

        *(ulong*)(p + DataEntry) = (ulong)(void*)(delegate*<void>)&ApEntry;
        *(ulong*)(p + DataCr3) = PageTables.KernelPml4.Value;
        *(ulong*)(p + DataCr0) = Processor.ReadCr0();
        *(uint*)(p + DataCr4) = (uint)(Processor.ReadCr4() &
            ~((1UL << 17) | (1UL << 20) | (1UL << 21) | (1UL << 11)));
        ((ulong*)(p + 0x1000))[0] = PageTables.KernelPml4.ToPointer<ulong>()[0];
    }

    private static void ApEntry()
    {
        PerCpu* cpu = s_pendingAp;
        Processor.WriteMsr(Msr.GsBase, (ulong)cpu);
        Processor.WriteMsr(Msr.KernelGsBase, 0);
        Processor.InitializeAp(cpu);
        LocalApic.InitializeApplicationProcessor();
        Processor.Xchg(&cpu->ApplicationProcessorReady, 1);
        while (cpu->ApplicationProcessorGo == 0) Processor.Pause();
        Processor.Sti();
        while (true) Processor.Hlt();
    }

    private static bool StartProcessor(uint apicId)
    {
        if (!KernelHeap.TryAllocateZeroed(out PerCpu* cpu)) return false;
        if (!KernelStack.TryAllocate(Scheduler.StackPages, out PhysicalAddress guard, out PhysicalAddress top)) return false;

        Thread* idle = Scheduler.CreateApplicationProcessorIdleThread(guard, top);
        if (idle == null) return false;

        cpu->Self = cpu;
        cpu->Id = Processor.Count;
        cpu->ApicId = apicId;
        cpu->Idle = idle;
        idle->Home = cpu->Id;

        if (PageTables.IsPcidEnabled)
        {
            cpu->PcidSeen = KernelHeap.AllocateZeroed<ulong>(128);
            if (cpu->PcidSeen == null) return false;
        }

        cpu->Current = idle;
        cpu->Cr3 = PageTables.KernelPml4.Value;
        cpu->KernelRsp = top.Value;
        cpu->Idling = 1;
        if (!Processor.BuildApplicationProcessorTables(cpu)) return false;

        s_pendingAp = cpu;
        *(ulong*)(TrampolineAddress + DataStack) = top.Value;

        uint vector = (uint)(TrampolineAddress >> 12);
        LocalApic.SendRawIpi(apicId, 0x4500);
        Scheduler.Sleep(10);
        LocalApic.SendRawIpi(apicId, 0x4600 | vector);
        LocalApic.DelayMicroseconds(200);
        LocalApic.SendRawIpi(apicId, 0x4600 | vector);

        TscDeadline resendAt = TscDeadline.AfterMilliseconds(200);
        TscDeadline abortAt = TscDeadline.AfterMilliseconds(600);
        bool resent = false;

        while (cpu->ApplicationProcessorReady == 0)
        {
            if (!resent && resendAt.IsExpired)
            {
                LocalApic.SendRawIpi(apicId, 0x4600 | vector);
                resent = true;
            }
            if (abortAt.IsExpired)
            {
                LocalApic.SendRawIpi(apicId, 0x4500);
                return false;
            }
            Processor.Pause();
        }

        Processor.Table[cpu->Id] = cpu;
        Processor.Xchg(&cpu->TlbShootdownAcknowledged, 0);
        Processor.Count++;
        Processor.Xchg(&cpu->ApplicationProcessorGo, 1);
        return true;
    }
}
