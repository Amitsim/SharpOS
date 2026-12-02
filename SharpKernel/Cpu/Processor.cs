// Low-level x86-64 CPU primitives, hand-assembled GDT/IDT/ISR/syscall stubs, and interrupt dispatch.
//
// Stub code page layout:
//   0x000..0x0FF  helpers (lgdt, lidt, cli, sti, hlt, int3, in/out, cr2/cr3/cr4, atomic xadd/xchg, memcpy/memset)
//   0x100..0x3FF  52 static ISR stubs, 16 bytes each (vectors 0..51)
//   0x440..0x600  per-CPU fast accessors, string/atomic ops, cpuid
//   0x500..       common ISR save/dispatch/restore path
//   0x680..       syscall entry/exit stub (emitted by Syscall.Emit)
//   0x900..0xCFF  64 dynamic MSI-X ISR stubs (vectors 64..127)

using System.Runtime.InteropServices;
using SharpKernel.Boot;
using SharpKernel.Console;
using SharpKernel.Devices;
using SharpKernel.Cpu;
using SharpKernel.Processes;
using SharpKernel.Memory;

namespace SharpKernel.Cpu;

/// <summary>
/// CPU register state pushed on the kernel stack by the common ISR stub and hardware interrupt frame.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct InterruptFrame
{
    public ulong R15, R14, R13, R12, R11, R10, R9, R8;
    public ulong Rdi, Rsi, Rbp, Rbx, Rdx, Rcx, Rax;
    public ulong Vector, ErrorCode;
    public ulong Rip, Cs, Rflags, Rsp, Ss;
}

/// <summary>Low-level x86-64 CPU instruction wrappers, descriptor tables, stub code page, and interrupt dispatch.</summary>
internal static unsafe class Processor
{
    public const uint RescheduleVector = 49;
    public const uint TlbShootdownVector = 50;
    public const uint HaltVector = 51;

    private static byte* s_codePage;
    private static ulong s_gdtPage;
    private static ulong s_idtPage;
    private static ulong s_tssPage;

    public static bool IsReady { get; set; }
    public static bool IsTimerDead { get; set; }
    internal static bool IsGsReady { get; set; }
    internal static bool IsPanicking { get; set; }
    internal static ulong EarlyTicks { get; set; }
    internal static ulong RescheduleIpis { get; set; }
    internal static ulong TlbIpis { get; set; }

    internal static PerCpu* BootstrapProcessor { get; set; }
    internal static PerCpu** Table { get; set; }
    public static uint Count { get; set; }

    public static ulong Ticks => Clock.IsReady ? Clock.GetTicks() : EarlyTicks;
    public static uint IrqDepth => IsGsReady ? ReadIrqDepth() : 0;

    private static void* StubAt(int offset) => s_codePage + offset;

    // Fast per-CPU accessors embedded in machine code stubs
    internal static PerCpu* Current => ((delegate* unmanaged<PerCpu*>)StubAt(StubOffset.Current))();
    public static Thread* CurrentThread => ((delegate* unmanaged<Thread*>)StubAt(StubOffset.CurrentThread))();
    private static uint ReadIrqDepth() => ((delegate* unmanaged<uint>)StubAt(StubOffset.IrqDepth))();
    internal static void IrqEnter() { if (IsGsReady) Current->IrqDepth++; }

    internal static bool IsPml4InUse(ulong pml4)
    {
        for (uint i = 0; i < Count; i++)
        {
            if (Table[i]->Cr3 == pml4) return true;
        }
        return false;
    }

    internal static void HaltOthers()
    {
        if (Count > 1 && LocalApic.IsActive)
        {
            LocalApic.SendNmiToOtherProcessors();
        }
    }

    // ------------------------------------------------------------ CPU Instruction Wrappers

    /// <summary>Clears the interrupt flag (<c>CLI</c>).</summary>
    public static void Cli() => ((delegate* unmanaged<void>)StubAt(StubOffset.Cli))();
    /// <summary>Sets the interrupt flag (<c>STI</c>).</summary>
    public static void Sti() => ((delegate* unmanaged<void>)StubAt(StubOffset.Sti))();
    /// <summary>Halts the CPU until the next enabled interrupt (<c>HLT</c>).</summary>
    public static void Hlt() => ((delegate* unmanaged<void>)StubAt(StubOffset.Hlt))();
    /// <summary>Triggers a software breakpoint trap (<c>INT 3</c>).</summary>
    public static void Int3() => ((delegate* unmanaged<void>)StubAt(StubOffset.Int3))();
    /// <summary>Writes a byte to an x86 I/O port.</summary>
    public static void WritePortByte(ushort port, byte value) => ((delegate* unmanaged<uint, uint, void>)StubAt(StubOffset.OutByte))(port, value);
    /// <summary>Reads a byte from an x86 I/O port.</summary>
    public static byte ReadPortByte(ushort port) => ((delegate* unmanaged<uint, byte>)StubAt(StubOffset.InByte))(port);
    /// <summary>Reads control register CR0.</summary>
    public static ulong ReadCr0() => ((delegate* unmanaged<ulong>)StubAt(StubOffset.ReadCr0))();
    /// <summary>Reads the page-fault linear address in CR2.</summary>
    public static ulong ReadCr2() => ((delegate* unmanaged<ulong>)StubAt(StubOffset.ReadCr2))();
    /// <summary>Reads the active PML4 physical base address in CR3.</summary>
    public static ulong ReadCr3() => ((delegate* unmanaged<ulong>)StubAt(StubOffset.ReadCr3))();
    /// <summary>Reads control register CR4.</summary>
    public static ulong ReadCr4() => ((delegate* unmanaged<ulong>)StubAt(StubOffset.ReadCr4))();
    /// <summary>Writes CR3 to switch page tables or flush non-global TLB entries.</summary>
    public static void WriteCr3(ulong value) => ((delegate* unmanaged<ulong, void>)StubAt(StubOffset.WriteCr3))(value);
    /// <summary>Writes control register CR4.</summary>
    public static void WriteCr4(ulong value) => ((delegate* unmanaged<ulong, void>)StubAt(StubOffset.WriteCr4))(value);
    /// <summary>Emits a <c>PAUSE</c> spin-loop hint.</summary>
    public static void Pause() => ((delegate* unmanaged<void>)StubAt(StubOffset.Pause))();
    /// <summary>Reads the 64-bit CPU timestamp counter (<c>RDTSC</c>).</summary>
    public static ulong ReadTsc() => ((delegate* unmanaged<ulong>)StubAt(StubOffset.Rdtsc))();
    /// <summary>Reads a 64-bit model-specific register (<c>RDMSR</c>).</summary>
    public static ulong ReadMsr(uint msr) => ((delegate* unmanaged<uint, ulong>)StubAt(StubOffset.Rdmsr))(msr);
    /// <summary>Writes a 64-bit model-specific register (<c>WRMSR</c>).</summary>
    public static void WriteMsr(uint msr, ulong value) => ((delegate* unmanaged<uint, ulong, void>)StubAt(StubOffset.Wrmsr))(msr, value);
    /// <summary>Reads a 32-bit doubleword from an x86 I/O port.</summary>
    public static uint ReadPortUInt32(ushort port) => ((delegate* unmanaged<uint, uint>)StubAt(StubOffset.InUInt32))(port);
    /// <summary>Writes a 32-bit doubleword to an x86 I/O port.</summary>
    public static void WritePortUInt32(ushort port, uint value) => ((delegate* unmanaged<uint, uint, void>)StubAt(StubOffset.OutUInt32))(port, value);
    /// <summary>Invalidates the TLB entry for <paramref name="address"/> (<c>INVLPG</c>).</summary>
    public static void Invlpg(ulong address) => ((delegate* unmanaged<ulong, void>)StubAt(StubOffset.Invlpg))(address);
    /// <summary>Returns the current RFLAGS register value.</summary>
    public static ulong SaveFlags() => ((delegate* unmanaged<ulong>)StubAt(StubOffset.SaveFlags))();
    /// <summary>Restores the RFLAGS register value.</summary>
    public static void RestoreFlags(ulong flags) => ((delegate* unmanaged<ulong, void>)StubAt(StubOffset.RestoreFlags))(flags);
    /// <summary>Atomically exchanges <paramref name="value"/> with the 32-bit integer at <paramref name="ptr"/> and returns the previous value.</summary>
    public static uint Xchg(uint* ptr, uint value) => ((delegate* unmanaged<uint*, uint, uint>)StubAt(StubOffset.Xchg))(ptr, value);
    /// <summary>Triggers software interrupt 0x30 to enter the scheduler voluntarily.</summary>
    public static void SoftYield() => ((delegate* unmanaged<void>)StubAt(StubOffset.SoftYield))();
    /// <summary>Loads the Task Register with <paramref name="selector"/> (<c>LTR</c>).</summary>
    public static void Ltr(ushort selector) => ((delegate* unmanaged<uint, void>)StubAt(StubOffset.Ltr))(selector);

    // MS x64 ABI helpers: arguments in rcx, rdx, r8
    internal static void Memcpy(void* destination, void* source, ulong count) => ((delegate* unmanaged<void*, void*, ulong, void>)StubAt(StubOffset.Memcpy))(destination, source, count);
    internal static void Memset(void* destination, byte value, ulong count) => ((delegate* unmanaged<void*, ulong, ulong, void>)StubAt(StubOffset.Memset))(destination, value, count);

    /// <summary>Writes back and invalidates all CPU caches (<c>WBINVD</c>).</summary>
    public static void Wbinvd() => ((delegate* unmanaged<void>)StubAt(StubOffset.Wbinvd))();
    /// <summary>Atomically adds <paramref name="delta"/> to the 64-bit value at <paramref name="ptr"/> and returns the previous value.</summary>
    public static ulong Xadd(ulong* ptr, ulong delta) => ((delegate* unmanaged<ulong*, ulong, ulong>)StubAt(StubOffset.Xadd64))(ptr, delta);
    /// <summary>Atomically adds <paramref name="delta"/> to the 32-bit value at <paramref name="ptr"/> and returns the previous value.</summary>
    public static uint Xadd(uint* ptr, uint delta) => ((delegate* unmanaged<uint*, uint, uint>)StubAt(StubOffset.Xadd32))(ptr, delta);
    /// <summary>Executes <c>CPUID</c> for <paramref name="leaf"/> and writes EAX/EBX/ECX/EDX to <paramref name="results"/>.</summary>
    public static void Cpuid(uint leaf, uint* results) => ((delegate* unmanaged<uint, uint*, void>)StubAt(StubOffset.Cpuid))(leaf, results);
    /// <summary>Switches RSP to <paramref name="top"/> and invokes <paramref name="entry"/>.</summary>
    public static void CallOnStack(ulong top, void* entry) => ((delegate* unmanaged<ulong, void*, void>)StubAt(StubOffset.CallOnStack))(top, entry);

    /// <summary>Flushes all TLB entries, including global pages, by toggling CR4.PGE.</summary>
    public static void FlushGlobalTlb()
    {
        ulong cr4 = ReadCr4();
        WriteCr4(cr4 ^ 0x80UL); // Toggling Page Global Enable (PGE) flushes all TLB entries
        WriteCr4(cr4);
    }

    /// <summary>Updates the current CPU syscall kernel stack pointer and TSS RSP0.</summary>
    public static void SetKernelStack(ulong top)
    {
        PerCpu* cpu = Current;
        cpu->KernelRsp = top;
        *(ulong*)(cpu->Tss + 4) = top;
    }

    /// <summary>Verifies that timer interrupts are incrementing <see cref="Ticks"/> within 750 ms.</summary>
    public static bool CheckTimer()
    {
        ulong startTick = Ticks;
        TscDeadline timeout = TscDeadline.AfterMilliseconds(750);
        while (Ticks == startTick)
        {
            if (timeout.IsExpired)
            {
                IsTimerDead = true;
                return false;
            }
        }
        return true;
    }

    // ------------------------------------------------------------ Stub Emission & Initialization

    private static int ParseHexNibble(char c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;

    internal static byte* EmitBytes(byte* destination, string hex)
    {
        int high = -1;
        for (int i = 0; i < hex.Length; i++)
        {
            char ch = hex[i];
            if (ch == ' ') continue;
            int nibble = ParseHexNibble(ch);
            if (high < 0)
            {
                high = nibble;
            }
            else
            {
                *destination++ = (byte)((high << 4) | nibble);
                high = -1;
            }
        }
        return destination;
    }

    /// <summary>
    /// Allocates and emits all GDT/IDT/ISR/syscall machine-code stubs prior to <c>ExitBootServices</c>.
    /// </summary>
    public static bool Prepare(EfiBootServices* bootServices)
    {
        ulong codeAddr = 0;
        if (EfiStatus.IsError(bootServices->AllocatePages(EfiAllocateType.AnyPages, EfiMemoryType.LoaderCode, 1, &codeAddr)))
        {
            return false;
        }

        MemoryOperations.Zero((void*)codeAddr, PhysicalMemoryAllocator.PageSize);
        s_codePage = (byte*)codeAddr;
        byte* p = s_codePage;

        // lgdt helper stub (offset 0x00)
        EmitBytes(p + StubOffset.Lgdt,
            "FA 0F0111 418ED8 418EC0 418ED0 0FB7D2 52 488D0503000000 50 48CB C3");
        // lidt helper stub (offset 0x40)
        EmitBytes(p + StubOffset.Lidt, "0F0119 C3");
        EmitBytes(p + StubOffset.Cli, "FA C3"); // cli
        EmitBytes(p + StubOffset.Sti, "FB C3"); // sti
        EmitBytes(p + StubOffset.Hlt, "F4 C3"); // hlt
        EmitBytes(p + StubOffset.Int3, "CC C3"); // int3
        EmitBytes(p + StubOffset.OutByte, "89D0 89CA EE C3"); // out
        EmitBytes(p + StubOffset.InByte, "89CA 31C0 EC C3"); // in
        EmitBytes(p + StubOffset.ReadCr2, "0F20D0 C3"); // mov rax, cr2
        EmitBytes(p + StubOffset.ReadCr3, "0F20D8 C3"); // mov rax, cr3
        EmitBytes(p + StubOffset.WriteCr3, "0F22D9 C3"); // mov cr3, rcx
        EmitBytes(p + StubOffset.Pause, "F390 C3"); // pause
        EmitBytes(p + StubOffset.Rdtsc, "0F31 48C1E220 4809D0 C3"); // rdtsc
        EmitBytes(p + StubOffset.Rdmsr, "0F32 48C1E220 4809D0 C3"); // rdmsr
        EmitBytes(p + StubOffset.Wrmsr, "4889D0 48C1EA20 0F30 C3"); // wrmsr
        EmitBytes(p + StubOffset.InUInt32, "89CA ED C3"); // in32
        EmitBytes(p + StubOffset.OutUInt32, "89D0 89CA EF C3"); // out32
        EmitBytes(p + StubOffset.CallOnStack, "4889CC 4831ED 4883EC20 FFD2 F4 EBFD"); // CallOnStack
        EmitBytes(p + StubOffset.Invlpg, "0F0139 C3"); // invlpg
        EmitBytes(p + StubOffset.SaveFlags, "9C 58 C3"); // SaveFlags
        EmitBytes(p + StubOffset.RestoreFlags, "51 9D C3"); // RestoreFlags
        EmitBytes(p + StubOffset.Xchg, "89D0 8701 C3"); // Xchg
        EmitBytes(p + StubOffset.SoftYield, "CD30 C3"); // SoftYield

        // 52 static ISR entry stubs, 16 bytes each
        byte* commonStub = p + StubOffset.CommonIsr;
        for (int v = 0; v < 52; v++)
        {
            byte* stub = p + StubOffset.StaticIsrBase + v * 16;
            bool hasErrorCode = v == 8 || (v >= 10 && v <= 14) || v == 17 || v == 21 || v == 29 || v == 30;
            stub[0] = hasErrorCode ? (byte)0x90 : (byte)0x6A;
            stub[1] = hasErrorCode ? (byte)0x90 : (byte)0x00;
            stub[2] = 0x6A;
            stub[3] = (byte)v;
            stub[4] = 0xE9;
            *(int*)(stub + 5) = (int)(commonStub - (stub + 9));
            for (int i = 9; i < 16; i++) stub[i] = 0xCC;
        }

        // Dynamic MSI-X ISR stubs (vectors 64..127)
        for (uint v = InterruptObject.FirstVector; v < InterruptObject.FirstVector + InterruptObject.VectorCount; v++)
        {
            byte* stub = p + InterruptObject.StubBaseOffset + (v - InterruptObject.FirstVector) * 16;
            stub[0] = 0x6A;
            stub[1] = 0x00;
            stub[2] = 0x6A;
            stub[3] = (byte)v;
            stub[4] = 0xE9;
            *(int*)(stub + 5) = (int)(commonStub - (stub + 9));
            for (int i = 9; i < 16; i++) stub[i] = 0xCC;
        }

        // Common ISR path: save GPRs + FPU/SSE state, call DispatchInterrupt(frame)
        void* dispatchHandler = (void*)(delegate*<InterruptFrame*, ulong>)&DispatchInterrupt;
        byte* q = EmitBytes(commonStub,
            "F644241803 7403 0F01F8 " + // test byte [rsp+24], 3; jz +3; swapgs (if came from ring 3)
            "FC " + // cld
            "50 51 52 53 55 56 57 " +
            "4150 4151 4152 4153 4154 4155 4156 4157 " +
            "4889E1 4881EC00020000 4883E4F0 0FAE0424 4883EC20 48B8");
        *(ulong*)q = (ulong)dispatchHandler;
        q += 8;

        EmitBytes(q,
            "FFD0 " + // call DispatchInterrupt
            "488DA000FEFFFF 4883E4F0 0FAE0C24 4889C4 " +
            "65488B0C2558000000 4885C9 7413 " +
            "C70100000000 6548C7042558000000 00000000 " +
            "415F 415E 415D 415C 415B 415A 4159 4158 " +
            "5F 5E 5D 5B 5A 59 58 4883C410 " +
            "F644240803 7403 0F01F8 48CF"); // swapgs if returning to ring 3, then iretq

        EmitBytes(p + StubOffset.Ltr, "0F00D9 C3"); // ltr helper

        // Per-CPU and utility accessor stubs
        EmitBytes(p + StubOffset.Current, "65488B042510000000 C3"); // Current (gs:[0x10])
        EmitBytes(p + StubOffset.CurrentThread, "65488B042518000000 C3"); // CurrentThread (gs:[0x18])
        EmitBytes(p + StubOffset.IrqDepth, "658B042538000000 C3"); // IrqDepth (gs:[0x38])
        EmitBytes(p + StubOffset.ReadCr0, "0F20C0 C3"); // ReadCr0
        EmitBytes(p + StubOffset.ReadCr4, "0F20E0 C3"); // ReadCr4
        EmitBytes(p + StubOffset.Memcpy, "57 56 4889CF 4889D6 4C89C1 F3A4 5E 5F C3"); // Memcpy
        EmitBytes(p + StubOffset.Memset, "57 88D0 4889CF 4C89C1 F3AA 5F C3"); // Memset
        EmitBytes(p + StubOffset.Wbinvd, "0F09 C3"); // Wbinvd
        EmitBytes(p + StubOffset.Xadd64, "F0 480FC1 11 4889D0 C3"); // Xadd 64-bit
        EmitBytes(p + StubOffset.Xadd32, "F0 0FC1 11 89D0 C3"); // Xadd 32-bit
        EmitBytes(p + StubOffset.Cpuid, "53 4989D0 89C8 31C9 0FA2 418900 41895804 41894808 4189500C 5B C3"); // Cpuid
        EmitBytes(p + StubOffset.WriteCr4, "0F22E1 C3"); // WriteCr4

        Syscall.Emit(s_codePage);

        s_gdtPage = PhysicalMemoryAllocator.AllocatePage().Value;
        s_idtPage = PhysicalMemoryAllocator.AllocatePage().Value;
        s_tssPage = PhysicalMemoryAllocator.AllocatePage().Value;
        ulong pcPage = PhysicalMemoryAllocator.AllocatePage().Value;
        ulong tablePage = PhysicalMemoryAllocator.AllocatePage().Value;

        if (s_gdtPage == 0 || s_idtPage == 0 || s_tssPage == 0 || pcPage == 0 || tablePage == 0 || !Keyboard.Initialize())
            return false;

        PhysicalMemoryAllocator.ZeroPages(new PhysicalAddress(s_gdtPage), 1);
        PhysicalMemoryAllocator.ZeroPages(new PhysicalAddress(s_idtPage), 1);
        PhysicalMemoryAllocator.ZeroPages(new PhysicalAddress(s_tssPage), 1);
        PhysicalMemoryAllocator.ZeroPages(new PhysicalAddress(pcPage), 1);
        PhysicalMemoryAllocator.ZeroPages(new PhysicalAddress(tablePage), 1);

        BootstrapProcessor = (PerCpu*)pcPage;
        Table = (PerCpu**)tablePage;
        BootstrapProcessor->Self = BootstrapProcessor;
        BootstrapProcessor->Id = 0;
        BootstrapProcessor->Tss = s_tssPage;
        BootstrapProcessor->Gdt = s_gdtPage;
        Table[0] = BootstrapProcessor;
        Count = 1;

        Smp.ReserveTrampoline(bootServices);
        IsReady = true;
        return true;
    }

    private const ulong IstStackPages = 4;

    // TSS IST1..IST3 live at +0x24, +0x2C, +0x34
    private static bool AllocateIstStacks(ulong tssPhysical)
    {
        for (ulong i = 0; i < 3; i++)
        {
            if (!KernelStack.TryAllocate(IstStackPages, out _, out PhysicalAddress top)) return false;
            *(ulong*)(tssPhysical + 0x24 + i * 8) = top.Value;
        }
        return true;
    }

    private static void SetIdtIst(int vector, byte ist) =>
        *((byte*)s_idtPage + vector * 16 + 4) = ist;

    /// <summary>Gives the BSP dedicated #DF/NMI/#MC stacks. Needs paging up (guard pages).</summary>
    internal static bool EnableIst()
    {
        if (!AllocateIstStacks(s_tssPage)) return false;   // TSS first, then the gates
        SetIdtIst(8, 1);    // #DF
        SetIdtIst(2, 2);    // NMI
        SetIdtIst(18, 3);   // #MC
        return true;
    }

    internal static bool BuildApplicationProcessorTables(PerCpu* cpu)
    {
        PhysicalAddress gdt = PhysicalMemoryAllocator.AllocatePage();
        PhysicalAddress tss = PhysicalMemoryAllocator.AllocatePage();
        if (gdt.IsZero || tss.IsZero)
        {
            if (!gdt.IsZero) PhysicalMemoryAllocator.Free(gdt, 1);
            if (!tss.IsZero) PhysicalMemoryAllocator.Free(tss, 1);
            return false;
        }

        PhysicalMemoryAllocator.ZeroPages(gdt, 1);
        PhysicalMemoryAllocator.ZeroPages(tss, 1);

        if (!AllocateIstStacks(tss.Value))
        {
            PhysicalMemoryAllocator.Free(gdt, 1);
            PhysicalMemoryAllocator.Free(tss, 1);
            return false;
        }

        ulong* src = (ulong*)s_gdtPage;
        ulong* dst = gdt.ToPointer<ulong>();
        for (int i = 0; i < 5; i++) dst[i] = src[i];

        *(ushort*)(tss.Value + 102) = 104;
        *(ulong*)(tss.Value + 4) = cpu->KernelRsp;
        dst[5] = 0x67UL | ((tss.Value & 0xFFFFFF) << 16) | (0x89UL << 40) | (((tss.Value >> 24) & 0xFF) << 56);
        dst[6] = tss.Value >> 32;

        byte* gdtr = (byte*)gdt.Value + 0x100;
        *(ushort*)gdtr = 7 * 8 - 1;
        *(ulong*)(gdtr + 2) = gdt.Value;

        byte* idtr = (byte*)gdt.Value + 0x120;
        *(ushort*)idtr = 4095;
        *(ulong*)(idtr + 2) = s_idtPage;

        cpu->Gdt = gdt.Value;
        cpu->Tss = tss.Value;
        return true;
    }

    /// <summary>Installs the BSP GDT, IDT, TSS, GS_BASE, SYSCALL MSRs, remapped PIC, and 100 Hz PIT.</summary>
    public static void InstallBsp()
    {
        Cli();
        ConfigurePat();

        ulong* gdt = (ulong*)s_gdtPage;
        gdt[0] = 0;
        gdt[1] = 0x00AF9A000000FFFFUL; // Kernel 64-bit code segment
        gdt[2] = 0x00CF92000000FFFFUL; // Kernel data segment
        gdt[3] = 0x00CFF2000000FFFFUL; // User data segment
        gdt[4] = 0x00AFFA000000FFFFUL; // User 64-bit code segment
        *(ushort*)(s_tssPage + 102) = 104;

        gdt[5] = 0x67UL | ((s_tssPage & 0xFFFFFF) << 16) | (0x89UL << 40) | (((s_tssPage >> 24) & 0xFF) << 56);
        gdt[6] = s_tssPage >> 32;

        byte* gdtr = (byte*)s_gdtPage + 0x100;
        *(ushort*)gdtr = 7 * 8 - 1;
        *(ulong*)(gdtr + 2) = s_gdtPage;
        ((delegate* unmanaged<void*, ushort, ushort, void>)StubAt(StubOffset.Lgdt))(gdtr, 0x08, 0x10);

        for (int v = 0; v < 52; v++)
        {
            SetIdtGate(v, (ulong)(s_codePage + StubOffset.StaticIsrBase + v * 16));
        }

        for (uint v = InterruptObject.FirstVector; v < InterruptObject.FirstVector + InterruptObject.VectorCount; v++)
        {
            SetIdtGate((int)v, (ulong)(s_codePage + InterruptObject.StubBaseOffset + (v - InterruptObject.FirstVector) * 16));
        }

        byte* idtr = (byte*)s_gdtPage + 0x120;
        *(ushort*)idtr = 4095;
        *(ulong*)(idtr + 2) = s_idtPage;
        ((delegate* unmanaged<void*, void>)StubAt(StubOffset.Lidt))(idtr);

        Ltr(0x28);
        WriteMsr(Msr.GsBase, (ulong)BootstrapProcessor);
        WriteMsr(Msr.KernelGsBase, 0);
        IsGsReady = true;

        EnableSyscallAndNx();
        RemapLegacyPic();
        StartPit(100);
        EnableCr4Hardening();
    }

    internal static void InitializeAp(PerCpu* cpu)
    {
        ((delegate* unmanaged<void*, ushort, ushort, void>)StubAt(StubOffset.Lgdt))((byte*)cpu->Gdt + 0x100, 0x08, 0x10);
        ((delegate* unmanaged<void*, void>)StubAt(StubOffset.Lidt))((byte*)cpu->Gdt + 0x120);
        Ltr(0x28);
        EnableSyscallAndNx();
        WriteMsr(Msr.FsBase, 0);
        ConfigurePat();
        if (PageTables.IsPcidEnabled)
        {
            WriteCr4(ReadCr4() | (1UL << 17));
        }
        EnableCr4Hardening();
    }

    private static void EnableCr4Hardening()
    {
        uint* r = stackalloc uint[4];
        Cpuid(0, r);
        if (r[0] < 7) return;                 // no leaf 7

        Cpuid(7, r);                          // subleaf 0
        ulong cr4 = ReadCr4();
        if ((r[1] & (1u << 7)) != 0) cr4 |= 1UL << 20;   // SMEP
        if ((r[2] & (1u << 2)) != 0) cr4 |= 1UL << 11;   // UMIP
        WriteCr4(cr4);
    }

    private static void EnableSyscallAndNx()
    {
        WriteMsr(Msr.Efer, ReadMsr(Msr.Efer) | 1UL | (1UL << 11));
        WriteMsr(Msr.Star, (0x10UL << 48) | (0x08UL << 32));
        WriteMsr(Msr.Lstar, (ulong)(s_codePage + Syscall.EntryOffset));
        WriteMsr(Msr.Sfmask, 0x44700);
    }

    private static void ConfigurePat()
    {
        ulong pat = ReadMsr(Msr.Pat);
        WriteMsr(Msr.Pat, (pat & ~0xFF00UL) | 0x0100UL); // PA1: WT -> WC
        Wbinvd();
    }

    private static void SetIdtGate(int vector, ulong handler)
    {
        byte* entry = (byte*)s_idtPage + vector * 16;
        *(ushort*)(entry + 0) = (ushort)handler;
        *(ushort*)(entry + 2) = 0x08;
        entry[4] = 0;
        entry[5] = 0x8E;
        *(ushort*)(entry + 6) = (ushort)(handler >> 16);
        *(uint*)(entry + 8) = (uint)(handler >> 32);
        *(uint*)(entry + 12) = 0;
    }

    private static void IOWait() => WritePortByte(0x80, 0);

    private static void RemapLegacyPic()
    {
        WritePortByte(0x20, 0x11); IOWait(); WritePortByte(0xA0, 0x11); IOWait();
        WritePortByte(0x21, 0x20); IOWait(); WritePortByte(0xA1, 0x28); IOWait();
        WritePortByte(0x21, 0x04); IOWait(); WritePortByte(0xA1, 0x02); IOWait();
        WritePortByte(0x21, 0x01); IOWait(); WritePortByte(0xA1, 0x01); IOWait();
        WritePortByte(0x21, 0xFC);
        WritePortByte(0xA1, 0xFF);
    }

    private static void StartPit(uint hz)
    {
        uint divisor = 1193182 / hz;
        WritePortByte(0x43, 0x36);
        WritePortByte(0x40, (byte)(divisor & 0xFF));
        WritePortByte(0x40, (byte)(divisor >> 8));
    }

    // ------------------------------------------------------------ Interrupt Dispatch

    private static ulong DispatchInterrupt(InterruptFrame* frame)
    {
        PerCpu* cpu = Current;
        cpu->IrqDepth++;
        ulong vector = frame->Vector;

        if (vector < 32)
        {
            if (vector == 2)
            {
                if (IsPanicking) { Cli(); while (true) Hlt(); }
                cpu->IrqDepth--;
                return (ulong)frame;
            }

            if ((frame->Cs & 3) == 3 && vector != 8 && vector != 18 && Scheduler.IsReady)
            {
                HandleUserFault(frame);
                cpu->IrqDepth--;
                return Scheduler.Schedule(frame);
            }

            HandleKernelException(frame);
            cpu->IrqDepth--;
            return (ulong)frame;
        }

        bool tick = false;
        if (vector == 48)
        {
            tick = true;
        }
        else if (LocalApic.IsActive)
        {
            if (vector == 47)
            {
                cpu->IrqDepth--;
                return (ulong)frame;
            }

            if (vector == 34)
            {
                cpu->Ticks++;
                if (cpu->Id == 0) EarlyTicks++;
                SystemInfoPage.Update();
                tick = true;
            }
            else if (vector == 33) Keyboard.OnIrq();
            else if (vector == 35) Mouse.OnIrq();
            else if (vector == RescheduleVector) { RescheduleIpis++; tick = true; }
            else if (vector == TlbShootdownVector) { TlbIpis++; PageTables.ServiceShootdownIpi(); }
            else if (vector == HaltVector) { LocalApic.SignalEndOfInterrupt(); Cli(); while (true) Hlt(); }
            else if (vector >= InterruptObject.FirstVector && vector < InterruptObject.FirstVector + InterruptObject.VectorCount)
            {
                InterruptObject.DispatchVector((uint)vector);
            }

            LocalApic.SignalEndOfInterrupt();
        }
        else
        {
            if (vector == 39)
            {
                cpu->IrqDepth--;
                return (ulong)frame;
            }

            if (vector == 32) { EarlyTicks++; SystemInfoPage.Update(); tick = true; }
            else if (vector == 33) Keyboard.OnIrq();

            if (vector >= 40) WritePortByte(0xA0, 0x20);
            WritePortByte(0x20, 0x20);
        }

        cpu->IrqDepth--;
        if (Scheduler.IsReady && (tick || cpu->NeedsReschedule != 0))
        {
            return Scheduler.Schedule(frame);
        }

        return (ulong)frame;
    }

    private static string GetExceptionName(ulong vector) => vector switch
    {
        0 => "#DE divide error",
        1 => "#DB debug",
        3 => "#BP breakpoint",
        6 => "#UD invalid opcode",
        8 => "#DF double fault",
        10 => "#TS invalid TSS",
        11 => "#NP segment not present",
        12 => "#SS stack fault",
        13 => "#GP general protection",
        14 => "#PF page fault",
        16 => "#MF x87 fault",
        17 => "#AC alignment check",
        19 => "#XM SIMD fault",
        _ => "exception",
    };

    private static void HandleUserFault(InterruptFrame* frame)
    {
        Current->UserFaults++;
        KernelConsole.Write("  [ring3] "); KernelConsole.Write(GetExceptionName(frame->Vector));
        KernelConsole.Write("  cpu "); KernelConsole.WriteDecimal(Current->Id);
        KernelConsole.Write("  thread "); KernelConsole.WriteDecimal((uint)Scheduler.Current->Id);
        KernelConsole.Write("  rip "); KernelConsole.WriteHex(frame->Rip);
        KernelConsole.Write("  cr2 "); KernelConsole.WriteHex(ReadCr2());
        KernelConsole.WriteHexLine("  err ", frame->ErrorCode);
        Scheduler.Current->State = ThreadState.Dead;
    }

    private static void HandleKernelException(InterruptFrame* frame)
    {
        if (frame->Vector == 3)
        {
            KernelConsole.WriteHexLine("  #BP at ", frame->Rip);
            return;
        }

        IsPanicking = true;
        FramebufferConsole.ResumeForPanic();
        HaltOthers();
        KernelConsole.ForegroundColor = FramebufferConsole.PackColor(255, 80, 80);
        KernelConsole.Write("\n*** CPU EXCEPTION ***\n");
        KernelConsole.Write("  "); KernelConsole.Write(GetExceptionName(frame->Vector));
        KernelConsole.Write("  (vec "); KernelConsole.WriteDecimal((uint)frame->Vector); KernelConsole.Write(")\n");
        KernelConsole.WriteHexLine("  rip ", frame->Rip);
        KernelConsole.WriteHexLine("  err ", frame->ErrorCode);
        KernelConsole.WriteHexLine("  cr2 ", ReadCr2());
        KernelConsole.WriteHexLine("  rsp ", frame->Rsp);
        KernelConsole.WriteHexLine("  rax ", frame->Rax);
        KernelConsole.WriteHexLine("  cr3 ", ReadCr3());
        KernelConsole.WriteHexLine("  kernel ", PageTables.KernelPml4.Value);
        KernelConsole.HaltForever();
    }
}