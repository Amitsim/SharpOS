// Shell.cs - step 3: line editor + tiny command loop.

static unsafe class Shell
{
    const int MaxLine = 128;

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

    public static void Run(string command)
    {
        Execute(command);
        Run();
    }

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
            Efi.Print("  gop       framebuffer info\n");
            Efi.Print("  reboot    cold reset\n");
            Efi.Print("  shutdown  power off\n");
        }
        else if (Eq(cmd, n, "clear"))
        {
            Efi.ST->ConOut->ClearScreen(Efi.ST->ConOut);
        }
        else if (Eq(cmd, n, "mem"))
        {
            Mem();
        }
        else if (Eq(cmd, n, "gop"))
        {
            Gop();
        }
        else if (Eq(cmd, n, "reboot"))
        {
            Efi.ST->RuntimeServices->ResetSystem(EfiResetType.Cold, 0, 0, null);
        }
        else if (Eq(cmd, n, "shutdown"))
        {
            Efi.ST->RuntimeServices->ResetSystem(EfiResetType.Shutdown, 0, 0, null);
        }
        else
        {
            Efi.Print("  unknown command (try 'help')\n");
        }
    }

    static void Gop()
    {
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

    static void Mem()
    {
        EfiBootServices* bs = Efi.ST->BootServices;

        ulong size = 0, key = 0, descSize = 0;
        uint ver = 0;

        // First call fails with BufferTooSmall but tells us the size needed.
        bs->GetMemoryMap(&size, null, &key, &descSize, &ver);

        // AllocatePool itself changes the map, so leave slack.
        size += descSize * 8;

        EfiMemoryDescriptor* map = null;
        ulong st = bs->AllocatePool(EfiMemoryType.LoaderData, size, (void**)&map);
        if (EfiStatus.IsError(st)) { Efi.PrintStatus("  AllocatePool failed: ", st); return; }

        st = bs->GetMemoryMap(&size, map, &key, &descSize, &ver);
        if (EfiStatus.IsError(st))
        {
            Efi.PrintStatus("  GetMemoryMap failed: ", st);
            bs->FreePool(map);
            return;
        }

        ulong count = size / descSize;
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

        bs->FreePool(map);
    }
}