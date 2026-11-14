// Keyboard.cs - i8042 init, polling (default) or IRQ1 mode, ring buffer, TryRead().

static unsafe class Keyboard
{
    const string Lower = "\0\01234567890-=\b\tqwertyuiop[]\n\0asdfghjkl;'`\0\\zxcvbnm,./\0*\0 ";
    const string Upper = "\0\0!@#$%^&*()_+\b\tQWERTYUIOP{}\n\0ASDFGHJKL:\"~\0|ZXCVBNM<>?\0*\0 ";

    static byte* buf;
    static uint head, tail;
    static bool shift, ext;

    // Diagnostics, filled by InitHw()
    public static bool Present;       // a controller answers on 0x64
    public static bool ResetOk;       // keyboard acked reset and returned 0xAA
    public static bool Translated;    // controller translates set 2 -> set 1 (our tables are set 1)
    public static bool IrqMode;       // false = TryRead() polls the ports itself, IRQ1 off at the controller
    public static uint IrqBytes, PollBytes;    // bytes taken by the IRQ1 handler / by polling
    public static byte LastScan;

    public static bool Init()
    {
        ulong p = Pmm.AllocPage();
        if (p == 0) return false;
        buf = (byte*)p;
        return true;
    }

    // ------------------------------------------------------------ i8042 plumbing

    static bool CanWrite()
    {
        for (int i = 0; i < 200000; i++) if ((Cpu.In(0x64) & 2) == 0) return true;
        return false;
    }

    static int Read()
    {
        for (int i = 0; i < 400000; i++) if ((Cpu.In(0x64) & 1) != 0) return Cpu.In(0x60);
        return -1;
    }

    static void Cmd(byte c) { if (CanWrite()) Cpu.Out(0x64, c); }
    static void Put(byte d) { if (CanWrite()) Cpu.Out(0x60, d); }

    static void Drain()
    {
        for (int i = 0; i < 256 && (Cpu.In(0x64) & 1) != 0; i++) Cpu.In(0x60);
    }

    // Byte to the keyboard; true on ACK (0xFA), retries on 0xFE (resend).
    static bool Send(byte b)
    {
        for (int t = 0; t < 3; t++)
        {
            Put(b);
            int r = Read();
            if (r == 0xFA) return true;
            if (r != 0xFE) return false;
        }
        return false;
    }

    static int ReadConfig() { Cmd(0x20); return Read(); }
    static void WriteConfig(int c) { Cmd(0x60); Put((byte)c); }

    // Call AFTER ExitBootServices (firmware owns the controller before that), interrupts off.
    // Leaves the controller in polling mode: no IRQ1 needed.
    public static bool InitHw()
    {
        if (Cpu.In(0x64) == 0xFF) return false;        // floating bus: no i8042
        Present = true;

        Cmd(0xAD); Cmd(0xA7);                          // disable both ports
        Drain();

        int cfg = ReadConfig();
        if (cfg < 0) return false;
        cfg = (cfg & ~0x13) | 0x40;                    // IRQ1 off, IRQ12 off, port-1 clock on, translation on
        WriteConfig(cfg);

        Cmd(0xAA); Read();                             // self test (expect 0x55); may reset the config...
        WriteConfig(cfg);                              // ...so write it again

        Cmd(0xAE);                                     // enable port 1
        Drain();

        if (Send(0xFF)) ResetOk = Read() == 0xAA;      // reset + BAT
        Drain();
        if (Send(0xF0)) Send(0x02);                    // scan code set 2; controller translates to set 1
        Send(0xF4);                                    // enable scanning
        Drain();

        int c = ReadConfig();
        Translated = c >= 0 && (c & 0x40) != 0;
        IrqMode = false;
        return true;
    }

    // Enable/disable IRQ1 at the controller. Use once the APIC path delivers it.
    public static void SetIrq(bool on)
    {
        int c = ReadConfig();
        if (c < 0) return;
        WriteConfig(on ? (c | 1) : (c & ~1));
        IrqMode = on;
    }

    public static void OnIrq() { IrqBytes++; OnScanCode(Cpu.In(0x60)); }

    // ------------------------------------------------------------ scancode handling

    public static void Poll()
    {
        if (!Present) return;
        for (int i = 0; i < 16; i++)
        {
            byte st = Cpu.In(0x64);
            if ((st & 1) == 0) return;
            byte sc = Cpu.In(0x60);
            if ((st & 0x20) != 0) continue;            // aux (mouse) byte: drop
            PollBytes++;
            OnScanCode(sc);
        }
    }

    public static int TryRead()
    {
        Xhci.Poll();
        Cpu.Cli();      // stops the IRQ1 handler from grabbing the byte between the status and data reads
        Poll();         // always poll, even in IRQ mode: a dead IRQ1 can no longer kill the keyboard
        Cpu.Sti();
        if (head == tail) return -1;
        byte c = buf[tail & 4095];
        tail++;
        return c;
    }

    public static void OnScanCode(byte sc)
    {
        if (sc == 0xE0) { ext = true; return; }
        if (ext) { ext = false; return; }

        bool brk = (sc & 0x80) != 0;
        int code = sc & 0x7F;

        if (code == 0x2A || code == 0x36) { shift = !brk; return; }
        if (brk || code >= 58) return;

        char c = shift ? Upper[code] : Lower[code];
        if (c == '\0') return;

        buf[head & 4095] = (byte)c;
        head++;
    }

    public static void Inject(char c) { buf[head & 4095] = (byte)c; head++; }

    // Shows live counters for a few seconds so one photo tells which keyboard path works.
    public static void LiveTest(uint seconds)
    {
        Efi.Print("key test, press keys for "); Efi.PrintDec(seconds); Efi.Print(" s:\n");
        ulong perMs = Apic.TscKhz != 0 ? Apic.TscKhz : 2000000UL;
        ulong start = Cpu.Rdtsc(), next = 0, end = perMs * 1000 * seconds;
        uint chars = 0;

        while (true)
        {
            ulong now = Cpu.Rdtsc() - start;
            if (now > end) break;
            if (TryRead() >= 0) chars++;
            if (now >= next)
            {
                next = now + perMs * 100;
                Efi.Print("\r  irq1 "); Efi.PrintDec(IrqBytes);
                Efi.Print("  poll "); Efi.PrintDec(PollBytes);
                Efi.Print("  usb "); Efi.PrintDec(Xhci.KbdReports);
                Efi.Print("  chars "); Efi.PrintDec(chars);
                Efi.Print("  last "); Pci.HexN(LastScan, 2);
                Efi.Print("  8042st "); Pci.HexN(Cpu.In(0x64), 2); Efi.Print("   ");
            }
            Cpu.Pause();
        }
        Efi.Print("\n");
    }
}