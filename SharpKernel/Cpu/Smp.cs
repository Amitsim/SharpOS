// Smp.cs - application processor bring-up.
//
// Two pages below 1 MiB, claimed from the firmware in Cpu.Prepare (before ExitBootServices):
//   Tramp+0x0000  code (real -> protected -> long mode) and a tiny GDT, +0xF00.. parameters
//   Tramp+0x1000  a bootstrap PML4 below 4 GiB whose entry 0 is the kernel's identity map; the AP loads it in 32-bit
//                 mode (CR3 is only 32 bits wide there) and switches to the real kernel CR3 once in 64-bit mode.
// APs are started one at a time. The BSP builds the AP's PerCpu, GDT/TSS, idle thread and stack first.
// An AP only enables interrupts after the BSP has put it in Cpu.Table and bumped Cpu.Count (ApGo), so a TLB
// shootdown can never miss a CPU that is already running threads.
// x2APIC-only entries (MADT type 9) are not started.

static unsafe class Smp
{
    public const uint MaxCpus = 16;
    public static ulong Tramp;
    public static uint Failed;

    const uint DStack = 0xF00, DEntry = 0xF08, DCr3 = 0xF10, DCr0 = 0xF18, DCr4 = 0xF20;

    static PerCpu* apPc;

    public static void Reserve()
    {
        EfiBootServices* bs = Efi.ST->BootServices;
        for (ulong a = 0x9E000; a >= 0x2000; a -= 0x1000)
        {
            ulong addr = a;
            if (EfiStatus.IsError(bs->AllocatePages(EfiAllocateType.Address, EfiMemoryType.LoaderCode, 2, &addr))) continue;
            Tramp = a;
            return;
        }
    }

    static void Emit()
    {
        byte* p = (byte*)Tramp;
        Pmm.Zero(Tramp, 2);
        uint b = (uint)Tramp;
        byte* q;

        // ---- real mode, entered by SIPI at cs = b >> 4, ip = 0 ----
        q = Cpu.Put(p, "FA FC 0E 1F 31C0 8EC0 8ED0 0F0116");          // cli cld ; push cs ; pop ds ; es=ss=0 ; lgdt [ds:disp16]
        *(ushort*)q = 0xC0; q += 2;                                    // offset inside the trampoline segment
        q = Cpu.Put(q, "0F20C0 0C01 0F22C0 66EA");                    // cr0.PE = 1 ; jmp far 0x08:off32
        *(uint*)q = b + 0x20; q += 4;
        *(ushort*)q = 0x08;

        // ---- 32-bit protected mode at +0x20 ----
        q = Cpu.Put(p + 0x20, "B810000000 8ED8 8EC0 8ED0 8EE0 8EE8 A1");   // flat data segments ; mov eax,[cr4 value]
        *(uint*)q = b + DCr4; q += 4;
        q = Cpu.Put(q, "0D20000000 0F22E0 B8");                       // or eax,PAE ; mov cr4,eax ; mov eax,bootPml4
        *(uint*)q = b + 0x1000; q += 4;
        q = Cpu.Put(q, "0F22D8 B9800000C0 0F32 0D00090000 0F30 0F20C0 0D00000080 0F22C0 EA");
        //              mov cr3,eax ; EFER |= LME|NXE ; cr0 |= PG ; jmp far 0x18:off32
        *(uint*)q = b + 0x70; q += 4;
        *(ushort*)q = 0x18;

        // ---- 64-bit at +0x70 ----
        q = Cpu.Put(p + 0x70, "488B0425"); *(uint*)q = b + DCr0; q += 4;      // mov rax,[cr0] ; mov cr0,rax
        q = Cpu.Put(q, "0F22C0 488B0425"); *(uint*)q = b + DCr3; q += 4;      // mov rax,[kernel cr3] ; mov cr3,rax
        q = Cpu.Put(q, "0F22D8 488B2425"); *(uint*)q = b + DStack; q += 4;    // mov rsp,[stack]
        q = Cpu.Put(q, "31ED 488B0425"); *(uint*)q = b + DEntry; q += 4;      // xor ebp,ebp ; mov rax,[entry]
        Cpu.Put(q, "4883EC20 FFD0 F4 EBFD");                                   // sub rsp,32 ; call rax ; hlt

        // ---- GDT ----
        *(ushort*)(p + 0xC0) = 4 * 8 - 1;
        *(uint*)(p + 0xC2) = b + 0xD0;
        ulong* g = (ulong*)(p + 0xD0);
        g[0] = 0;
        g[1] = 0x00CF9A000000FFFFUL;       // 0x08 32-bit code
        g[2] = 0x00CF92000000FFFFUL;       // 0x10 data
        g[3] = 0x00AF9A000000FFFFUL;       // 0x18 64-bit code

        // ---- parameters shared by all APs ----
        *(ulong*)(p + DEntry) = (ulong)(void*)(delegate*<void>)&ApMain;
        *(ulong*)(p + DCr3) = Paging.Pml4;
        *(ulong*)(p + DCr0) = Cpu.Cr0();
        *(uint*)(p + DCr4) = (uint)(Cpu.Cr4() & ~(1UL << 17));               // no PCIDE before long mode is active
        ((ulong*)(p + 0x1000))[0] = ((ulong*)Paging.Pml4)[0];                // bootstrap PML4: the identity map only
    }

    // Runs on the AP, IF off, on the stack the BSP built for it.
    static void ApMain()
    {
        PerCpu* pc = apPc;
        Cpu.Wrmsr(0xC0000101, (ulong)pc);            // GS_BASE first: everything else may use Cpu.This()
        Cpu.Wrmsr(0xC0000102, 0);
        Cpu.ApInit(pc);
        Apic.InitAp();
        Cpu.Xchg(&pc->ApReady, 1);
        while (pc->ApGo == 0) Cpu.Pause();
        Cpu.Sti();
        while (true) Cpu.Hlt();                      // the first timer tick saves this as the idle thread's context
    }

    static bool StartOne(uint apicId)
    {
        if (!Heap.TryAllocZero(out PerCpu* pc)) return false;

        ulong guard = 0, top = 0;
        if (!KStack.Alloc(Sched.StackPages, &guard, &top)) return false;
        Thread* idle = Sched.MakeApIdle(guard, top);
        if (idle == null) return false;

        pc->Self = pc;
        pc->Id = Cpu.Count;
        pc->ApicId = apicId;
        pc->Idle = idle;
        idle->Home = pc->Id;
        if (Paging.PcidOn) { pc->PcidSeen = (ulong*)Heap.AllocZero(1024); if (pc->PcidSeen == null) return false; }
        pc->Current = idle;
        pc->Cr3 = Paging.Pml4;
        pc->KernelRsp = top;
        pc->Idling = 1;
        if (!Cpu.BuildApTables(pc)) return false;

        apPc = pc;
        *(ulong*)(Tramp + DStack) = top;

        uint vec = (uint)(Tramp >> 12);
        Apic.SendRaw(apicId, 0x4500);                // INIT
        Sched.Sleep(10);
        Apic.SendRaw(apicId, 0x4600 | vec);          // SIPI
        Apic.Udelay(200);
        Apic.SendRaw(apicId, 0x4600 | vec);

        ulong per = Apic.TscKhz != 0 ? Apic.TscKhz : 2000000UL;
        ulong s = Cpu.Rdtsc();
        bool resent = false;
        while (pc->ApReady == 0)
        {
            ulong el = Cpu.Rdtsc() - s;
            if (!resent && el > per * 200) { Apic.SendRaw(apicId, 0x4600 | vec); resent = true; }
            if (el > per * 600) { Apic.SendRaw(apicId, 0x4500); return false; }   // INIT: back to wait-for-SIPI
            Cpu.Pause();
        }

        Cpu.Table[pc->Id] = pc;
        Cpu.Xchg(&pc->TlbAck, 0);                    // barrier
        Cpu.Count++;
        Cpu.Xchg(&pc->ApGo, 1);
        return true;
    }

    // BSP, thread context, scheduler running.
    public static void Start()
    {
        if (Tramp == 0) { Efi.Print("smp: no low memory for the trampoline, 1 cpu\n"); return; }
        if (!Apic.Active) { Efi.Print("smp: needs APIC mode, 1 cpu\n"); return; }
        Emit();

        for (uint i = 0; Cpu.Count < MaxCpus; i++)
        {
            byte* e = Acpi.MadtEntry(0, i);
            if (e == null) break;
            if ((*(uint*)(e + 4) & 3) == 0) continue;     // disabled
            uint id = e[3];
            if (id == Apic.Id) continue;

            if (StartOne(id)) { Efi.Print("smp: cpu "); Efi.PrintDec(Cpu.Count - 1); Efi.Print(" online, apic id "); Efi.PrintDec(id); Efi.Print("\n"); }
            else { Failed++; Efi.Print("smp: apic id "); Efi.PrintDec(id); Efi.Print(" did not start\n"); }
        }
        Efi.Print("smp: "); Efi.PrintDec(Cpu.Count); Efi.Print(" cpu(s) online");
        if (Failed != 0) { Efi.Print(", "); Efi.PrintDec(Failed); Efi.Print(" failed to start"); }
        Efi.Print("\n");
    }
}