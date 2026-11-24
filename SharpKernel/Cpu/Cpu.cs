// Cpu.cs - step 7: hand-assembled stubs, GDT, IDT, PIC, PIT.
//
// All stubs use the MS x64 ABI (same as UEFI): args in rcx, rdx, r8; result in rax.
// Layout of the code page:
//   0x000..0x0FF  helpers (lgdt, lidt, cli, sti, hlt, int3, in/out, cr2/cr3)
//   0x100..0x3FF  48 ISR entry stubs, 16 bytes each (vectors 0..47)
//   0x400..       common ISR path: save regs, call Dispatch(frame), restore, iretq

// Must match the push order in the common stub (r15 pushed last = lowest address).
unsafe struct InterruptFrame
{
    public ulong R15, R14, R13, R12, R11, R10, R9, R8;
    public ulong Rdi, Rsi, Rbp, Rbx, Rdx, Rcx, Rax;
    public ulong Vector, ErrorCode;                 // pushed by our stubs / the CPU
    public ulong Rip, Cs, Rflags, Rsp, Ss;          // pushed by the CPU
}

static unsafe class Cpu
{
    public static bool Ready;
    public static ulong EarlyTicks;                                           // PIT / periodic ticks, until Clock.Init()
    public static ulong Ticks => Clock.Ready ? Clock.Ticks() : EarlyTicks;    // 10 ms units

    static byte* code;
    static ulong gdtPage, idtPage, tssPage;

    static void* Fn(int off) => code + off;

    public static bool TimerDead;
    public const uint VecResched = 49, VecTlb = 50, VecHalt = 51, VecNvme = 52;
    public static PerCpu* Bsp;
    public static PerCpu** Table;            // Count entries, Table[i]->Id == i
    public static uint Count;
    public static bool GsReady, Panicking;
    public static ulong ReschedIpis, TlbIpis;

    public static PerCpu* This() => ((delegate* unmanaged<PerCpu*>)Fn(0x440))();
    public static Thread* CurrentThread() => ((delegate* unmanaged<Thread*>)Fn(0x450))();
    static uint ReadIrqDepth() => ((delegate* unmanaged<uint>)Fn(0x460))();

    public static uint IrqDepth => GsReady ? ReadIrqDepth() : 0;
    public static void IrqEnter() { if (GsReady) This()->IrqDepth++; }      // Panic only (IF is off)

    public static bool PmlInUse(ulong pml4)
    {
        for (uint i = 0; i < Count; i++) if (Table[i]->Cr3 == pml4) return true;
        return false;
    }

    public static ulong Cr0() => ((delegate* unmanaged<ulong>)Fn(0x470))();
    public static ulong Cr4() => ((delegate* unmanaged<ulong>)Fn(0x478))();

    public static void HaltOthers()
    {
        if (Count > 1 && Apic.Active) Apic.NmiOthers();
    }

    // BSP, thread context. Allocates the AP's GDT + TSS (ltr marks a TSS descriptor busy, so each CPU needs its own).
    public static bool BuildApTables(PerCpu* pc)
    {
        ulong g = Pmm.AllocPage(), t = Pmm.AllocPage();
        if (g == 0 || t == 0)
        {
            if (g != 0) Pmm.Free(g, 1);
            if (t != 0) Pmm.Free(t, 1);
            return false;
        }
        Pmm.Zero(g, 1); Pmm.Zero(t, 1);

        ulong* src = (ulong*)gdtPage;
        ulong* d = (ulong*)g;
        for (int i = 0; i < 5; i++) d[i] = src[i];
        *(ushort*)(t + 102) = 104;
        *(ulong*)(t + 4) = pc->KernelRsp;
        d[5] = 0x67UL | ((t & 0xFFFFFF) << 16) | (0x89UL << 40) | (((t >> 24) & 0xFF) << 56);
        d[6] = t >> 32;

        byte* gd = (byte*)g + 0x100;
        *(ushort*)gd = 7 * 8 - 1;
        *(ulong*)(gd + 2) = g;
        byte* idt = (byte*)g + 0x120;
        *(ushort*)idt = 4095;
        *(ulong*)(idt + 2) = idtPage;

        pc->Gdt = g; pc->Tss = t;
        return true;
    }

    // On the AP, IF off, GS already set. Same state Install() gives the BSP.
    public static void ApInit(PerCpu* pc)
    {
        ((delegate* unmanaged<void*, ushort, ushort, void>)Fn(0x00))((byte*)pc->Gdt + 0x100, 0x08, 0x10);
        ((delegate* unmanaged<void*, void>)Fn(0x40))((byte*)pc->Gdt + 0x120);
        Ltr(0x28);
        Wrmsr(0xC0000080, Rdmsr(0xC0000080) | 1 | (1UL << 11));
        Wrmsr(0xC0000081, (0x10UL << 48) | (0x08UL << 32));
        Wrmsr(0xC0000082, (ulong)(code + Syscall.EntryOff));
        Wrmsr(0xC0000084, 0x44700);
        Wrmsr(0xC0000100, 0);                       // FS_BASE
        SetPat();
        if (Paging.PcidOn) WriteCr4(Cr4() | (1UL << 17));
    }

    static void SetPat()
    {
        ulong pat = Rdmsr(0x277);                        // default 0x0007040600070406
        Wrmsr(0x277, (pat & ~0xFF00UL) | 0x0100UL);      // PA1: WT (04) -> WC (01)
        Wbinvd();                                        // drop lines cached under the old type
    }

    // ------------------------------------------------------------ wrappers

    public static void Cli() => ((delegate* unmanaged<void>)Fn(0x50))();
    public static void Sti() => ((delegate* unmanaged<void>)Fn(0x54))();
    public static void Hlt() => ((delegate* unmanaged<void>)Fn(0x58))();
    public static void Int3() => ((delegate* unmanaged<void>)Fn(0x5C))();
    public static void Out(ushort port, byte v) => ((delegate* unmanaged<uint, uint, void>)Fn(0x60))(port, v);
    public static byte In(ushort port) => ((delegate* unmanaged<uint, byte>)Fn(0x70))(port);
    public static ulong Cr2() => ((delegate* unmanaged<ulong>)Fn(0x80))();
    public static ulong Cr3() => ((delegate* unmanaged<ulong>)Fn(0x88))();
    public static void WriteCr3(ulong v) => ((delegate* unmanaged<ulong, void>)Fn(0x90))(v);
    public static void Pause() => ((delegate* unmanaged<void>)Fn(0x98))();
    public static ulong Rdtsc() => ((delegate* unmanaged<ulong>)Fn(0xA0))();

    public static ulong Rdmsr(uint msr) => ((delegate* unmanaged<uint, ulong>)Fn(0xB0))(msr);
    public static void Wrmsr(uint msr, ulong v) => ((delegate* unmanaged<uint, ulong, void>)Fn(0xC0))(msr, v);
    public static uint In32(ushort port) => ((delegate* unmanaged<uint, uint>)Fn(0xD0))(port);
    public static void Out32(ushort port, uint v) => ((delegate* unmanaged<uint, uint, void>)Fn(0xE0))(port, v);

    // Switches RSP to `top` (16-aligned) and calls fn. Never returns.
    public static void CallOnStack(ulong top, void* fn) =>
        ((delegate* unmanaged<ulong, void*, void>)Fn(0xF0))(top, fn);

    public static void Invlpg(ulong addr) => ((delegate* unmanaged<ulong, void>)Fn(0x48))(addr);

    public static ulong SaveFlags() => ((delegate* unmanaged<ulong>)Fn(0x20))();
    public static void RestoreFlags(ulong f) => ((delegate* unmanaged<ulong, void>)Fn(0x28))(f);
    public static uint Xchg(uint* p, uint v) => ((delegate* unmanaged<uint*, uint, uint>)Fn(0x30))(p, v);
    public static void SoftYield() => ((delegate* unmanaged<void>)Fn(0x38))();
    public static void Ltr(ushort sel) => ((delegate* unmanaged<uint, void>)Fn(0x600))(sel);
    public static void Memcpy(void* dst, void* src, ulong n) => ((delegate* unmanaged<void*, void*, ulong, void>)Fn(0x480))(dst, src, n);
    public static void Memset(void* dst, byte v, ulong n)    => ((delegate* unmanaged<void*, ulong, ulong, void>)Fn(0x490))(dst, v, n);
    public static void Wbinvd()                              => ((delegate* unmanaged<void>)Fn(0x4A0))();
    public static ulong Xadd(ulong* p, ulong d) => ((delegate* unmanaged<ulong*, ulong, ulong>)Fn(0x4B0))(p, d);
    public static uint Xadd(uint* p, uint d)    => ((delegate* unmanaged<uint*, uint, uint>)Fn(0x4C0))(p, d);
    public static void Cpuid(uint leaf, uint* r) => ((delegate* unmanaged<uint, uint*, void>)Fn(0x4D0))(leaf, r);
    public static void WriteCr4(ulong v) => ((delegate* unmanaged<ulong, void>)Fn(0x4F0))(v);
    public static void FlushAll() { ulong c = Cr4(); WriteCr4(c ^ 0x80); WriteCr4(c); }   // toggling PGE flushes everything

    // Called by the scheduler on every switch: where the CPU lands on a ring 3 -> 0 transition.
    public static void SetKernelStack(ulong top)
    {
        PerCpu* pc = This();
        pc->KernelRsp = top;              // syscall entry reads gs:[8]
        *(ulong*)(pc->Tss + 4) = top;     // TSS.RSP0
    }

    // True if the PIT interrupt arrives within roughly half a second. Needs Sti().
    // Never uses Hlt, so a dead timer can't hang the machine.
    public static bool CheckTimer()
    {
        ulong t0 = Ticks;
        ulong s = Rdtsc();
        while (Ticks == t0)
            if (Rdtsc() - s > 1500000000UL) { TimerDead = true; return false; }
        return true;
    }

    // ------------------------------------------------------------ emit helpers

    static int Hex(char c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;

    // Writes a hex string ("FA 0F01 11") as bytes, spaces ignored. Returns the end pointer.
    public static byte* Put(byte* p, string hex)
    {
        int hi = -1;
        for (int i = 0; i < hex.Length; i++)
        {
            char c = hex[i];
            if (c == ' ') continue;
            int v = Hex(c);
            if (hi < 0) hi = v;
            else { *p++ = (byte)((hi << 4) | v); hi = -1; }
        }
        return p;
    }

    // ------------------------------------------------------------ BEFORE ExitBootServices

    // Needs boot services (AllocatePages) and Pmm.Init() done. Emits all code, allocates the
    // tables. Nothing is installed yet: the firmware's GDT/IDT stay live until Install().
    public static bool Prepare()
    {
        ulong a = 0;
        if (EfiStatus.IsError(Efi.ST->BootServices->AllocatePages(
                EfiAllocateType.AnyPages, EfiMemoryType.LoaderCode, 1, &a)))
            return false;
        Pmm.Zero(a, 1);
        code = (byte*)a;
        byte* p = code;

        // lgdt(void* desc /*rcx*/, ushort cs /*dx*/, ushort ds /*r8w*/)
        Put(p + 0x00,
            "FA " +                  // cli
            "0F0111 " +              // lgdt [rcx]
            "418ED8 418EC0 418ED0 " +// mov ds/es/ss, r8d
            "0FB7D2 " +              // movzx edx, dx
            "52 " +                  // push rdx          (new CS)
            "488D0503000000 " +      // lea rax,[rip+3]   (-> the ret below)
            "50 " +                  // push rax          (new RIP)
            "48CB " +                // retfq             (far return reloads CS)
            "C3");                   // ret
        Put(p + 0x40, "0F0119 C3");          // lidt [rcx]; ret
        Put(p + 0x50, "FA C3");              // cli
        Put(p + 0x54, "FB C3");              // sti
        Put(p + 0x58, "F4 C3");              // hlt
        Put(p + 0x5C, "CC C3");              // int3
        Put(p + 0x60, "89D0 89CA EE C3");    // out(port=ecx, value=edx): mov eax,edx; mov edx,ecx; out dx,al
        Put(p + 0x70, "89CA 31C0 EC C3");    // in(port=ecx): mov edx,ecx; xor eax,eax; in al,dx
        Put(p + 0x80, "0F20D0 C3");          // mov rax, cr2
        Put(p + 0x88, "0F20D8 C3");          // mov rax, cr3
        Put(p + 0x90, "0F22D9 C3");          // mov cr3, rcx
        Put(p + 0x98, "F390 C3");                    // pause
        Put(p + 0xA0, "0F31 48C1E220 4809D0 C3");    // rdtsc; shl rdx,32; or rax,rdx
        Put(p + 0xB0, "0F32 48C1E220 4809D0 C3");     // rdmsr(ecx) -> rax
        Put(p + 0xC0, "4889D0 48C1EA20 0F30 C3");     // wrmsr(ecx = msr, rdx = value): mov rax,rdx; shr rdx,32; wrmsr
        Put(p + 0xD0, "89CA ED C3");                  // in32(port = ecx): mov edx,ecx; in eax,dx
        Put(p + 0xE0, "89D0 89CA EF C3");     // out32(port = ecx, value = edx): mov eax,edx; mov edx,ecx; out dx,eax
        Put(p + 0xF0, "4889CC 4831ED 4883EC20 FFD2 F4 EBFD");  // mov rsp,rcx; xor ebp; sub rsp,32; call rdx; hlt; jmp
        Put(p + 0x48, "0F0139 C3");          // invlpg [rcx]; ret
        Put(p + 0x20, "9C 58 C3");             // pushfq; pop rax; ret                 -> SaveFlags()
        Put(p + 0x28, "51 9D C3");             // push rcx; popfq; ret                 -> RestoreFlags(f)
        Put(p + 0x30, "89D0 8701 C3");         // mov eax,edx; xchg [rcx],eax; ret     -> Xchg(ptr, value)
        Put(p + 0x38, "CD30 C3");              // int 0x30; ret                        -> SoftYield()

        // 52 entry stubs, 16 bytes each: [push 0 | nop nop] ; push vec ; jmp common
        byte* common = p + 0x500;
        for (int v = 0; v < 52; v++)
        {
            byte* s = p + 0x100 + v * 16;
            bool hasErr = v == 8 || (v >= 10 && v <= 14) || v == 17 || v == 21 || v == 29 || v == 30;
            s[0] = hasErr ? (byte)0x90 : (byte)0x6A;    // push 0 (fake error code)
            s[1] = hasErr ? (byte)0x90 : (byte)0x00;
            s[2] = 0x6A; s[3] = (byte)v;                // push vector
            s[4] = 0xE9;                                // jmp rel32
            *(int*)(s + 5) = (int)(common - (s + 9));
            for (int i = 9; i < 16; i++) s[i] = 0xCC;
        }

        byte* sv = p + 0x800;
        sv[0] = 0x6A; sv[1] = 0x00; sv[2] = 0x6A; sv[3] = (byte)VecNvme; sv[4] = 0xE9;
        *(int*)(sv + 5) = (int)(common - (sv + 9));
        for (int i = 9; i < 16; i++) sv[i] = 0xCC;

        for (uint v = Irqs.FirstVec; v < Irqs.FirstVec + Irqs.VecCount; v++)
        {
            byte* s = p + Irqs.StubBase + (v - Irqs.FirstVec) * 16;
            s[0] = 0x6A; s[1] = 0x00; s[2] = 0x6A; s[3] = (byte)v; s[4] = 0xE9;
            *(int*)(s + 5) = (int)(common - (s + 9));
            for (int i = 9; i < 16; i++) s[i] = 0xCC;
        }

        // Common path: save GPRs + FPU/SSE state, call Dispatch(frame) which returns the frame
        // to resume (the same one, or another thread's), restore from THAT frame, iretq.
        // The FPU area sits at align16(frame - 512), both when saving and when restoring.
        void* handler = (void*)(delegate*<InterruptFrame*, ulong>)&Dispatch;
        byte* q = Put(common,
            "F644241803 7403 0F01F8 " +                   // test byte [rsp+24],3 ; jz +3 ; swapgs   (came from ring 3)
            "FC " +                                       // cld
            "50 51 52 53 55 56 57 " +
            "4150 4151 4152 4153 4154 4155 4156 4157 " +
            "4889E1 " +
            "4881EC00020000 " +
            "4883E4F0 " +
            "0FAE0424 " +
            "4883EC20 " +
            "48B8");
        *(ulong*)q = (ulong)handler;
        q += 8;
        Put(q,
            "FFD0 " +
            "488DA000FEFFFF " +
            "4883E4F0 " +
            "0FAE0C24 " +
            "4889C4 " +                                   // mov rsp, rax: we are on the next thread's stack now
            "65488B0C2558000000 " +                       // mov rcx, gs:[0x58]      PrevOnCpu
            "4885C9 " +                                   // test rcx, rcx
            "7413 " +                                     // jz +19
            "C70100000000 " +                             // mov dword [rcx], 0      the old thread may now run elsewhere
            "6548C7042558000000 00000000 " +              // mov qword gs:[0x58], 0
            "415F 415E 415D 415C 415B 415A 4159 4158 " +
            "5F 5E 5D 5B 5A 59 58 " +
            "4883C410 " +
            "F644240803 7403 0F01F8 " +                   // test byte [rsp+8],3 ; jz +3 ; swapgs    (going to ring 3)
            "48CF");

        Put(p + 0x600, "0F00D9 C3");

        // per-CPU accessors (single instruction each, safe to call while preemptible)
        Put(p + 0x440, "65488B042510000000 C3");          // mov rax, gs:[0x10]   This()
        Put(p + 0x450, "65488B042518000000 C3");          // mov rax, gs:[0x18]   CurrentThread()
        Put(p + 0x460, "658B042538000000 C3");            // mov eax, gs:[0x38]   IrqDepth
        Put(p + 0x470, "0F20C0 C3");                       // Cr0(): mov rax, cr0
        Put(p + 0x478, "0F20E0 C3");                       // Cr4(): mov rax, cr4

        // MS x64 ABI: rcx, rdx, r8. rdi/rsi are callee-saved, hence the push/pop.
        Put(p + 0x480, "57 56 4889CF 4889D6 4C89C1 F3A4 5E 5F C3");   // memcpy(dst=rcx, src=rdx, n=r8)  16 bytes
        Put(p + 0x490, "57 88D0 4889CF 4C89C1 F3AA 5F C3");           // memset(dst=rcx, val=dl, n=r8)   13 bytes
        Put(p + 0x4A0, "0F09 C3");                                    // wbinvd (used in step 2)
        Put(p + 0x4B0, "F0 480FC1 11 4889D0 C3");   // lock xadd [rcx], rdx ; mov rax, rdx   (returns the OLD value)
        Put(p + 0x4C0, "F0 0FC1 11 89D0 C3");       // lock xadd [rcx], edx ; mov eax, edx
        Put(p + 0x4D0, "53 4989D0 89C8 31C9 0FA2 418900 41895804 41894808 4189500C 5B C3");   // cpuid(leaf=ecx, out=rdx)
        Put(p + 0x4F0, "0F22E1 C3");                                                         // mov cr4, rcx
        Syscall.Emit(code);

        gdtPage = Pmm.AllocPage();
        idtPage = Pmm.AllocPage();
        tssPage = Pmm.AllocPage();
        ulong pcPage = Pmm.AllocPage();
        ulong tbPage = Pmm.AllocPage();
        if (gdtPage == 0 || idtPage == 0 || tssPage == 0 || pcPage == 0 || tbPage == 0 || !Keyboard.Init()) return false;
        Pmm.Zero(gdtPage, 1); Pmm.Zero(idtPage, 1); Pmm.Zero(tssPage, 1); Pmm.Zero(pcPage, 1); Pmm.Zero(tbPage, 1);

        Bsp = (PerCpu*)pcPage;
        Table = (PerCpu**)tbPage;
        Bsp->Self = Bsp; Bsp->Id = 0; Bsp->Tss = tssPage; Bsp->Gdt = gdtPage;
        Table[0] = Bsp; Count = 1;

        Smp.Reserve();
        Ready = true;
        return true;
    }

    // ------------------------------------------------------------ AFTER ExitBootServices

    static void SetGate(int v, ulong handler)
    {
        byte* e = (byte*)idtPage + v * 16;
        *(ushort*)(e + 0) = (ushort)handler;
        *(ushort*)(e + 2) = 0x08;                 // kernel code selector
        e[4] = 0;                                 // IST = 0 (TSS/IST comes later)
        e[5] = 0x8E;                              // present, ring 0, 64-bit interrupt gate
        *(ushort*)(e + 6) = (ushort)(handler >> 16);
        *(uint*)(e + 8) = (uint)(handler >> 32);
        *(uint*)(e + 12) = 0;
    }

    // Interrupts stay disabled; call Sti() when you are ready.
    public static void Install()
    {
        Cli();
        SetPat();

        // GDT: null, 0x08 kernel code, 0x10 kernel data, 0x18 user data, 0x20 user code, 0x28 TSS (16 bytes)
        ulong* g = (ulong*)gdtPage;
        g[0] = 0;
        g[1] = 0x00AF9A000000FFFFUL;
        g[2] = 0x00CF92000000FFFFUL;
        g[3] = 0x00CFF2000000FFFFUL;          // DPL 3 data
        g[4] = 0x00AFFA000000FFFFUL;          // DPL 3 code, L = 1
        *(ushort*)(tssPage + 102) = 104;      // I/O bitmap offset beyond the limit: ring 3 can't touch ports
        ulong tb = tssPage;
        g[5] = 0x67UL | ((tb & 0xFFFFFF) << 16) | (0x89UL << 40) | (((tb >> 24) & 0xFF) << 56);
        g[6] = tb >> 32;

        byte* gd = (byte*)gdtPage + 0x100;    // descriptors live away from the table
        *(ushort*)gd = 7 * 8 - 1;
        *(ulong*)(gd + 2) = gdtPage;
        ((delegate* unmanaged<void*, ushort, ushort, void>)Fn(0x00))(gd, 0x08, 0x10);

        // IDT
        for (int v = 0; v < 52; v++)
            SetGate(v, (ulong)(code + 0x100 + v * 16));
        SetGate((int)VecNvme, (ulong)(code + 0x800));
        for (uint v = Irqs.FirstVec; v < Irqs.FirstVec + Irqs.VecCount; v++)
            SetGate((int)v, (ulong)(code + Irqs.StubBase + (v - Irqs.FirstVec) * 16));
        byte* idt = (byte*)gdtPage + 0x120;
        *(ushort*)idt = 4095;
        *(ulong*)(idt + 2) = idtPage;
        ((delegate* unmanaged<void*, void>)Fn(0x40))(idt);

        Ltr(0x28);
        Wrmsr(0xC0000101, (ulong)Bsp);     // GS_BASE        = PerCpu (kernel is running)
        Wrmsr(0xC0000102, 0);              // KERNEL_GS_BASE = the user's GS
        GsReady = true;

        // syscall / sysret
        Wrmsr(0xC0000080, Rdmsr(0xC0000080) | 1 | (1UL << 11));   // EFER.SCE | EFER.NXE
        Wrmsr(0xC0000081, (0x10UL << 48) | (0x08UL << 32));        // STAR: sysret base 0x10 -> SS 0x1B, CS 0x23
        Wrmsr(0xC0000082, (ulong)(code + Syscall.EntryOff));                  // LSTAR: entry stub
        Wrmsr(0xC0000084, 0x44700);                                // SFMASK: clear IF, DF, TF, NT, AC on entry

        RemapPic();
        StartPit(100);
    }

    static void IoWait() => Out(0x80, 0);

    // IRQ 0-7 -> vectors 0x20-0x27, IRQ 8-15 -> 0x28-0x2F. Only IRQ0 (PIT) and IRQ1 (keyboard) unmasked.
    static void RemapPic()
    {
        Out(0x20, 0x11); IoWait(); Out(0xA0, 0x11); IoWait();
        Out(0x21, 0x20); IoWait(); Out(0xA1, 0x28); IoWait();
        Out(0x21, 0x04); IoWait(); Out(0xA1, 0x02); IoWait();
        Out(0x21, 0x01); IoWait(); Out(0xA1, 0x01); IoWait();
        Out(0x21, 0xFC);
        Out(0xA1, 0xFF);
    }

    static void StartPit(uint hz)
    {
        uint div = 1193182 / hz;
        Out(0x43, 0x36);                          // channel 0, lo/hi byte, mode 3
        Out(0x40, (byte)(div & 0xFF));
        Out(0x40, (byte)(div >> 8));
    }

    // ------------------------------------------------------------ interrupt dispatch

    // Called from the common stub. Returns the frame to resume. Interrupt context: no Heap/Pmm/
    // Paging, no mutexes, no printing (except panic). All thread switches happen at the end, after EOI.
    static ulong Dispatch(InterruptFrame* f)
    {
        PerCpu* pc = This();
        pc->IrqDepth++;
        ulong v = f->Vector;

        if (v < 32)
        {
            if (v == 2)                                      // NMI: only ever sent by a panicking CPU
            {
                if (Panicking) { Cli(); while (true) Hlt(); }
                pc->IrqDepth--;
                return (ulong)f;
            }
            if ((f->Cs & 3) == 3 && v != 8 && v != 18 && Sched.Ready)
            {
                UserFault(f);
                pc->IrqDepth--;
                return Sched.Schedule(f);
            }
            Exception(f);
            pc->IrqDepth--;
            return (ulong)f;
        }

        bool tick = false;
        if (v == 48) tick = true;
        else if (Apic.Active)
        {
            if (v == 47) { pc->IrqDepth--; return (ulong)f; }
            if (v == 34) { pc->Ticks++; if (pc->Id == 0) EarlyTicks++; Info.Update(); tick = true; }
            else if (v == 33) Keyboard.OnIrq();
            else if (v == VecResched) { ReschedIpis++; tick = true; }
            else if (v == VecTlb) { TlbIpis++; Paging.ShootService(); }
            else if (v == VecHalt) { Apic.Eoi(); Cli(); while (true) Hlt(); }
            else if (v == VecNvme) Nvme.OnIrq();
            else if (v >= Irqs.FirstVec && v < Irqs.FirstVec + Irqs.VecCount) Irqs.OnVector((uint)v);
            Apic.Eoi();
        }
        else
        {
            if (v == 39) { pc->IrqDepth--; return (ulong)f; }
            if (v == 32) { EarlyTicks++; Info.Update(); tick = true; }
            else if (v == 33) Keyboard.OnIrq();
            if (v >= 40) Out(0xA0, 0x20);
            Out(0x20, 0x20);
        }

        pc->IrqDepth--;
        if (Sched.Ready && (tick || pc->NeedResched != 0)) return Sched.Schedule(f);
        return (ulong)f;
    }


    static string ExcName(ulong v)
    {
        if (v == 0) return "#DE divide error";
        if (v == 1) return "#DB debug";
        if (v == 3) return "#BP breakpoint";
        if (v == 6) return "#UD invalid opcode";
        if (v == 8) return "#DF double fault";
        if (v == 10) return "#TS invalid TSS";
        if (v == 11) return "#NP segment not present";
        if (v == 12) return "#SS stack fault";
        if (v == 13) return "#GP general protection";
        if (v == 14) return "#PF page fault";
        if (v == 16) return "#MF x87 fault";
        if (v == 17) return "#AC alignment check";
        if (v == 19) return "#XM SIMD fault";
        return "exception";
    }

    // Interrupt context: print and mark Dead, nothing else. Reap() frees the thread later.
    static void UserFault(InterruptFrame* f)
    {
        This()->UserFaults++;
        Efi.Print("  [ring3] "); Efi.Print(ExcName(f->Vector));
        Efi.Print("  cpu "); Efi.PrintDec(This()->Id);
        Efi.Print("  thread "); Efi.PrintDec((uint)Sched.Current->Id);
        Efi.Print("  rip "); Efi.PrintHex(f->Rip);
        Efi.Print("  cr2 "); Efi.PrintHex(Cr2());
        Efi.Print("  err "); Efi.PrintHex(f->ErrorCode);
        Efi.Print("\n");
        Sched.Current->State = ThreadState.Dead;
    }

    static void Exception(InterruptFrame* f)
    {
        if (f->Vector == 3)                       // breakpoint is a trap: report and resume
        {
            Efi.Print("  #BP at "); Efi.PrintHex(f->Rip); Efi.Print("\n");
            return;
        }

        Panicking = true;
        HaltOthers();
        Gfx.Fg = Gfx.Color(255, 80, 80);
        Efi.Print("\n*** CPU EXCEPTION ***\n");
        Efi.Print("  "); Efi.Print(ExcName(f->Vector));
        Efi.Print("  (vec "); Efi.PrintDec((uint)f->Vector); Efi.Print(")\n");
        Efi.Print("  rip "); Efi.PrintHex(f->Rip); Efi.Print("\n");
        Efi.Print("  err "); Efi.PrintHex(f->ErrorCode); Efi.Print("\n");
        Efi.Print("  cr2 "); Efi.PrintHex(Cr2()); Efi.Print("\n");
        Efi.Print("  rsp "); Efi.PrintHex(f->Rsp); Efi.Print("\n");
        Efi.Print("  rax "); Efi.PrintHex(f->Rax); Efi.Print("\n");
        Efi.Print("  cr3 "); Efi.PrintHex(Cr3()); Efi.Print("\n");
        Efi.Print("  kernel "); Efi.PrintHex(Paging.Pml4); Efi.Print("\n");
        Efi.Halt();
    }
}
