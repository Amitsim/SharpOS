// Keyboard.cs - i8042 init, polling (default) or IRQ1 mode, byte ring for the shell,
static unsafe class Keyboard
{
    const string Lower = "\0\01234567890-=\b\tqwertyuiop[]\n\0asdfghjkl;'`\0\\zxcvbnm,./\0*\0 ";
    const string Upper = "\0\0!@#$%^&*()_+\b\tQWERTYUIOP{}\n\0ASDFGHJKL:\"~\0|ZXCVBNM<>?\0*\0 ";

    public const uint ModShift = 1, ModCtrl = 2, ModAlt = 4;
    public const uint KeyEsc = 0x100, KeyUp = 0x101, KeyDown = 0x102, KeyLeft = 0x103, KeyRight = 0x104,
                      KeyHome = 0x105, KeyEnd = 0x106, KeyPgUp = 0x107, KeyPgDn = 0x108,
                      KeyIns = 0x109, KeyDel = 0x10A, KeyF1 = 0x110;

    const uint EvSlots = 128;                  // power of two, 5 u32 each

    static byte* buf;
    static uint head, tail;
    static uint* evbuf;
    static uint evW, evR;
    static bool shift, ext, ctrl, alt;

    // Diagnostics, filled by InitHw()
    public static bool Present;
    public static bool ResetOk;
    public static bool Translated;
    public static bool IrqMode;
    public static uint IrqBytes, PollBytes;
    public static byte LastScan;

    public static bool Init()
    {
        ulong p = Pmm.AllocPage();
        ulong q = Pmm.AllocPage();
        if (p == 0 || q == 0) return false;
        buf = (byte*)p;
        evbuf = (uint*)q;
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

    public static bool InitHw()
    {
        if (Cpu.In(0x64) == 0xFF) return false;
        Present = true;

        Cmd(0xAD); Cmd(0xA7);
        Drain();

        int cfg = ReadConfig();
        if (cfg < 0) return false;
        cfg = (cfg & ~0x13) | 0x40;
        WriteConfig(cfg);

        Cmd(0xAA); Read();
        WriteConfig(cfg);

        Cmd(0xAE);
        Drain();

        if (Send(0xFF)) ResetOk = Read() == 0xAA;
        Drain();
        if (Send(0xF0)) Send(0x02);
        Send(0xF4);
        Drain();

        int c = ReadConfig();
        Translated = c >= 0 && (c & 0x40) != 0;
        IrqMode = false;
        return true;
    }

    public static void SetIrq(bool on)
    {
        int c = ReadConfig();
        if (c < 0) return;
        WriteConfig(on ? (c | 1) : (c & ~1));
        IrqMode = on;
    }

    public static void LiveTest(uint ticks)
    {
        ulong t0 = Cpu.Ticks;
        while (Cpu.Ticks - t0 < ticks)
        {
            Poll();
            Nvme.Tick();
            Cpu.Pause();
        }
    }

    // ---- Everything below head/tail/evW/evR, the modifier flags and the i8042 data port is protected
    // ---- by Locks.KeyboardQueue()->Guard. Producers: IRQ1, the input thread. Consumers: readers.

    // Caller holds the guard. Pushes one char and wakes the sleeping reader.
    static void PushLocked(byte c)
    {
        buf[head & 4095] = c;
        head++;
        Sched.WakeAllLocked(Locks.KeyboardQueue());
    }

    // Caller holds the guard.
    static void EvPush(uint type, uint key, uint mods)
    {
        if (evW - evR >= EvSlots) return;                   // full: drop
        uint* e = evbuf + (evW & (EvSlots - 1)) * 5;
        e[0] = type; e[1] = key; e[2] = mods; e[3] = 0; e[4] = 0;
        evW++;
    }

    // Caller holds the guard. While an app owns the keyboard events go to the event ring only,
    // otherwise printable keys go to the shell's byte ring.
    static void Emit(bool down, uint key, uint mods)
    {
        if (Input.Active != 0) { EvPush(down ? Input.EvKeyDown : Input.EvKeyUp, key, mods); Sched.WakeAllLocked(Locks.KeyboardQueue()); return; }
        if (down && key < 0x80) PushLocked((byte)key);
    }

    // Key event from another driver (USB). Takes the guard.
    public static void Event(bool down, uint key, uint mods)
    {
        SpinLock* l = &Locks.KeyboardQueue()->Guard;
        ulong f = Lock.Acquire(l);
        Emit(down, key, mods);
        Lock.Release(l, f);
    }

    // Pops one event as { type, key, mods, x, y } into o[0..4].
    public static bool PopEvent(uint* o)
    {
        SpinLock* l = &Locks.KeyboardQueue()->Guard;
        ulong f = Lock.Acquire(l);
        bool ok = evR != evW;
        if (ok)
        {
            uint* e = evbuf + (evR & (EvSlots - 1)) * 5;
            for (int i = 0; i < 5; i++) o[i] = e[i];
            evR++;
        }
        Lock.Release(l, f);
        return ok;
    }

    public static void FlushEvents()
    {
        SpinLock* l = &Locks.KeyboardQueue()->Guard;
        ulong f = Lock.Acquire(l);
        evR = evW;
        Lock.Release(l, f);
    }

    public static void Inject(char c)
    {
        SpinLock* l = &Locks.KeyboardQueue()->Guard;
        ulong f = Lock.Acquire(l);
        PushLocked((byte)c);
        Lock.Release(l, f);
    }

    public static void OnIrq()
    {
        SpinLock* l = &Locks.KeyboardQueue()->Guard;
        ulong f = Lock.Acquire(l);
        IrqBytes++;
        OnScanCode(Cpu.In(0x60));
        Lock.Release(l, f);
    }

    static uint BaseKey(uint code)
    {
        if (code == 0x01) return KeyEsc;
        if (code >= 0x3B && code <= 0x44) return KeyF1 + (code - 0x3B);
        if (code == 0x57) return KeyF1 + 10;
        if (code == 0x58) return KeyF1 + 11;
        if (code >= 58) return 0;
        return (uint)(shift ? Upper[(int)code] : Lower[(int)code]);     // '\0' -> 0 = no key
    }

    static uint ExtKey(uint code)
    {
        if (code == 0x48) return KeyUp;
        if (code == 0x50) return KeyDown;
        if (code == 0x4B) return KeyLeft;
        if (code == 0x4D) return KeyRight;
        if (code == 0x47) return KeyHome;
        if (code == 0x4F) return KeyEnd;
        if (code == 0x49) return KeyPgUp;
        if (code == 0x51) return KeyPgDn;
        if (code == 0x52) return KeyIns;
        if (code == 0x53) return KeyDel;
        if (code == 0x35) return (uint)'/';                              // keypad /
        if (code == 0x1C) return (uint)'\n';                             // keypad enter
        return 0;
    }

    // Caller holds the guard. Scan code set 1 (the controller translates set 2).
    public static void OnScanCode(byte sc)
    {
        LastScan = sc;
        if (sc == 0xE0) { ext = true; return; }
        if (sc == 0xE1) return;                                          // Pause: ignored

        bool e = ext;
        ext = false;
        bool brk = (sc & 0x80) != 0;
        uint code = (uint)(sc & 0x7F);

        if (!e && (code == 0x2A || code == 0x36)) { shift = !brk; return; }
        if (code == 0x1D) { ctrl = !brk; return; }                       // left or right ctrl
        if (code == 0x38) { alt = !brk; return; }                        // left alt or AltGr
        if (e && code == 0x2A) return;                                   // fake shift around PrtSc / Ins etc.

        uint key = e ? ExtKey(code) : BaseKey(code);
        if (key == 0) return;

        uint mods = (shift ? ModShift : 0u) | (ctrl ? ModCtrl : 0u) | (alt ? ModAlt : 0u);
        Emit(!brk, key, mods);
    }

    public static void Poll()
    {
        if (!Present) return;
        SpinLock* l = &Locks.KeyboardQueue()->Guard;
        ulong f = Lock.Acquire(l);
        for (int i = 0; i < 16; i++)
        {
            byte st = Cpu.In(0x64);
            if ((st & 1) == 0) break;
            byte sc = Cpu.In(0x60);
            if ((st & 0x20) != 0) continue;
            PollBytes++;
            OnScanCode(sc);
        }
        Lock.Release(l, f);
    }

    public static int TryRead()
    {
        if (!Sched.Ready) { Xhci.Poll(); Poll(); }

        SpinLock* l = &Locks.KeyboardQueue()->Guard;
        ulong f = Lock.Acquire(l);
        int r = -1;
        if (head != tail) { r = buf[tail & 4095]; tail++; }
        Lock.Release(l, f);
        return r;
    }

    public static int ReadBlocking()
    {
        while (true)
        {
            if (!Sched.Ready)
            {
                int r = TryRead();
                if (r >= 0) return r;
                Cpu.Pause();
                continue;
            }

            WaitQueue* q = Locks.KeyboardQueue();
            ulong f = Lock.Acquire(&q->Guard);
            if (head != tail)
            {
                byte c = buf[tail & 4095];
                tail++;
                Lock.Release(&q->Guard, f);
                return c;
            }
            Sched.Wait(q, f);
        }
    }

    // Background poller for the USB keyboard and the PS/2 port, and the pump that moves key events
    // into the focused app's channel.
    public static void ServiceWait(bool poll)
    {
        if (poll) { Sched.SleepMs(10); return; }
        WaitQueue* q = Locks.KeyboardQueue();
        ulong f = Lock.Acquire(&q->Guard);
        if (evR == evW && Sched.ServicePending == 0)
        {
            if ((f & 0x200) != 0) Sched.Wait(q, f);               // releases the guard
            else Lock.Release(&q->Guard, f);
            f = Lock.Acquire(&q->Guard);
        }
        Sched.ServicePending = 0;
        Lock.Release(&q->Guard, f);
    }

    public static void InputThread(ulong arg)
    {
        while (true)
        {
            Sched.Reap();
            bool poll = Xhci.KbdActive || (Present && (!IrqMode || IrqBytes == 0));   // poll until IRQ1 has proven itself
            if (poll) { Xhci.Poll(); Poll(); }
            Input.Pump();
            Nvme.Tick();
            ServiceWait(poll || Nvme.Busy);
        }
    }
}