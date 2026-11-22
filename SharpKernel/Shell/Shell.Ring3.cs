static unsafe partial class Shell
{
    static ulong r3Code, r3Stack;

    static void Ring3Test()
    {
        const ulong CodeVa = 0x0000008000000000UL;      // PML4 slot 1
        const ulong StackVa = CodeVa + 0x10000;

        if (r3Code == 0)                                // mapped once, reused on later runs
        {
            r3Code = Pmm.AllocPage();
            r3Stack = Pmm.AllocPage();
            if (r3Code == 0 || r3Stack == 0) { Efi.Print("  out of pages\n"); r3Code = 0; return; }
            Pmm.Zero(r3Code, 1);
            Pmm.Zero(r3Stack, 1);
            if (Paging.MapUser(CodeVa, r3Code, false) != PageResult.Ok ||
                Paging.MapUser(StackVa, r3Stack, true) != PageResult.Ok)
            { Efi.Print("  user mapping failed\n"); r3Code = 0; return; }
        }

        // mov eax,42 ; syscall ; mov ecx,0x40000000 ; L: dec ecx ; jnz L ; xor eax,eax ; syscall ; jmp $
        byte* c = (byte*)r3Code;                        // kernel writes through the identity map
        c[0] = 0xB8; c[1] = 42; c[2] = 0; c[3] = 0; c[4] = 0;
        c[5] = 0x0F; c[6] = 0x05;
        c[7] = 0xB9; c[8] = 0; c[9] = 0; c[10] = 0; c[11] = 0x40;
        c[12] = 0xFF; c[13] = 0xC9;
        c[14] = 0x75; c[15] = 0xFC;
        c[16] = 0x31; c[17] = 0xC0;
        c[18] = 0x0F; c[19] = 0x05;
        c[20] = 0xEB; c[21] = 0xFE;

        Thread* t = Sched.CreateUser(CodeVa, StackVa + 4096 - 8, 0);   // [rsp] = 0 looks like a call
        if (t == null) { Efi.Print("  thread create failed\n"); return; }
        Efi.Print("  ring 3 thread "); Efi.PrintDec((uint)t->Id); Efi.Print(" created\n");
    }

    static ulong crCode, crStack;

    static void Ring3Crash()
    {
        const ulong CodeVa = 0x0000008000100000UL;       // PML4 slot 1, away from ring3test
        const ulong StackVa = CodeVa + 0x10000;

        if (crCode == 0)
        {
            crCode = Pmm.AllocPage();
            crStack = Pmm.AllocPage();
            if (crCode == 0 || crStack == 0) { Efi.Print("  out of pages\n"); crCode = 0; return; }
            Pmm.Zero(crCode, 1);
            Pmm.Zero(crStack, 1);
            if (Paging.MapUser(CodeVa, crCode, false) != PageResult.Ok ||
                Paging.MapUser(StackVa, crStack, true) != PageResult.Ok)
            { Efi.Print("  user mapping failed\n"); crCode = 0; return; }

            byte* c = (byte*)crCode;
            Cpu.Put(c + 0x00, "31C0 C60001 EBFE");          // xor eax,eax ; mov byte [rax],1   -> #PF at 0
            Cpu.Put(c + 0x20, "FA EBFE");                   // cli                              -> #GP
            Cpu.Put(c + 0x40, "F4 EBFE");                   // hlt                              -> #GP
            Cpu.Put(c + 0x60, "66BAF803 EC EBFE");          // mov dx,0x3F8 ; in al,dx          -> #GP
            Cpu.Put(c + 0x80, "66BA8000 B000 EE EBFE");     // mov dx,0x80 ; mov al,0 ; out dx,al -> #GP
            Cpu.Put(c + 0xA0, "488B0425 00001000 EBFE");    // mov rax,[0x100000]               -> #PF (kernel memory)
        }

        for (int i = 0; i < 6; i++)
        {
            Thread* t = Sched.CreateUser(CodeVa + (ulong)i * 0x20, StackVa + 4096 - 8, 0);
            if (t == null) { Efi.Print("  thread create failed\n"); return; }
        }
        Efi.Print("  6 crashers started, run 'ps'\n");
    }

    static void Ring3Two(bool killSecond)
    {
        const ulong CodeVa = 0x0000008000000000UL;       // identical in both processes
        const ulong DataVa = CodeVa + 0x1000;
        const ulong StackVa = CodeVa + 0x10000;

        // rbx = value (arrives in rcx); [DataVa] = rbx; spin; rdx = [DataVa]; syscall(1 pass / 2 fail); exit
        const string Checker =
            "4889CB 48BE 0010000080000000 48891E B900000010 FFC9 75FC " +
            "488B16 B801000000 4839DA 7405 B802000000 0F05 31C0 0F05 EBFE";
        // same store, short spin, then hlt -> #GP kills this process while the other is mid-spin
        const string Dies =
            "4889CB 48BE 0010000080000000 48891E B900000001 FFC9 75FC F4 EBFE";

        for (ulong i = 0; i < 2; i++)
        {
            Proc* p = Procs.Create();
            if (p == null) { Efi.Print("  out of memory\n"); return; }

            ulong code = Procs.MapNew(p, CodeVa, false);
            ulong data = Procs.MapNew(p, DataVa, true);
            ulong stack = Procs.MapNew(p, StackVa, true);
            if (code == 0 || data == 0 || stack == 0)
            { Procs.Destroy(p); Efi.Print("  out of pages\n"); return; }

            Cpu.Put((byte*)code, (killSecond && i == 1) ? Dies : Checker);

            Thread* t = Sched.CreateUserIn(p, CodeVa, StackVa + 4096 - 8, 0x1111 * (i + 1));
            if (t == null) { Procs.Destroy(p); Efi.Print("  thread create failed\n"); return; }
            Efi.Print("  process "); Efi.PrintDec((uint)p->Id);
            Efi.Print(" thread "); Efi.PrintDec((uint)t->Id); Efi.Print("\n");
        }
    }

    const ulong TCode = 0x0000008000000000UL, TMsg = TCode + 0x1000, TStack = TCode + 0x10000;
    const string AsmRing = "0010000000010000";     // RingVa 0x10000001000, little-endian imm64
    const string AsmStub = "0000000000010000";     // StubVa 0x10000000000

    // rbx = tsc ; rdi = ring ; r10 = stub ; SqTail = 50 ; doorbell+wait ; rdx = tsc - rbx ; report ; exit
    const string ProgBatch =
        "0F31 48C1E220 4809D0 4889C3 " +
        "48BF " + AsmRing + " 49BA " + AsmStub + " " +
        "C74704 32000000 " +
        "B801010000 41FFD2 " +
        "0F31 48C1E220 4809D0 4829D8 4889C2 " +
        "B803000000 0F05 31C0 0F05 EBFE";

    // same, but 50 times: SqTail++ ; doorbell+wait
    const string ProgSeparate =
        "0F31 48C1E220 4809D0 4889C3 " +
        "48BF " + AsmRing + " 49BA " + AsmStub + " " +
        "41BC32000000 " +
        "FF4704 B801010000 41FFD2 41FFCC 75F0 " +
        "0F31 48C1E220 4809D0 4829D8 4889C2 " +
        "B803000000 0F05 31C0 0F05 EBFE";

    // SqTail = 7 ; doorbell+wait ; exit
    const string ProgIo =
        "48BF " + AsmRing + " 49BA " + AsmStub + " " +
        "C74704 07000000 " +
        "B801010000 41FFD2 " +
        "31C0 0F05 EBFE";

    // Process with rings, code at TCode, a read/write page at TMsg and a stack. The thread is NOT started.
    static Proc* TestProc(string prog, ulong* msgPhys)
    {
        Proc* p = Procs.Create();
        if (p == null) { Efi.Print("  out of memory\n"); return null; }
        ulong code = Procs.MapNew(p, TCode, false);
        ulong msg = Procs.MapNew(p, TMsg, true);
        ulong stack = Procs.MapNew(p, TStack, true);
        if (code == 0 || msg == 0 || stack == 0) { Procs.Destroy(p); Efi.Print("  out of pages\n"); return null; }
        Cpu.Put((byte*)code, prog);
        *msgPhys = msg;
        return p;
    }

    static bool StartTest(Proc* p)
    {
        Thread* t = Sched.CreateUserIn(p, TCode, TStack + 4096 - 8, 0);
        if (t == null) { Procs.Destroy(p); Efi.Print("  thread create failed\n"); return false; }
        Efi.Print("  process "); Efi.PrintDec((uint)p->Id); Efi.Print(" thread "); Efi.PrintDec((uint)t->Id); Efi.Print("\n");
        return true;
    }

    static void Ring3Io()
    {
        ulong msg = 0;
        Proc* p = TestProc(ProgIo, &msg);
        if (p == null) return;

        string s = "hello from ring 3\n";
        byte* m = (byte*)msg;
        for (int i = 0; i < s.Length; i++) m[i] = (byte)s[i];
        ulong len = (ulong)s.Length;

        Rings.Prefill(p, 0, Rings.OpWrite, 0, 100, TMsg, len);                       // valid
        Rings.Prefill(p, 1, Rings.OpWrite, 0, 101, 0x100000, 16);                    // kernel address
        Rings.Prefill(p, 2, Rings.OpWrite, 0, 102, 0xFFFFFFFFFFFFFFF0UL, 32);        // wraps around
        Rings.Prefill(p, 3, Rings.OpWrite, 0, 103, 0x0000008000500000UL, 16);        // user range, unmapped
        Rings.Prefill(p, 4, Rings.OpWrite, 0, 104, TMsg, 0x10000);                   // too long
        Rings.Prefill(p, 5, Rings.OpNop, 1, 105, 0, 0);                              // unknown flags
        Rings.Prefill(p, 6, Rings.OpWrite, 0, 106, TMsg, len);                       // valid again
        StartTest(p);
    }

    static void Ring3Rings()
    {
        for (int round = 0; round < 2; round++)
        {
            ulong msg = 0;
            Proc* p = TestProc(round == 0 ? ProgBatch : ProgSeparate, &msg);
            if (p == null) return;
            for (uint i = 0; i < 50; i++) Rings.Prefill(p, i, Rings.OpNop, 0, i, 0, 0);

            Efi.Print(round == 0 ? "  one doorbell for 50 ops:\n" : "  50 doorbells, one op each:\n");
            if (!StartTest(p)) return;
            Sched.Sleep(1000);                                // finish before the next round starts
        }
    }
}