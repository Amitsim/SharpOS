// Shell.cs - line editor + command loop (step 3), memory commands (step 5).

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
            Efi.Print("  threadtest  mutex + sleep self-test\n");
            Efi.Print("  nvme [n]  init + info for NVMe controller\n");
            Efi.Print("  nvmeread  hexdump LBA: nvmeread <lba>\n");
            Efi.Print("  parts     list GPT partitions\n");
            Efi.Print("  fatls     list FAT32 dir: fatls <part#> [path]\n");
            Efi.Print("  fatcat    print FAT32 file: fatcat <part#> <path>\n");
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
        else if (NvmeShell.Handle(cmd, n)) { }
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
}