// Shell.cs - line editor + command loop (step 3), memory commands (step 5).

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
        }
        else if (Eq(cmd, n, "clear")) { Efi.Clear(); }
        else if (Eq(cmd, n, "mem")) { Mem(); }
        else if (Eq(cmd, n, "memmap")) { MemMap(); }
        else if (Eq(cmd, n, "pmm")) { PmmStats(); }
        else if (Eq(cmd, n, "pmmtest")) { PmmTest(); }
        else if (Eq(cmd, n, "gop")) { Gop(); }
        else if (Eq(cmd, n, "reboot"))
        {
            Efi.ST->RuntimeServices->ResetSystem(EfiResetType.Cold, 0, 0, null);
        }
        else if (Eq(cmd, n, "shutdown"))
        {
            Efi.ST->RuntimeServices->ResetSystem(EfiResetType.Shutdown, 0, 0, null);
        }
        else if (Eq(cmd, n, "scan")) { Scan(); }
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
}