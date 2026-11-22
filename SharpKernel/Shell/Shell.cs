unsafe struct TestCtl { public Mutex M; public ulong Counter, Seq, Done; }
unsafe struct SleepArg { public TestCtl* C; public ulong Ms; }

static unsafe class Shell
{
    const int MaxLine = 128;

    // ------------------------------------------------------------ entry points

    public static void Run()
    {
        char* line = stackalloc char[MaxLine];
        Efi.Print("\nSharpKernel shell. Type 'help'.\n");

        while (true)
        {
            Efi.Print("> ");
            int n = ReadLine(line, MaxLine);
            Execute(line, n);
        }
    }

    public static void Run(string command)
    {
        Execute(command);
        Run();
    }

    public static void Execute(string command)
    {
        int n = command.Length;
        if (n > MaxLine - 1) n = MaxLine - 1;

        char* line = stackalloc char[MaxLine];
        for (int i = 0; i < n; i++)
            line[i] = command[i];
        line[n] = '\0';

        Execute(line, n);
    }

    // ------------------------------------------------------------ line editing

    static void PutChar(char c)
    {
        char* b = stackalloc char[2];
        b[0] = c;
        b[1] = '\0';
        Efi.PrintRaw(b);
    }

    static int ReadLine(char* line, int max)
    {
        int n = 0;
        while (true)
        {
            char c = Efi.WaitKey().UnicodeChar;

            if (c == '\r' || c == '\n')
            {
                Efi.Print("\n");
                line[n] = '\0';
                return n;
            }

            if (c == (char)8) // backspace
            {
                if (n > 0) { n--; Efi.Print("\b \b"); }
                continue;
            }

            if (c >= ' ' && c <= '~' && n < max - 1)
            {
                line[n++] = c;
                PutChar(c);
            }
        }
    }

    static bool Eq(char* buf, int len, string s)
    {
        if (len != s.Length) return false;
        for (int i = 0; i < len; i++)
            if (buf[i] != s[i]) return false;
        return true;
    }

    // ------------------------------------------------------------ dispatch

    static void Execute(char* line, int n)
    {
        // trim spaces on both ends
        while (n > 0 && line[n - 1] == ' ') n--;
        int start = 0;
        while (start < n && line[start] == ' ') start++;
        char* cmd = line + start;
        n -= start;

        if (n == 0) return;

        if (Eq(cmd, n, "help"))
        {
            Efi.Print("  help      this list\n");
            Efi.Print("  clear     clear the screen\n");
            Efi.Print("  mem       memory map summary\n");
            Efi.Print("  memmap    list every memory region\n");
            Efi.Print("  pmm       page allocator stats\n");
            Efi.Print("  pmmtest   allocator self-test\n");
            Efi.Print("  gop       framebuffer info\n");
            Efi.Print("  scan      raw scancodes (polling mode only)\n");
            Efi.Print("  reboot    cold reset\n");
            Efi.Print("  shutdown  power off\n");
            Efi.Print("  heap      heap stats\n");
            Efi.Print("  heaptest  heap self-test\n");
            Efi.Print("  acpi      ACPI table summary\n");
            Efi.Print("  madt      CPUs, IOAPICs, IRQ overrides\n");
            Efi.Print("  apic      APIC / timer status\n");
            Efi.Print("  pci       list PCI devices\n");
            Efi.Print("  pciusb    USB controllers: BAR, caps, IRQ\n");
            Efi.Print("  xhci      init + reset the xHCI controller\n");
            Efi.Print("  xhcirun   start xHCI, No-Op command, scan ports\n");
            Efi.Print("  stack     kernel stack info\n");
            Efi.Print("  paging    page table stats\n");
            Efi.Print("  pagetest  4 KiB map/unmap self-test\n");
            Efi.Print("  ps        list threads\n");
            Efi.Print("  ipitest   per-CPU data + self-IPI test\n");
            Efi.Print("  smp       per-CPU status\n");
            Efi.Print("  tlbtest   TLB shootdown test\n");
            Efi.Print("  stress    SMP stress gate: stress [secs]\n");
            Efi.Print("  burn      CPU burner processes: burn [n]\n");
            Efi.Print("  storm     doorbell-storm processes: storm [n]\n");
            Efi.Print("  killall   kill every process except init\n");
            Efi.Print("  faulttest 16 faulting processes under load\n");
            Efi.Print("  panictest kernel panic under load (halts all CPUs)\n");
            Efi.Print("  threadtest  mutex + sleep self-test\n");
            Efi.Print("  nvme [n]  init + info for NVMe controller\n");
            Efi.Print("  nvmeread  hexdump LBA: nvmeread <lba>\n");
            Efi.Print("  parts     list GPT partitions\n");
            Efi.Print("  fatls     list FAT32 dir: fatls <part#> [path]\n");
            Efi.Print("  fatcat    print FAT32 file: fatcat <part#> <path>\n");
            Efi.Print("  writeon   arm writes: writeon <part#> yes\n");
            Efi.Print("  writeoff  flush, mark clean, disarm writes\n");
            Efi.Print("  sync      flush disk write cache\n");
            Efi.Print("  fatwrite  write file: fatwrite <path> <text>\n");
            Efi.Print("  fatmkdir  create dir: fatmkdir <path>\n");
            Efi.Print("  fatrm     remove file: fatrm <path>\n");
            Efi.Print("  fatrmdir  remove empty dir: fatrmdir <path>\n");
            Efi.Print("  writetest FAT32 write self-test\n");
            Efi.Print("  ring3test run a ring 3 thread\n");
            Efi.Print("  ring3crash  run 6 faulting ring 3 threads\n");
            Efi.Print("  ring3two    two isolated ring 3 processes\n");
            Efi.Print("  ring3kill   two processes, one crashes\n");
            Efi.Print("  ring3io     ring write + bad-pointer rejections\n");
            Efi.Print("  ring3rings  50 ops: 1 doorbell vs 50 doorbells\n");
            Efi.Print("  ring3info   info page: 0-syscall reads + write faults\n");
            Efi.Print("  ring3draw   surface + OpPresent\n");
            Efi.Print("  ring3drawkill  process dies holding a surface\n");
            Efi.Print("  mount     set root volume: mount <part#>\n");
            Efi.Print("  fatls2    list dir via handles: fatls2 [path]\n");
            Efi.Print("  fatcat2   print file via handles: fatcat2 <path>\n");
            Efi.Print("  fattest   sequential read + seek check: fattest <path>\n");
            Efi.Print("  ring3file ring 3 reads a file: ring3file <path>\n");
            Efi.Print("  ring3dir  ring 3 lists a dir: ring3dir [path]\n");
            Efi.Print("  ring3filebad  hostile file ops, 17 rejections\n");
            Efi.Print("  ring3filekill process dies holding handles\n");
            Efi.Print("  handletest  handles, channels that carry handles, memory objects, quota\n");
            Efi.Print("  run       run an ELF: run [-r] <path> [args]  (@name = handle, @:input = keys, -r = ambient open)\n");
            Efi.Print("  link      link <A> @:link -- <B> @:link  (two programs joined by a channel)\n");
            Efi.Print("  init      start user-space init.elf\n");
            Efi.Print("  perf      micro-benchmarks: perf [fb|con|nvme|file <p>|run <p>|all]\n");
        }
        else if (Eq(cmd, n, "clear")) { Efi.Clear(); }
        else if (Eq(cmd, n, "mem")) { Mem(); }
        else if (Eq(cmd, n, "memmap")) { MemMap(); }
        else if (Eq(cmd, n, "pmm")) { PmmStats(); }
        else if (Eq(cmd, n, "pmmtest")) { PmmTest(); }
        else if (Eq(cmd, n, "gop")) { Gop(); }
        else if (Eq(cmd, n, "heap")) { HeapStats(); }
        else if (Eq(cmd, n, "heaptest")) { HeapTest(); }
        else if (Eq(cmd, n, "acpi")) { Acpi.Dump(); }
        else if (Eq(cmd, n, "madt")) { Acpi.DumpMadt(); }
        else if (Eq(cmd, n, "apic")) { ApicInfo(); }
        else if (Eq(cmd, n, "pci")) { Pci.Dump(); }
        else if (Eq(cmd, n, "pciusb")) { Pci.DumpUsb(); }
        else if (Eq(cmd, n, "xhci")) { XhciCmd(); }
        else if (Eq(cmd, n, "xhcirun")) { XhciRunCmd(); }
        else if (Eq(cmd, n, "stack")) { StackInfo(); }
        else if (Eq(cmd, n, "paging")) { PagingInfo(); }
        else if (Eq(cmd, n, "pagetest")) { PagingTest(); }
        else if (Eq(cmd, n, "ps")) { Ps(); }
        else if (Eq(cmd, n, "ipitest")) { IpiTest(); }
        else if (Eq(cmd, n, "smp")) { SmpInfo(); }
        else if (Eq(cmd, n, "tlbtest")) { TlbTest(); }
        else if (Eq(cmd, n, "threadtest")) { ThreadTest(); }
        else if (Eq(cmd, n, "reboot"))
        {
            Efi.ST->RuntimeServices->ResetSystem(EfiResetType.Cold, 0, 0, null);
        }
        else if (Eq(cmd, n, "shutdown"))
        {
            Efi.ST->RuntimeServices->ResetSystem(EfiResetType.Shutdown, 0, 0, null);
        }
        else if (Eq(cmd, n, "scan")) { Scan(); }
        else if (Eq(cmd, n, "init")) { InitLauncher.Run(); }
        else if (Eq(cmd, n, "ring3test")) { Ring3Test(); }
        else if (Eq(cmd, n, "ring3crash")) { Ring3Crash(); }
        else if (Eq(cmd, n, "ring3two")) { Ring3Two(false); }
        else if (Eq(cmd, n, "ring3kill")) { Ring3Two(true); }
        else if (Eq(cmd, n, "ring3io")) { Ring3Io(); }
        else if (Eq(cmd, n, "ring3rings")) { Ring3Rings(); }
        else if (FileTests.Handle(cmd, n)) { }
        else if (Elf.Handle(cmd, n)) { }
        else if (Ring3Tests.Handle(cmd, n)) { }
        else if (NvmeShell.Handle(cmd, n)) { }
        else if (HandleTests.Dispatch(cmd, n)) { }
        else if (Stress.Handle(cmd, n)) { }
        else if (FatShell.Handle(cmd, n)) { }
        else if (Perf.Handle(cmd, n)) { }
        else
        {
            Efi.Print("  unknown command (try 'help')\n");
        }
    }

    // ------------------------------------------------------------ gop

    static void Gop()
    {
        if (Efi.Exited) { Efi.Print("  (needs boot services)\n"); return; }

        EfiGuid g = EfiGuids.GraphicsOutput();
        EfiGraphicsOutput* gop = null;
        ulong st = Efi.ST->BootServices->LocateProtocol(&g, null, (void**)&gop);
        if (EfiStatus.IsError(st)) { Efi.PrintStatus("  GOP failed: ", st); return; }

        EfiGopMode* m = gop->Mode;
        Efi.Print("  res    : "); Efi.PrintDec(m->Info->HorizontalResolution);
        Efi.Print("x"); Efi.PrintDec(m->Info->VerticalResolution); Efi.Print("\n");
        Efi.Print("  stride : "); Efi.PrintDec(m->Info->PixelsPerScanLine); Efi.Print(" px\n");
        Efi.Print("  format : "); Efi.PrintDec(m->Info->PixelFormat); Efi.Print("\n");
        Efi.Print("  base   : "); Efi.PrintHex(m->FrameBufferBase); Efi.Print("\n");
        Efi.Print("  size   : "); Efi.PrintHex(m->FrameBufferSize); Efi.Print("\n");
    }

    // ------------------------------------------------------------ memory map

    static string TypeName(uint t)
    {
        if (t == 0) return "Reserved";
        if (t == 1) return "LoaderCode";
        if (t == 2) return "LoaderData";
        if (t == 3) return "BootSvcCode";
        if (t == 4) return "BootSvcData";
        if (t == 5) return "RuntimeCode";
        if (t == 6) return "RuntimeData";
        if (t == 7) return "Conventional";
        if (t == 8) return "Unusable";
        if (t == 9) return "AcpiReclaim";
        if (t == 10) return "AcpiNvs";
        if (t == 11) return "MMIO";
        if (t == 12) return "MMIOPort";
        if (t == 13) return "PalCode";
        if (t == 14) return "Persistent";
        return "?";
    }

    static void Mem()
    {
        ulong count = 0, descSize = 0;
        EfiMemoryDescriptor* map;
        if (Efi.Exited) { map = Boot.Map; count = Boot.MapCount; descSize = Boot.MapDescSize; }
        else map = Pmm.LoadMap(&count, &descSize);

        ulong totalPages = 0, usablePages = 0, highest = 0;

        for (ulong i = 0; i < count; i++)
        {
            // MUST step by descSize, not sizeof(EfiMemoryDescriptor)
            EfiMemoryDescriptor* d = (EfiMemoryDescriptor*)((byte*)map + i * descSize);

            totalPages += d->NumberOfPages;

            uint t = d->Type;
            if (t == EfiMemoryType.Conventional ||
                t == EfiMemoryType.BootServicesCode ||
                t == EfiMemoryType.BootServicesData ||
                t == EfiMemoryType.LoaderCode ||
                t == EfiMemoryType.LoaderData)
                usablePages += d->NumberOfPages;

            ulong end = d->PhysicalStart + d->NumberOfPages * 4096;
            if (end > highest) highest = end;
        }

        Efi.Print("  regions     : "); Efi.PrintDec((uint)count); Efi.Print("\n");
        Efi.Print("  descriptor  : "); Efi.PrintDec((uint)descSize); Efi.Print(" bytes\n");
        Efi.Print("  mapped      : "); Efi.PrintDec((uint)(totalPages / 256)); Efi.Print(" MiB\n");
        Efi.Print("  reusable    : "); Efi.PrintDec((uint)(usablePages / 256)); Efi.Print(" MiB (after ExitBootServices)\n");
        Efi.Print("  highest addr: "); Efi.PrintHex(highest); Efi.Print("\n");

        if (!Efi.Exited)
            Efi.ST->BootServices->FreePool(map);
    }

    static void MemMap()
    {
        ulong count = 0, descSize = 0;
        EfiMemoryDescriptor* map;
        if (Efi.Exited) { map = Boot.Map; count = Boot.MapCount; descSize = Boot.MapDescSize; }
        else map = Pmm.LoadMap(&count, &descSize);

        for (ulong i = 0; i < count; i++)
        {
            EfiMemoryDescriptor* d = (EfiMemoryDescriptor*)((byte*)map + i * descSize);
            string name = TypeName(d->Type);

            Efi.Print("  "); Efi.Print(name);
            for (int p = name.Length; p < 14; p++) Efi.Print(" ");
            Efi.PrintHex(d->PhysicalStart);
            Efi.Print("  "); Efi.PrintDec((uint)d->NumberOfPages); Efi.Print(" pages\n");

            if (i % 20 == 19)   // pause so it doesn't scroll away
            {
                Efi.Print("  -- press a key --");
                Efi.WaitKey();
                Efi.Print("\r                  \r");
            }
        }

        if (!Efi.Exited)
            Efi.ST->BootServices->FreePool(map);
    }

    // ------------------------------------------------------------ page allocator

    static void PmmStats()
    {
        Efi.Print("  tracked : "); Efi.PrintDec((uint)(Pmm.TotalFrames / 256)); Efi.Print(" MiB (bitmap ");
        Efi.PrintDec((uint)Pmm.BitmapPages); Efi.Print(" pages at "); Efi.PrintHex(Pmm.BitmapBase); Efi.Print(")\n");
        Efi.Print("  arena   : "); Efi.PrintHex(Pmm.ArenaBase); Efi.Print(", ");
        Efi.PrintDec((uint)Pmm.ArenaFrames); Efi.Print(" pages\n");
        Efi.Print("  free    : "); Efi.PrintDec((uint)Pmm.FreeFrames); Efi.Print(" pages (");
        Efi.PrintDec((uint)(Pmm.FreeFrames / 256)); Efi.Print(" MiB)\n");
    }

    static void PmmTest()
    {
        ulong before = Pmm.FreeFrames;

        // 1) allocate pages, chaining them through their own first 8 bytes (no array needed)
        ulong head = 0, got = 0;
        for (ulong i = 0; i < 1000; i++)
        {
            ulong p = Pmm.AllocPage();
            if (p == 0) break;
            ulong* q = (ulong*)p;
            q[0] = head;
            q[1] = i ^ 0xA5A5A5A5A5A5A5A5UL;
            head = p;
            got++;
        }

        // 2) walk the chain: wrong data or a loop means two allocations got the same page
        bool ok = true;
        ulong cnt = 0, cur = head;
        while (cur != 0 && cnt <= got)
        {
            ulong* q = (ulong*)cur;
            if (q[1] != ((got - 1 - cnt) ^ 0xA5A5A5A5A5A5A5A5UL)) ok = false;
            cur = q[0];
            cnt++;
        }
        if (cnt != got) ok = false;

        Efi.Print("  allocated "); Efi.PrintDec((uint)got); Efi.Print(" pages, chain ");
        Efi.Print(ok ? "OK\n" : "CORRUPT\n");

        // 3) free them all
        cur = head;
        while (cur != 0)
        {
            ulong next = ((ulong*)cur)[0];
            Pmm.Free(cur, 1);
            cur = next;
        }

        // 4) contiguous allocation: 256 pages = 1 MiB
        ulong big = Pmm.AllocPages(256);
        Efi.Print("  contiguous 1 MiB at "); Efi.PrintHex(big);
        if (big != 0)
        {
            Pmm.Zero(big, 256);
            Pmm.Free(big, 256);
        }
        Efi.Print("\n");

        ulong after = Pmm.FreeFrames;
        Efi.Print("  free before/after: "); Efi.PrintDec((uint)before); Efi.Print(" / ");
        Efi.PrintDec((uint)after); Efi.Print(after == before ? "  (PASS)\n" : "  (LEAK!)\n");
    }

    // Raw scancodes straight from the i8042, Esc (0x01) to quit. Polling mode only.
    static void Scan()
    {
        if (!Efi.Exited || Keyboard.IrqMode) { Efi.Print("  (needs polling mode after exit)\n"); return; }
        Efi.Print("  raw scancodes, Esc to quit\n");
        while (true)
        {
            byte st = Cpu.In(0x64);
            if ((st & 1) == 0) { Cpu.Pause(); continue; }
            byte b = Cpu.In(0x60);
            Efi.Print("  "); Efi.PrintHex(b); Efi.Print((st & 0x20) != 0 ? "  (aux)\n" : "\n");
            if (b == 0x01) return;
        }
    }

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

    // ------------------------------------------------------------ heap

    static void HeapStats()
    {
        Efi.Print("  total   : "); Efi.PrintDec((uint)(Heap.Total / 1024)); Efi.Print(" KiB\n");
        Efi.Print("  used    : "); Efi.PrintDec((uint)Heap.Used); Efi.Print(" bytes\n");
        Efi.Print("  largest : "); Efi.PrintDec((uint)Heap.LargestFree()); Efi.Print(" bytes free\n");
        Efi.Print("  allocs  : "); Efi.PrintDec((uint)Heap.Allocs);
        Efi.Print("  frees: "); Efi.PrintDec((uint)Heap.Frees);
        Efi.Print("  bad frees: "); Efi.PrintDec((uint)Heap.BadFrees); Efi.Print("\n");
        Efi.Print("  walk    : "); Efi.Print(Heap.Check() ? "OK" : "CORRUPT");
        Efi.Print(" ("); Efi.PrintDec((uint)Heap.Blocks); Efi.Print(" blocks)\n");
    }

    // Each test block: [0]=next, [1]=size, [2]=id, then a byte pattern. Lists are chained
    // through the blocks themselves (no arrays).
    static bool VerifyBlocks(void* head)
    {
        bool ok = true;
        byte* p = (byte*)head;
        while (p != null)
        {
            ulong sz = ((ulong*)p)[1];
            ulong id = ((ulong*)p)[2];
            if (Heap.SizeOf(p) < sz) ok = false;
            for (ulong j = 24; j < sz; j++)
                if (p[j] != (byte)(id + j)) { ok = false; break; }
            p = (byte*)((void**)p)[0];
        }
        return ok;
    }

    static void HeapTest()
    {
        // Baseline: other threads (boot, idle, input) own a few live blocks, so "everything
        // freed" means "back to how the heap looked before the test", not "empty".
        bool okBase = Heap.Check();                 // also sets Heap.Blocks
        ulong baseUsed = Heap.Used;
        ulong baseBlocks = Heap.Blocks;
        ulong baseBad = Heap.BadFrees;

        // 1) many allocations of varied sizes, each filled with a pattern
        void* head = null;
        uint n = 0;
        for (uint i = 0; i < 2000; i++)
        {
            ulong sz = 32 + (i * 37) % 600;
            byte* p = (byte*)Heap.Alloc(sz);
            if (p == null) break;
            ((void**)p)[0] = head;
            ((ulong*)p)[1] = sz;
            ((ulong*)p)[2] = i;
            for (ulong j = 24; j < sz; j++) p[j] = (byte)(i + j);
            head = p;
            n++;
        }
        bool ok = VerifyBlocks(head);
        Efi.Print("  allocated "); Efi.PrintDec(n); Efi.Print(" blocks, patterns ");
        Efi.Print(ok ? "OK\n" : "CORRUPT\n");

        // 2) free every other block (fragmentation), keep the rest
        void* keep = null;
        byte* c = (byte*)head;
        while (c != null)
        {
            byte* next = (byte*)((void**)c)[0];
            if ((((ulong*)c)[2] & 1) == 0) Heap.Free(c);
            else { ((void**)c)[0] = keep; keep = c; }
            c = next;
        }
        bool ok2 = VerifyBlocks(keep) && Heap.Check();
        Efi.Print("  after freeing half: "); Efi.Print(ok2 ? "OK\n" : "CORRUPT\n");

        // 3) allocate into the holes, realloc grows and preserves data
        byte* r = (byte*)Heap.Alloc(100);
        bool ok3 = r != null;
        if (ok3)
        {
            for (int i = 0; i < 100; i++) r[i] = (byte)i;
            r = (byte*)Heap.Realloc(r, 5000);
            ok3 = r != null;
            for (int i = 0; ok3 && i < 100; i++) if (r[i] != (byte)i) ok3 = false;
        }
        Efi.Print("  realloc 100 -> 5000: "); Efi.Print(ok3 ? "OK\n" : "FAIL\n");
        Heap.Free(r);

        // 4) a 1 MiB block
        void* big = Heap.Alloc(1 << 20);
        bool ok4 = big != null;
        Efi.Print("  1 MiB block: "); Efi.Print(ok4 ? "OK\n" : "FAIL\n");
        Heap.Free(big);

        // free everything that is left
        c = (byte*)keep;
        while (c != null)
        {
            byte* next = (byte*)((void**)c)[0];
            Heap.Free(c);
            c = next;
        }

        // 5) back to the baseline: same used bytes, same block layout, no new bad frees
        bool ok5 = okBase && Heap.Check() && Heap.Used == baseUsed
                && Heap.Blocks == baseBlocks && Heap.BadFrees == baseBad;
        Efi.Print("  all freed: ");
        if (ok5) { Efi.Print("OK (back to baseline, "); Efi.PrintDec((uint)Heap.Used); Efi.Print(" bytes live)\n"); }
        else
        {
            Efi.Print("LEAK/CORRUPT (used "); Efi.PrintDec((uint)Heap.Used);
            Efi.Print(" want "); Efi.PrintDec((uint)baseUsed);
            Efi.Print(", blocks "); Efi.PrintDec((uint)Heap.Blocks);
            Efi.Print(" want "); Efi.PrintDec((uint)baseBlocks); Efi.Print(")\n");
        }
        Efi.Print(ok && ok2 && ok3 && ok4 && ok5 ? "  heaptest PASS\n" : "  heaptest FAIL\n");
    }

    static void ApicInfo()
    {
        Efi.Print("  mode    : "); Efi.Print(Apic.Active ? "APIC (8259 masked)\n" : "legacy PIC\n");
        if (!Apic.Active) return;
        Efi.Print("  lapic   : "); Efi.PrintHex(Apic.Base); Efi.Print("  id "); Efi.PrintDec(Apic.Id); Efi.Print("\n");
        Efi.Print("  timer   : "); Efi.PrintDec((uint)Apic.TimerPerMs); Efi.Print(" counts/ms (divide 16)\n");
        Efi.Print("  tsc     : "); Efi.PrintDec((uint)(Apic.TscKhz / 1000)); Efi.Print(" MHz\n");
        Efi.Print("  kbd irq : "); Efi.Print(Apic.KbdIrq ? "via IOAPIC, on\n" : "off (polling)\n");
        Efi.Print("  ticks   : "); Efi.PrintDec((uint)Cpu.Ticks); Efi.Print("\n");
    }

    static void XhciCmd()
    {
        if (Xhci.KbdActive) { Efi.Print("  (xHCI is running the USB keyboard; reboot to rerun)\n"); return; }

        if (!Efi.Exited) { Efi.Print("  (boot normally, not via Esc: needs our page tables)\n"); return; }

        Pci.Scan();
        if (!Pci.XhciFound) { Efi.Print("  no xHCI controller\n"); return; }

        if (!Xhci.Ready && !Xhci.Init(Pci.XhciBus, Pci.XhciDev, Pci.XhciFn))
        {
            Efi.Print("  init failed: "); Efi.Print(Xhci.ErrText()); Efi.Print("\n");
            return;
        }

        Xhci.DumpCaps();

        if (Xhci.Reset()) Efi.Print("  reset ok\n");
        else { Efi.Print("  reset FAILED: "); Efi.Print(Xhci.ErrText()); Efi.Print("\n"); }

        Xhci.DumpOp();
    }

    static void XhciRunCmd()
    {
        if (Xhci.KbdActive) { Efi.Print("  (xHCI is running the USB keyboard; reboot to rerun)\n"); return; }

        if (!Efi.Exited) { Efi.Print("  (boot normally, not via Esc)\n"); return; }

        Pci.Scan();
        if (!Pci.XhciFound) { Efi.Print("  no xHCI controller\n"); return; }

        if (!Xhci.Ready && !Xhci.Init(Pci.XhciBus, Pci.XhciDev, Pci.XhciFn))
        { Efi.Print("  init failed: "); Efi.Print(Xhci.ErrText()); Efi.Print("\n"); return; }

        if (!Xhci.ResetDone && !Xhci.Reset())
        { Efi.Print("  reset failed: "); Efi.Print(Xhci.ErrText()); Efi.Print("\n"); return; }

        if (!Xhci.Start())
        { Efi.Print("  start failed: "); Efi.Print(Xhci.ErrText()); Efi.Print("\n"); return; }
        Efi.Print("  controller running\n");
        Xhci.DumpRings();

        if (Xhci.NoOp())
        {
            Efi.Print("  No-Op completed, code "); Efi.PrintDec(Xhci.LastCode);
            Efi.Print(Xhci.LastCode == 1 ? " (success)\n" : " (unexpected)\n");
        }
        else { Efi.Print("  No-Op FAILED: "); Efi.Print(Xhci.ErrText()); Efi.Print("\n"); return; }

        Xhci.ScanPorts();
        Efi.Print("  events skipped/drained: "); Efi.PrintDec(Xhci.Skipped);
        Efi.Print("/"); Efi.PrintDec(Xhci.Drain()); Efi.Print("\n");
    }

    static void StackInfo()
    {
        ulong here = 0;
        ulong sp = (ulong)&here;
        Efi.Print("  guard : "); Efi.PrintHex(KStack.Guard); Efi.Print("\n");
        Efi.Print("  guard is: "); Efi.Print(Paging.IsMapped(KStack.Guard) ? "MAPPED (bad!)\n" : "unmapped\n");
        Efi.Print("  range : "); Efi.PrintHex(KStack.Base); Efi.Print(" - "); Efi.PrintHex(KStack.Top); Efi.Print("\n");
        Efi.Print("  sp    : "); Efi.PrintHex(sp);
        Efi.Print(sp >= KStack.Base && sp < KStack.Top ? "  (on kernel stack)\n" : "  (NOT on kernel stack!)\n");
        Efi.Print("  used  : "); Efi.PrintDec((uint)(KStack.Top - sp)); Efi.Print(" bytes\n");
    }

    static void PagingInfo()
    {
        ulong large = 0, pts = 0, small = 0;
        Paging.Stats(&large, &pts, &small);
        Efi.Print("  cr3         : "); Efi.PrintHex(Cpu.Cr3()); Efi.Print("\n");
        Efi.Print("  2 MiB pages : "); Efi.PrintDec((uint)large); Efi.Print("\n");
        Efi.Print("  4 KiB tables: "); Efi.PrintDec((uint)pts);
        Efi.Print("  ("); Efi.PrintDec((uint)small); Efi.Print(" pages present)\n");
        Efi.Print("  splits      : "); Efi.PrintDec((uint)Paging.Splits); Efi.Print("\n");
        Efi.Print("  table pages : "); Efi.PrintDec((uint)Paging.Tables); Efi.Print(" allocated\n");
    }

    static void PagingTest()
    {
        const ulong A = 0x0000400000000000UL;          // far outside the identity map
        const ulong B = A + 0x10000;

        ulong p = Pmm.AllocPage();
        if (p == 0) { Efi.Print("  out of pages\n"); return; }
        Pmm.Zero(p, 1);

        // 1) one frame, two non-identity addresses
        bool ok1 = Paging.Map(A, p, PageFlags.Ram) == PageResult.Ok && Paging.Map(B, p, PageFlags.Ram) == PageResult.Ok;
        if (ok1)
        {
            *(ulong*)A = 0x1122334455667788UL;
            ok1 = *(ulong*)B == 0x1122334455667788UL;
        }
        ulong ph = 0, fl = 0;
        bool ok2 = Paging.Translate(B + 0x123, &ph, &fl) && ph == p + 0x123;
        Efi.Print("  alias map/read  : "); Efi.Print(ok1 ? "OK\n" : "FAIL\n");
        Efi.Print("  translate       : "); Efi.Print(ok2 ? "OK\n" : "FAIL\n");

        // 2) unmap one alias, the other must survive
        bool ok3 = Paging.Unmap(A) == PageResult.Ok && !Paging.IsMapped(A) && *(ulong*)B == 0x1122334455667788UL;
        bool ok4 = Paging.Unmap(B) == PageResult.Ok && !Paging.IsMapped(B);
        Efi.Print("  unmap           : "); Efi.Print(ok3 && ok4 ? "OK\n" : "FAIL\n");

        // 3) punch a hole in the identity map (forces a 2 MiB split if there still is one), then restore it
        ulong splits = Paging.Splits;
        bool ok5 = Paging.Unmap(p) == PageResult.Ok && !Paging.IsMapped(p)
          && Paging.IsMapped(p + 4096) && Paging.IsMapped(p - 4096);
        bool ok6 = Paging.Map(p, p, PageFlags.Ram) == PageResult.Ok && Paging.IsMapped(p);
        *(ulong*)p = 42;                                // must not fault
        Efi.Print("  identity hole   : "); Efi.Print(ok5 && ok6 ? "OK" : "FAIL");
        Efi.Print(Paging.Splits != splits ? " (split a 2 MiB page)\n" : " (already 4 KiB)\n");

        Pmm.Free(p, 1);
        Efi.Print(ok1 && ok2 && ok3 && ok4 && ok5 && ok6 ? "  pagetest PASS\n" : "  pagetest FAIL\n");
    }

    static string ThreadStateName(uint s)
    {
        if (s == 0) return "ready";
        if (s == 1) return "running";
        if (s == 2) return "blocked";
        if (s == 3) return "sleeping";
        return "dead";
    }

    static void Ps()
    {
        Sched.Reap();
        Efi.Print("  id  state\n");
        ulong id = 0; uint st = 0;
        for (uint i = 0; Sched.Info(i, &id, &st); i++)
        {
            Efi.Print("  "); Efi.PrintDec((uint)id); Efi.Print("   ");
            Efi.Print(ThreadStateName(st));
            if (id == 0) Efi.Print("  (boot/shell)");
            if (id == 1) Efi.Print("  (idle)");
            Efi.Print("\n");
        }
        Efi.Print("  switches "); Efi.PrintDec((uint)Sched.Switches);
        Efi.Print("  created "); Efi.PrintDec((uint)Sched.Created);
        Efi.Print("  ticks "); Efi.PrintDec((uint)Cpu.Ticks); Efi.Print("\n");
        Efi.Print("  doorbells "); Efi.PrintDec((uint)Rings.Doorbells);
        Efi.Print("  ring ops "); Efi.PrintDec((uint)Rings.Ops); Efi.Print("\n");
    }

    static void TestWorker(ulong arg)
    {
        TestCtl* c = (TestCtl*)arg;
        for (int i = 0; i < 2000; i++)
        {
            Mutex.Acquire(&c->M);
            ulong v = c->Counter;
            for (int k = 0; k < 200; k++) Cpu.Pause();   // long critical section: preemption lands inside it
            c->Counter = v + 1;
            Mutex.Release(&c->M);
        }
        Mutex.Acquire(&c->M);
        c->Done++;
        Mutex.Release(&c->M);
    }

    static void TestSleeper(ulong arg)
    {
        SleepArg* a = (SleepArg*)arg;
        Sched.Sleep((uint)a->Ms);
        Mutex.Acquire(&a->C->M);
        a->C->Seq = a->C->Seq * 1000 + a->Ms;            // records the wake-up order
        a->C->Done++;
        Mutex.Release(&a->C->M);
    }

    static void ThreadTest()
    {
        const ulong Workers = 4, Iters = 2000;
        TestCtl* c = (TestCtl*)Heap.AllocZero((ulong)sizeof(TestCtl));
        SleepArg* sa = (SleepArg*)Heap.AllocZero((ulong)sizeof(SleepArg) * 3);
        if (c == null || sa == null) { Efi.Print("  out of memory\n"); return; }

        for (ulong i = 0; i < Workers; i++)
            if (Sched.Create((void*)(delegate*<ulong, void>)&TestWorker, (ulong)c) == null)
            { Efi.Print("  thread create failed\n"); return; }

        sa[0].C = c; sa[0].Ms = 300;
        sa[1].C = c; sa[1].Ms = 100;
        sa[2].C = c; sa[2].Ms = 200;
        for (ulong i = 0; i < 3; i++)
            Sched.Create((void*)(delegate*<ulong, void>)&TestSleeper, (ulong)(sa + i));

        ulong total = Workers + 3;
        for (int w = 0; w < 1000 && c->Done < total; w++) Sched.Sleep(10);   // up to ~10 s
        Sched.Sleep(50);                                                    // let the last thread finish

        bool okCount = c->Counter == Workers * Iters;
        bool okSleep = c->Seq == 100200300UL;
        bool okDone = c->Done == total;

        Efi.Print("  mutex counter : "); Efi.PrintDec((uint)c->Counter);
        Efi.Print(" / "); Efi.PrintDec((uint)(Workers * Iters)); Efi.Print(okCount ? "  OK\n" : "  FAIL\n");
        Efi.Print("  sleep order   : "); Efi.PrintDec((uint)c->Seq);
        Efi.Print(" (want 100200300)"); Efi.Print(okSleep ? "  OK\n" : "  FAIL\n");
        Efi.Print("  threads done  : "); Efi.PrintDec((uint)c->Done); Efi.Print(" / ");
        Efi.PrintDec((uint)total); Efi.Print("\n");

        if (okDone) { Sched.Reap(); Heap.Free(sa); Heap.Free(c); }     // otherwise leak: threads may still use them
        Efi.Print(okCount && okSleep && okDone ? "  threadtest PASS\n" : "  threadtest FAIL\n");
    }

    static void IpiTest()
    {
        PerCpu* pc = Cpu.This();
        Efi.Print("  cpu "); Efi.PrintDec(pc->Id); Efi.Print(" of "); Efi.PrintDec(Cpu.Count);
        Efi.Print(", apic id "); Efi.PrintDec(pc->ApicId); Efi.Print("\n");
        bool gs = pc->Self == pc && Cpu.Table[pc->Id] == pc;
        bool cur = Cpu.CurrentThread() == pc->Current && pc->Current->OnCpu == 1;
        Efi.Print("  GS per-cpu pointer : "); Efi.Print(gs ? "OK\n" : "FAIL\n");
        Efi.Print("  current thread     : "); Efi.Print(cur ? "OK\n" : "FAIL\n");
        Efi.Print("  irq depth in thread: "); Efi.Print(Cpu.IrqDepth == 0 ? "OK\n" : "FAIL\n");
        if (!Apic.Active) { Efi.Print("  (IPIs need APIC mode)\n"); return; }

        ulong r0 = Cpu.ReschedIpis, t0 = Cpu.TlbIpis;
        Apic.SendSelf((byte)Cpu.VecResched);
        Apic.SendSelf((byte)Cpu.VecTlb);
        for (int i = 0; i < 4000000 && (Cpu.ReschedIpis == r0 || Cpu.TlbIpis == t0); i++) Cpu.Pause();
        bool a = Cpu.ReschedIpis >= r0 + 1, b = Cpu.TlbIpis >= t0 + 1;
        Efi.Print("  reschedule IPI     : "); Efi.Print(a ? "OK\n" : "FAIL\n");
        Efi.Print("  TLB IPI            : "); Efi.Print(b ? "OK\n" : "FAIL\n");
        Efi.Print(gs && cur && a && b ? "  ipitest PASS\n" : "  ipitest FAIL\n");
    }

    static void SmpInfo()
    {
        Efi.Print("  cpus online "); Efi.PrintDec(Cpu.Count); Efi.Print(", failed to start "); Efi.PrintDec(Smp.Failed); Efi.Print("\n");
        for (uint i = 0; i < Cpu.Count; i++)
        {
            PerCpu* pc = Cpu.Table[i];
            Thread* t = pc->Current;
            Efi.Print("  cpu "); Efi.PrintDec(i);
            Efi.Print("  apic "); Efi.PrintDec(pc->ApicId);
            Efi.Print("  ticks "); Efi.PrintDec((uint)pc->Ticks);
            Efi.Print("  switches "); Efi.PrintDec((uint)pc->Switches);
            Efi.Print("  running thread "); Efi.PrintDec((uint)t->Id);
            Efi.Print(t->IsIdle != 0 ? " (idle)\n" : "\n");
        }
    }

    unsafe struct TlbCtl { public ulong Va, Old, New, Phase, Saw, Done, Cpu; }

    static void TlbReader(ulong arg)
    {
        TlbCtl* c = (TlbCtl*)arg;
        ulong fl = Cpu.SaveFlags(); Cpu.Cli();
        c->Cpu = Cpu.This()->Id;
        Cpu.RestoreFlags(fl);
        ulong t0 = Cpu.Ticks;
        while (Cpu.Ticks - t0 < 100)
        {
            ulong v = *(ulong*)c->Va;
            if (v == c->Old) c->Phase = 1;                 // the translation is now cached on this CPU
            else if (v == c->New) { c->Saw = 1; break; }
            Cpu.Pause();
        }
        c->Done = 1;
    }

    // A reader thread on (hopefully) another CPU caches a mapping; we then re-point it at a different frame.
    // If the shootdown is missing, the reader keeps seeing the old value until it times out.
    static void TlbTest()
    {
        if (Cpu.Count < 2) { Efi.Print("  needs 2+ cpus\n"); return; }
        const ulong A = 0x0000400000000000UL;
        ulong f1 = Pmm.AllocPage(), f2 = Pmm.AllocPage();
        TlbCtl* c = (TlbCtl*)Heap.AllocZero((ulong)sizeof(TlbCtl));
        if (f1 == 0 || f2 == 0 || c == null) { Efi.Print("  out of memory\n"); return; }

        *(ulong*)f1 = 0x1111111111111111UL;
        *(ulong*)f2 = 0x2222222222222222UL;
        c->Va = A; c->Old = 0x1111111111111111UL; c->New = 0x2222222222222222UL;
        if (Paging.Map(A, f1, PageFlags.Ram) != PageResult.Ok) { Efi.Print("  map failed\n"); return; }

        Sched.Create((void*)(delegate*<ulong, void>)&TlbReader, (ulong)c);
        for (int w = 0; w < 100 && c->Phase == 0; w++) Sched.Sleep(10);
        if (c->Phase == 0) { Efi.Print("  reader never ran: FAIL\n"); return; }

        Paging.Map(A, f2, PageFlags.Ram);                  // present -> present: must shoot every CPU
        for (int w = 0; w < 300 && c->Done == 0; w++) Sched.Sleep(10);

        Efi.Print("  reader ran on cpu "); Efi.PrintDec((uint)c->Cpu);
        Efi.Print(c->Cpu == 0 ? " (the BSP: inconclusive, run again)\n" : "\n");
        Efi.Print(c->Saw != 0 ? "  tlbtest PASS\n" : "  tlbtest FAIL (stale translation)\n");

        if (c->Done != 0) { Paging.Unmap(A); Pmm.Free(f1, 1); Pmm.Free(f2, 1); Heap.Free(c); }   // else leak: the reader may still use them
    }
}