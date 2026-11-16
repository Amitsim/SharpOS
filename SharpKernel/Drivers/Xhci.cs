// 32-bit register accesses only. Wait loops call Cpu.Rdtsc (an opaque call), so the compiler
// cannot cache the register read across iterations.

static unsafe class Xhci
{
    public static bool Ready;            // BAR sized + mapped, capability registers read
    public static bool ResetDone;
    public static uint Err;

    public static string ErrText()
    {
        uint e = Err;
        if (e == 1) return "own page tables not active";
        if (e == 2) return "not an xHCI controller";
        if (e == 3) return "BAR0 is an I/O BAR";
        if (e == 4) return "BAR0 not assigned by firmware";
        if (e == 5) return "BAR size looks wrong";
        if (e == 6) return "MapMmio failed";
        if (e == 7) return "capability registers read as 0 / all ones";
        if (e == 8) return "CAPLENGTH is implausible";
        if (e == 9) return "not initialised";
        if (e == 10) return "controller never halted";
        if (e == 11) return "HCRST never cleared";
        if (e == 12) return "CNR never cleared";
        if (e == 13) return "reset the controller first";
        if (e == 14) return "page size is not 4 KiB";
        if (e == 15) return "out of pages";
        if (e == 18) return "controller never left halt";
        if (e == 19) return "host controller error (HCE)";
        if (e == 20) return "no event within 1 s";
        if (e == 21) return "controller not running";
        if (e == 22) return "control transfer failed";
        if (e == 23) return "Enable Slot failed";
        if (e == 24) return "Address Device failed";
        if (e == 25) return "Evaluate Context failed";
        if (e == 26) return "hub (not supported yet)";
        if (e == 27) return "odd configuration descriptor size";
        if (e == 28) return "not a HID boot keyboard";
        if (e == 29) return "Configure Endpoint failed";
        if (e == 30) return "SET_CONFIGURATION failed";
        return "unknown error";
    }

    public static uint Bus, Dev, Fn;
    public static ulong Bar, BarSize;
    public static byte* Cap, Op, Rt, Db;

    public static byte CapLen;
    public static ushort Version;
    public static uint Hcs1, Hcs2, Hcc1, DbOff, RtsOff;
    public static uint Slots, Intrs, Ports, Scratch;
    public static bool Ac64, Csz, RangeOk;

    static uint Rd(byte* b, uint off) => *(uint*)(b + off);
    static void Wr(byte* b, uint off, uint v) { *(uint*)(b + off) = v; }

    // Polls an operational register until (value & mask) == want. Times out after ms.
    static bool WaitFor(uint off, uint mask, uint want, uint ms)
    {
        ulong perMs = Apic.TscKhz != 0 ? Apic.TscKhz : 2000000UL;
        ulong limit = perMs * ms;
        ulong s = Cpu.Rdtsc();
        while ((Rd(Op, off) & mask) != want)
            if (Cpu.Rdtsc() - s > limit) return false;
        return true;
    }

    // ------------------------------------------------------------ init

    // Needs Paging.Init() done (so after ExitBootServices).
    public static bool Init(uint bus, uint dev, uint fn)
    {
        Ready = false; ResetDone = false;
        Bus = bus; Dev = dev; Fn = fn;
        Running = false;

        if (Paging.Pml4 == 0) { Err = 1; return false; }

        uint cc = Pci.Read32(bus, dev, fn, 8);
        if ((cc >> 8) != 0x0C0330) { Err = 2; return false; }

        uint cmd = Pci.Read32(bus, dev, fn, 4) & 0xFFFF;     // upper half is status (write-1-to-clear): keep it 0
        uint o0 = Pci.Read32(bus, dev, fn, 0x10);
        if ((o0 & 1) != 0) { Err = 3; return false; }
        bool is64 = ((o0 >> 1) & 3) == 2;
        uint o1 = is64 ? Pci.Read32(bus, dev, fn, 0x14) : 0;

        // ---- size the BAR: decode off, write all 1s, read back, restore ----
        Pci.Write32(bus, dev, fn, 4, cmd & ~7u);
        Pci.Write32(bus, dev, fn, 0x10, 0xFFFFFFFF);
        uint s0 = Pci.Read32(bus, dev, fn, 0x10);
        uint s1 = 0xFFFFFFFF;                                // 32-bit BAR: upper half of the mask is all 1s
        if (is64)
        {
            Pci.Write32(bus, dev, fn, 0x14, 0xFFFFFFFF);
            s1 = Pci.Read32(bus, dev, fn, 0x14);
        }
        Pci.Write32(bus, dev, fn, 0x10, o0);
        if (is64) Pci.Write32(bus, dev, fn, 0x14, o1);

        ulong mask = ((ulong)s1 << 32) | (s0 & 0xFFFFFFF0u);
        BarSize = ~mask + 1;
        Bar = (ulong)(o0 & 0xFFFFFFF0u) | (is64 ? (ulong)o1 << 32 : 0UL);

        // memory decode + bus master back on (bus master is needed for the rings in 6b)
        Pci.Write32(bus, dev, fn, 4, cmd | 6);

        if (Bar == 0) { Err = 4; return false; }
        if (BarSize < 0x1000 || BarSize > 0x4000000) { Err = 5; return false; }

        if (Paging.MapMmio(Bar, BarSize) != PageResult.Ok) { Err = 6; return false; }

        // ---- capability registers ----
        Cap = (byte*)Bar;
        uint cap0 = Rd(Cap, 0);
        if (cap0 == 0xFFFFFFFF || cap0 == 0) { Err = 7; return false; }

        CapLen = (byte)(cap0 & 0xFF);
        Version = (ushort)(cap0 >> 16);
        Hcs1 = Rd(Cap, 4);
        Hcs2 = Rd(Cap, 8);
        Hcc1 = Rd(Cap, 0x10);
        DbOff = Rd(Cap, 0x14) & ~3u;
        RtsOff = Rd(Cap, 0x18) & ~0x1Fu;

        if (CapLen < 0x20) { Err = 8; return false; }

        Slots = Hcs1 & 0xFF;
        Intrs = (Hcs1 >> 8) & 0x7FF;
        Ports = Hcs1 >> 24;
        Scratch = (((Hcs2 >> 21) & 0x1F) << 5) | ((Hcs2 >> 27) & 0x1F);
        Ac64 = (Hcc1 & 1) != 0;
        Csz = (Hcc1 & 4) != 0;

        Op = Cap + CapLen;
        Rt = Cap + RtsOff;
        Db = Cap + DbOff;

        // Does the BAR actually cover operational ports, interrupter 0 and every doorbell?
        ulong need = (ulong)CapLen + 0x400 + 0x10UL * Ports;
        ulong rtEnd = (ulong)RtsOff + 0x40;
        ulong dbEnd = (ulong)DbOff + 4UL * (Slots + 1);
        if (rtEnd > need) need = rtEnd;
        if (dbEnd > need) need = dbEnd;
        RangeOk = need <= BarSize;

        Ready = true;
        return true;
    }

    // ------------------------------------------------------------ halt + reset

    public static bool Reset()
    {
        if (!Ready) { Err = 9; return false; }
        TakeOwnership();
        KbdActive = false;
        ResetDone = false;

        uint cmd = Rd(Op, 0);
        if ((cmd & 1) != 0) Wr(Op, 0, cmd & ~1u);                       // clear Run/Stop
        if (!WaitFor(4, 1, 1, 200)) { Err = 10; return false; }

        Wr(Op, 0, 2);                                                   // HCRST
        if (!WaitFor(0, 2, 0, 2000)) { Err = 11; return false; }
        if (!WaitFor(4, 1u << 11, 0, 2000)) { Err = 12; return false; }

        ResetDone = true;
        return true;
    }

    // ------------------------------------------------------------ dumps (shell: xhci)

    public static void DumpCaps()
    {
        Efi.Print("  bar0      : "); Efi.PrintHex(Bar);
        Efi.Print("  size "); Efi.PrintHex(BarSize); Efi.Print("\n");
        Efi.Print("  caplen    : "); Efi.PrintDec(CapLen);
        Efi.Print("  hciversion "); Efi.PrintHex(Version); Efi.Print("\n");
        Efi.Print("  slots "); Efi.PrintDec(Slots);
        Efi.Print("  interrupters "); Efi.PrintDec(Intrs);
        Efi.Print("  ports "); Efi.PrintDec(Ports);
        Efi.Print("  scratchpads "); Efi.PrintDec(Scratch); Efi.Print("\n");
        Efi.Print("  hccparams1: "); Efi.PrintHex(Hcc1);
        Efi.Print("  64-bit "); Efi.Print(Ac64 ? "yes" : "no");
        Efi.Print("  ctx size "); Efi.Print(Csz ? "64" : "32"); Efi.Print("\n");
        Efi.Print("  op  "); Efi.PrintHex((ulong)Op); Efi.Print("\n");
        Efi.Print("  rt  "); Efi.PrintHex((ulong)Rt); Efi.Print("  (rtsoff "); Efi.PrintHex(RtsOff); Efi.Print(")\n");
        Efi.Print("  db  "); Efi.PrintHex((ulong)Db); Efi.Print("  (dboff "); Efi.PrintHex(DbOff); Efi.Print(")\n");
        Efi.Print("  BAR covers all registers: "); Efi.Print(RangeOk ? "yes\n" : "NO\n");
    }

    public static void DumpOp()
    {
        Efi.Print("  usbcmd    : "); Efi.PrintHex(Rd(Op, 0)); Efi.Print("\n");
        uint sts = Rd(Op, 4);
        Efi.Print("  usbsts    : "); Efi.PrintHex(sts);
        Efi.Print((sts & 1) != 0 ? " halted" : " running");
        Efi.Print((sts & (1u << 11)) != 0 ? " CNR" : " ready"); Efi.Print("\n");
        Efi.Print("  config    : "); Efi.PrintHex(Rd(Op, 0x38));
        Efi.Print("  dcbaap "); Efi.PrintHex(Rd(Op, 0x30)); Efi.Print("\n");
    }

    static void Stop()
    {
        if (!Ready) return;
        Wr(Op, 0, Rd(Op, 0) & ~1u);
        WaitFor(4, 1, 1, 200);
        Running = false;
    }

    public static bool Running;
    public static ulong Dcbaa, CmdRing, EvRing, Erst;
    public static uint LastCode, LastSlot, Skipped;

    static ulong scratchArr;
    static uint cmdIdx, cmdCycle, evIdx, evCycle;
    const uint RingTrbs = 256;               // one 4 KiB page per ring; last command TRB is a Link

    static void Wr64(byte* b, uint off, ulong v) { Wr(b, off, (uint)v); Wr(b, off + 4, (uint)(v >> 32)); }
    static void Barrier() => Cpu.Pause();    // opaque call: keeps the compiler from reordering TRB stores
    static ulong PerMs() => Apic.TscKhz != 0 ? Apic.TscKhz : 2000000UL;

    static void Delay(uint ms)
    {
        ulong s = Cpu.Rdtsc(), n = PerMs() * ms;
        while (Cpu.Rdtsc() - s < n) { }
    }

    public static bool Start()
    {
        if (!Ready || !ResetDone) { Err = 13; return false; }
        if ((Rd(Op, 8) & 1) == 0) { Err = 14; return false; }

        if (Dcbaa == 0)
        {
            ulong a = Pmm.AllocPage(), b = Pmm.AllocPage(), c = Pmm.AllocPage(), d = Pmm.AllocPage();
            if (a == 0 || b == 0 || c == 0 || d == 0) { Err = 15; return false; }
            Dcbaa = a; CmdRing = b; EvRing = c; Erst = d;

            if (Scratch > 0)
            {
                ulong np = ((ulong)Scratch * 8 + 4095) / 4096;
                scratchArr = Pmm.AllocPages(np);
                if (scratchArr == 0) { Err = 15; return false; }
                Pmm.Zero(scratchArr, np);
                for (uint i = 0; i < Scratch; i++)
                {
                    ulong pg = Pmm.AllocPage();
                    if (pg == 0) { Err = 15; return false; }
                    Pmm.Zero(pg, 1);
                    ((ulong*)scratchArr)[i] = pg;
                }
            }
        }

        Pmm.Zero(Dcbaa, 1); Pmm.Zero(CmdRing, 1); Pmm.Zero(EvRing, 1); Pmm.Zero(Erst, 1);
        ((ulong*)Dcbaa)[0] = scratchArr;                     // slot 0 = scratchpad array (0 if none)

        // command ring: Link TRB in the last slot, pointing back to the start, Toggle Cycle set
        uint* l = (uint*)(CmdRing + (ulong)(RingTrbs - 1) * 16);
        l[0] = (uint)CmdRing; l[1] = (uint)(CmdRing >> 32); l[2] = 0;
        l[3] = (6u << 10) | 2;                               // type 6 (Link) | TC, cycle 0 for now

        // event ring segment table: one segment
        *(ulong*)Erst = EvRing;
        *(uint*)(Erst + 8) = RingTrbs;

        cmdIdx = 0; cmdCycle = 1; evIdx = 0; evCycle = 1; Skipped = 0;

        Wr(Op, 0x38, Slots);                                 // CONFIG: enable all slots
        Wr64(Op, 0x30, Dcbaa);                               // DCBAAP
        Wr64(Op, 0x18, CmdRing | 1);                         // CRCR: ring base | RCS = 1

        byte* ir = Rt + 0x20;                                // interrupter 0
        Wr(ir, 0x08, 1);                                     // ERSTSZ
        Wr64(ir, 0x18, EvRing);                              // ERDP
        Wr64(ir, 0x10, Erst);                                // ERSTBA last: this arms the ring

        Wr(Op, 0, Rd(Op, 0) | 1);                            // USBCMD.RS = run
        if (!WaitFor(4, 1, 0, 200)) { Err = 18; return false; }
        if ((Rd(Op, 4) & (1u << 12)) != 0) { Err = 19; return false; }

        Running = true;
        return true;
    }

    static void AdvanceEvent()
    {
        evIdx++;
        if (evIdx == RingTrbs) { evIdx = 0; evCycle ^= 1; }
        Wr64(Rt + 0x20, 0x18, (EvRing + (ulong)evIdx * 16) | 8);   // new dequeue pointer, clear EHB
    }

    static bool WaitEvent(uint wantType, ulong wantPtr)
    {
        ulong s = Cpu.Rdtsc(), limit = PerMs() * 1000;
        while (true)
        {
            uint* e = (uint*)(EvRing + (ulong)evIdx * 16);
            if ((e[3] & 1) == evCycle)
            {
                uint type = (e[3] >> 10) & 0x3F;
                ulong ptr = ((ulong)e[1] << 32) | e[0];
                LastCode = e[2] >> 24;
                LastSlot = e[3] >> 24;
                AdvanceEvent();
                if (type == wantType && ptr == wantPtr) return true;
                Skipped++;                                   // e.g. port status change: not what we wait for
                continue;
            }
            if (Cpu.Rdtsc() - s > limit) { Err = 20; return false; }
        }
    }

    // Pushes one TRB on the command ring, rings doorbell 0, waits for its completion event.
    public static bool Command(ulong param, uint status, uint control)
    {
        if (!Running) { Err = 21; return false; }

        ulong addr = CmdRing + (ulong)cmdIdx * 16;
        uint* t = (uint*)addr;
        t[0] = (uint)param; t[1] = (uint)(param >> 32); t[2] = status;
        Barrier();
        t[3] = control | cmdCycle;                           // cycle bit last: hands the TRB to the controller

        cmdIdx++;
        if (cmdIdx == RingTrbs - 1)                          // reached the Link TRB: hand it over, wrap, flip
        {
            uint* l = (uint*)(CmdRing + (ulong)(RingTrbs - 1) * 16);
            Barrier();
            l[3] = (6u << 10) | 2 | cmdCycle;
            cmdIdx = 0; cmdCycle ^= 1;
        }

        Barrier();
        Wr(Db, 0, 0);                                        // doorbell 0 = command ring
        return WaitEvent(33, addr);                          // 33 = Command Completion Event
    }

    public static bool NoOp() => Command(0, 0, 23u << 10);   // TRB type 23 = No-Op Command

    public static uint Drain()
    {
        uint n = 0;
        while (true)
        {
            uint* e = (uint*)(EvRing + (ulong)evIdx * 16);
            if ((e[3] & 1) != evCycle) break;
            AdvanceEvent();
            n++;
        }
        return n;
    }

    static string SpeedName(uint s)
    {
        if (s == 1) return "full (12 Mb/s)";
        if (s == 2) return "low (1.5 Mb/s)";
        if (s == 3) return "high (480 Mb/s)";
        if (s == 4) return "super (5 Gb/s)";
        if (s == 5) return "super+ (10 Gb/s)";
        return "?";
    }

    // PORTSC has write-1-to-clear bits, so write only PP + the bit we want, never read-modify-write.
    static bool ResetPort(uint off)
    {
        Wr(Op, off, 0x200 | 0x10);                           // PP | PR
        if (!WaitFor(off, 1u << 21, 1u << 21, 500)) return false;   // PRC: reset complete
        Wr(Op, off, 0x200 | 0x00FE0000);                     // clear all change bits
        return true;
    }

    public static void ScanPorts()
    {
        Delay(100);                                          // let connect debounce settle (real hardware)
        uint found = 0;
        for (uint i = 0; i < Ports; i++)
        {
            uint off = 0x400 + 0x10 * i;
            uint sc = Rd(Op, off);
            if ((sc & 1) == 0) continue;                     // CCS: nothing connected
            found++;

            Efi.Print("  port "); Efi.PrintDec(i + 1); Efi.Print(": device");
            if ((sc & 2) == 0)                               // not enabled yet (USB2 needs a port reset)
            {
                Efi.Print(", resetting");
                if (!ResetPort(off)) { Efi.Print(" - TIMEOUT\n"); continue; }
                sc = Rd(Op, off);
            }
            Efi.Print(", speed "); Efi.Print(SpeedName((sc >> 10) & 0xF));
            Efi.Print(", enabled "); Efi.Print((sc & 2) != 0 ? "yes" : "NO");
            Efi.Print("  portsc "); Efi.PrintHex(sc); Efi.Print("\n");
        }
        if (found == 0) Efi.Print("  no devices connected\n");
    }

    public static void DumpRings()
    {
        Efi.Print("  dcbaa "); Efi.PrintHex(Dcbaa);
        Efi.Print("  cmd ring "); Efi.PrintHex(CmdRing); Efi.Print("\n");
        Efi.Print("  event ring "); Efi.PrintHex(EvRing);
        Efi.Print("  erst "); Efi.PrintHex(Erst); Efi.Print("\n");
    }

    struct Ring { public ulong Base; public uint Idx, Cycle; }

    public static bool KbdActive;
    public static uint DevSlot, KbdDci, FailCode, KbdReports;
    public static ushort DevVid, DevPid;
    public static byte DevClass;

    static Ring* ep0;
    static Ring* kring;
    static ulong inCtx, ep0Page, kPage, xbPage;
    static byte* xb;                         // scratch: descriptors at 0, HID reports at 3072 / 3088
    static uint cs;                          // context entry size: 32 or 64

    // Usages 0x04..0x38 (US layout)
    const string KLower = "abcdefghijklmnopqrstuvwxyz1234567890\n\0\b\t -=[]\\\0;'`,./";
    const string KUpper = "ABCDEFGHIJKLMNOPQRSTUVWXYZ!@#$%^&*()\n\0\b\t _+{}|\0:\"~<>?";

    // BIOS -> OS handoff (USB Legacy Support capability). QEMU has none; real hardware usually does.
    static void TakeOwnership()
    {
        uint xecp = (Hcc1 >> 16) & 0xFFFF;
        for (int guard = 0; xecp != 0 && guard < 64; guard++)
        {
            uint off = xecp * 4;
            if (off + 8 > BarSize) break;
            uint hdr = Rd(Cap, off);
            if ((hdr & 0xFF) == 1)
            {
                if ((hdr & (1u << 16)) != 0)                       // BIOS owns it
                {
                    Wr(Cap, off, hdr | (1u << 24));                // request OS ownership
                    ulong s = Cpu.Rdtsc(), lim = PerMs() * 1000;
                    while ((Rd(Cap, off) & (1u << 16)) != 0)
                        if (Cpu.Rdtsc() - s > lim) break;
                }
                Wr(Cap, off + 4, 0);                               // no more SMIs
                break;
            }
            uint next = (hdr >> 8) & 0xFF;
            if (next == 0) break;
            xecp += next;
        }
    }

    static ulong Push(Ring* r, ulong param, uint status, uint control)
    {
        ulong addr = r->Base + (ulong)r->Idx * 16;
        uint* t = (uint*)addr;
        t[0] = (uint)param; t[1] = (uint)(param >> 32); t[2] = status;
        Barrier();
        t[3] = control | r->Cycle;
        r->Idx++;
        if (r->Idx == RingTrbs - 1)
        {
            uint* l = (uint*)(r->Base + (ulong)(RingTrbs - 1) * 16);
            l[0] = (uint)r->Base; l[1] = (uint)(r->Base >> 32); l[2] = 0;
            Barrier();
            l[3] = (6u << 10) | 2 | r->Cycle;
            r->Idx = 0; r->Cycle ^= 1;
        }
        return addr;
    }

    static ulong Setup(uint rtype, uint req, uint value, uint index, uint len) =>
        rtype | ((ulong)req << 8) | ((ulong)value << 16) | ((ulong)index << 32) | ((ulong)len << 48);

    static uint* Ctx(ulong b, uint idx) => (uint*)(b + (ulong)idx * cs);

    // One control transfer on EP0 of DevSlot: setup, optional data stage, status.
    static bool Control(ulong setup, ulong buf, uint len)
    {
        bool dataIn = (setup & 0x80) != 0;
        uint trt = len == 0 ? 0u : (dataIn ? 3u : 2u);
        Push(ep0, setup, 8, (2u << 10) | (1u << 6) | (trt << 16));
        if (len != 0) Push(ep0, buf, len, (3u << 10) | (dataIn ? 1u << 16 : 0u));
        ulong last = Push(ep0, 0, 0, (4u << 10) | (1u << 5) | ((len == 0 || !dataIn) ? 1u << 16 : 0u));
        Barrier();
        Wr(Db, DevSlot * 4, 1);
        if (!WaitEvent(32, last)) return false;              // 32 = Transfer Event
        FailCode = LastCode;
        if (LastCode != 1) { Err = 22; return false; }
        return true;
    }

    static bool OpenDevice(uint port, uint speed)
    {
        DevVid = 0; DevPid = 0; DevClass = 0; DevSlot = 0; FailCode = 0;
        cs = Csz ? 64u : 32u;

        if (inCtx == 0)
        {
            inCtx = Pmm.AllocPage(); ep0Page = Pmm.AllocPage(); kPage = Pmm.AllocPage(); xbPage = Pmm.AllocPage();
            ulong st = Pmm.AllocPage();
            if (inCtx == 0 || ep0Page == 0 || kPage == 0 || xbPage == 0 || st == 0) { Err = 15; return false; }
            Pmm.Zero(st, 1);
            ep0 = (Ring*)st; kring = (Ring*)(st + 64);
            xb = (byte*)xbPage;
        }

        if (!Command(0, 0, 9u << 10)) return false;          // Enable Slot
        FailCode = LastCode;
        if (LastCode != 1 || LastSlot == 0) { Err = 23; return false; }
        DevSlot = LastSlot;

        ulong outCtx = Pmm.AllocPage();
        if (outCtx == 0) { Err = 15; return false; }
        Pmm.Zero(outCtx, 1);
        ((ulong*)Dcbaa)[DevSlot] = outCtx;

        Pmm.Zero(ep0Page, 1);
        ep0->Base = ep0Page; ep0->Idx = 0; ep0->Cycle = 1;

        // input context: control, slot, EP0
        Pmm.Zero(inCtx, 1);
        uint* icc = Ctx(inCtx, 0);
        uint* sl = Ctx(inCtx, 1);
        uint* e0 = Ctx(inCtx, 2);
        icc[1] = 3;                                          // add slot + EP0
        sl[0] = (speed << 20) | (1u << 27);
        sl[1] = (port + 1) << 16;
        uint mps = (speed >= 4) ? 512u : (speed == 2 ? 8u : 64u);
        e0[1] = (3u << 1) | (4u << 3) | (mps << 16);         // CErr 3, type Control, max packet
        e0[2] = (uint)(ep0Page | 1); e0[3] = (uint)(ep0Page >> 32);
        e0[4] = 8;

        if (!Command(inCtx, 0, (11u << 10) | (DevSlot << 24))) return false;   // Address Device
        FailCode = LastCode;
        if (LastCode != 1) { Err = 24; return false; }
        Delay(10);

        // first 8 bytes: learn the real EP0 packet size
        Pmm.Zero(xbPage, 1);
        if (!Control(Setup(0x80, 6, 0x0100, 0, 8), xbPage, 8)) return false;
        uint real = xb[7];
        if (speed >= 4) real = real < 16 ? (1u << (int)real) : 0u;
        if (real != 0 && real != mps)
        {
            e0[1] = (3u << 1) | (4u << 3) | (real << 16);
            icc[1] = 2;                                      // EP0 only
            if (!Command(inCtx, 0, (13u << 10) | (DevSlot << 24))) return false;   // Evaluate Context
            FailCode = LastCode;
            if (LastCode != 1) { Err = 25; return false; }
        }

        Pmm.Zero(xbPage, 1);
        if (!Control(Setup(0x80, 6, 0x0100, 0, 18), xbPage, 18)) return false;
        DevClass = xb[4];
        DevVid = (ushort)(xb[8] | (xb[9] << 8));
        DevPid = (ushort)(xb[10] | (xb[11] << 8));
        if (DevClass == 9) { Err = 26; return false; }

        Pmm.Zero(xbPage, 1);
        if (!Control(Setup(0x80, 6, 0x0200, 0, 9), xbPage, 9)) return false;
        uint total = (uint)(xb[2] | (xb[3] << 8));
        if (total < 9 || total > 2048) { Err = 27; return false; }
        Pmm.Zero(xbPage, 1);
        if (!Control(Setup(0x80, 6, 0x0200, 0, total), xbPage, total)) return false;

        // find a HID boot keyboard interface and its interrupt-IN endpoint
        uint cfgVal = xb[5];
        bool inKbd = false, found = false;
        uint ifNum = 0, epAddr = 0, epMps = 0, epIv = 0;
        uint p = 0;
        while (p + 2 <= total)
        {
            uint l = xb[p], t = xb[p + 1];
            if (l < 2) break;
            if (t == 4 && p + 9 <= total)
            {
                inKbd = !found && xb[p + 5] == 3 && xb[p + 6] == 1 && xb[p + 7] == 1;
                if (inKbd) ifNum = xb[p + 2];
            }
            else if (t == 5 && inKbd && p + 7 <= total)
            {
                if ((xb[p + 2] & 0x80) != 0 && (xb[p + 3] & 3) == 3)
                {
                    epAddr = xb[p + 2];
                    epMps = (uint)(xb[p + 4] | (xb[p + 5] << 8)) & 0x7FF;
                    epIv = xb[p + 6];
                    found = true; inKbd = false;
                }
            }
            p += l;
        }
        if (!found) { Err = 28; return false; }

        uint dci = (epAddr & 15) * 2 + 1;
        uint iv;
        if (speed >= 3) { iv = epIv == 0 ? 0u : epIv - 1; if (iv > 15) iv = 15; }
        else
        {
            uint v = (epIv == 0 ? 1u : epIv) * 8;            // ms -> 125 us units, then floor(log2)
            iv = 0; while ((v >> 1) != 0) { v >>= 1; iv++; }
            if (iv < 3) iv = 3; if (iv > 10) iv = 10;
        }

        Pmm.Zero(kPage, 1);
        kring->Base = kPage; kring->Idx = 0; kring->Cycle = 1;

        icc[0] = 0;
        icc[1] = 1u | (1u << (int)dci);                      // slot + the interrupt endpoint
        sl[0] = (speed << 20) | (dci << 27);
        uint* ep = Ctx(inCtx, dci + 1);
        ep[0] = iv << 16;
        ep[1] = (3u << 1) | (7u << 3) | (epMps << 16);       // CErr 3, type Interrupt IN
        ep[2] = (uint)(kPage | 1); ep[3] = (uint)(kPage >> 32);
        ep[4] = 8 | (8u << 16);                              // avg TRB length, max ESIT payload

        if (!Command(inCtx, 0, (12u << 10) | (DevSlot << 24))) return false;   // Configure Endpoint
        FailCode = LastCode;
        if (LastCode != 1) { Err = 29; return false; }

        if (!Control(Setup(0x00, 9, cfgVal, 0, 0), 0, 0)) { Err = 30; return false; }
        Control(Setup(0x21, 0x0B, 0, ifNum, 0), 0, 0);       // SET_PROTOCOL(boot); not fatal if refused

        KbdDci = dci;
        for (int i = 0; i < 32; i++) xb[3072 + i] = 0;
        Requeue();
        KbdActive = true;
        return true;
    }

    static void Requeue()
    {
        for (int i = 0; i < 8; i++) xb[3072 + i] = 0;
        Push(kring, (ulong)xb + 3072, 8, (1u << 10) | (1u << 5) | (1u << 2));   // Normal TRB, IOC + ISP
        Barrier();
        Wr(Db, DevSlot * 4, KbdDci);
    }

    // HID usage -> key value (same values as the PS/2 path). 0 = ignore.
    static uint UsbKey(byte k, bool shift)
    {
        if (k >= 4 && k <= 0x38)
        {
            char c = shift ? KUpper[k - 4] : KLower[k - 4];
            if (c != '\0') return (uint)c;
        }
        if (k == 0x29) return Keyboard.KeyEsc;
        if (k >= 0x3A && k <= 0x45) return Keyboard.KeyF1 + (uint)(k - 0x3A);
        if (k == 0x49) return Keyboard.KeyIns;
        if (k == 0x4A) return Keyboard.KeyHome;
        if (k == 0x4B) return Keyboard.KeyPgUp;
        if (k == 0x4C) return Keyboard.KeyDel;
        if (k == 0x4D) return Keyboard.KeyEnd;
        if (k == 0x4E) return Keyboard.KeyPgDn;
        if (k == 0x4F) return Keyboard.KeyRight;
        if (k == 0x50) return Keyboard.KeyLeft;
        if (k == 0x51) return Keyboard.KeyDown;
        if (k == 0x52) return Keyboard.KeyUp;
        return 0;
    }

    static void HandleReport()
    {
        byte* r = xb + 3072;
        byte* prev = xb + 3088;
        KbdReports++;
        if (r[2] == 1) return;                               // rollover error report: ignore, keep prev

        uint m = r[0];
        bool shift = (m & 0x22) != 0;
        uint mods = (shift ? Keyboard.ModShift : 0u) | ((m & 0x11) != 0 ? Keyboard.ModCtrl : 0u)
                  | ((m & 0x44) != 0 ? Keyboard.ModAlt : 0u);

        for (int i = 2; i < 8; i++)                          // released: in prev, not in r
        {
            byte k = prev[i];
            if (k < 4) continue;
            bool held = false;
            for (int j = 2; j < 8; j++) if (r[j] == k) held = true;
            if (held) continue;
            uint key = UsbKey(k, (prev[0] & 0x22) != 0);
            if (key != 0) Keyboard.Event(false, key, mods);
        }
        for (int i = 2; i < 8; i++)                          // pressed: in r, not in prev
        {
            byte k = r[i];
            if (k < 4) continue;
            bool was = false;
            for (int j = 2; j < 8; j++) if (prev[j] == k) was = true;
            if (was) continue;
            uint key = UsbKey(k, shift);
            if (key != 0) Keyboard.Event(true, key, mods);
        }
        for (int i = 0; i < 8; i++) prev[i] = r[i];
    }

    // Non-blocking: call from the keyboard read loop.
    public static void Poll()
    {
        if (!KbdActive || !Running) return;
        while (true)
        {
            uint* e = (uint*)(EvRing + (ulong)evIdx * 16);
            if ((e[3] & 1) != evCycle) break;
            uint type = (e[3] >> 10) & 0x3F;
            uint code = e[2] >> 24;
            uint slot = e[3] >> 24;
            AdvanceEvent();
            if (type == 32 && slot == DevSlot)
            {
                if (code == 1 || code == 13) HandleReport();
                Requeue();
            }
        }
    }

    // ---------------------------------------------------------------- boot-time summary

    public static void AutoStart()
    {
        Pci.Scan();
        Efi.Print("usb: "); Efi.PrintDec(Pci.UsbCount); Efi.Print(" controllers, ");
        Efi.PrintDec(Pci.XhciCount); Efi.Print(" xHCI\n");

        for (uint n = 0; n < Pci.XhciCount && !KbdActive; n++)
        {
            uint loc = Pci.NthXhci(n);
            if (loc == 0xFFFFFFFF) break;
            TryController(n, loc >> 16, (loc >> 8) & 0xFF, loc & 0xFF);
        }
        Efi.Print(KbdActive ? "  USB keyboard: ACTIVE\n" : "  USB keyboard: none\n");
    }

    static void TryController(uint n, uint bus, uint dev, uint fn)
    {
        uint id = Pci.Read32(bus, dev, fn, 0);
        Efi.Print("  xhci #"); Efi.PrintDec(n); Efi.Print(" ");
        Pci.HexN(bus, 2); Efi.Print(":"); Pci.HexN(dev, 2); Efi.Print("."); Pci.HexN(fn, 1);
        Efi.Print("  "); Pci.HexN(id & 0xFFFF, 4); Efi.Print(":"); Pci.HexN(id >> 16, 4); Efi.Print("\n");

        if (!Init(bus, dev, fn)) { Efi.Print("    init failed: "); Efi.Print(ErrText()); Efi.Print("\n"); return; }
        if (!Reset()) { Efi.Print("    reset failed: "); Efi.Print(ErrText()); Efi.Print("\n"); return; }
        if (!Start()) { Efi.Print("    start failed: "); Efi.Print(ErrText()); Efi.Print("\n"); return; }
        Efi.Print("    running, "); Efi.PrintDec(Ports); Efi.Print(" ports, ctx ");
        Efi.PrintDec(Csz ? 64u : 32u); Efi.Print("\n");

        Delay(100);
        uint connected = 0;
        for (uint i = 0; i < Ports; i++)
        {
            uint off = 0x400 + 0x10 * i;
            uint sc = Rd(Op, off);
            if ((sc & 1) == 0) continue;
            connected++;
            Efi.Print("    port "); Efi.PrintDec(i + 1);
            if ((sc & 2) == 0)
            {
                if (!ResetPort(off)) { Efi.Print(": reset timeout\n"); continue; }
                Delay(20);
                sc = Rd(Op, off);
            }
            uint sp = (sc >> 10) & 0xF;
            Efi.Print(": "); Efi.Print(SpeedName(sp));
            if (KbdActive) { Efi.Print("\n"); continue; }

            bool ok = OpenDevice(i, sp);
            Efi.Print("  "); Pci.HexN(DevVid, 4); Efi.Print(":"); Pci.HexN(DevPid, 4);
            Efi.Print(" class "); Efi.PrintDec(DevClass);
            if (ok) Efi.Print("  -> keyboard\n");
            else
            {
                Efi.Print("  -> "); Efi.Print(ErrText());
                Efi.Print(" (code "); Efi.PrintDec(FailCode); Efi.Print(")\n");
                if (DevSlot != 0)
                {
                    Command(0, 0, (10u << 10) | (DevSlot << 24));   // Disable Slot
                    ((ulong*)Dcbaa)[DevSlot] = 0;
                }
            }
        }
        if (connected == 0) Efi.Print("    no devices on root ports\n");
        if (!KbdActive) Stop();                                      // done with it: don't leave it writing events
    }
}