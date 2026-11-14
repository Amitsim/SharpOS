// Xhci.cs - step 6a: find, size, map and reset the xHCI controller.
//
// 32-bit register accesses only. Wait loops call Cpu.Rdtsc (an opaque call), so the compiler
// cannot cache the register read across iterations.

static unsafe class Xhci
{
    public static bool Ready;            // BAR sized + mapped, capability registers read
    public static bool ResetDone;
    public static string Error;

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

        if (Paging.Pml4 == 0) { Error = "own page tables not active"; return false; }

        uint cc = Pci.Read32(bus, dev, fn, 8);
        if ((cc >> 8) != 0x0C0330) { Error = "not an xHCI controller"; return false; }

        uint cmd = Pci.Read32(bus, dev, fn, 4) & 0xFFFF;     // upper half is status (write-1-to-clear): keep it 0
        uint o0 = Pci.Read32(bus, dev, fn, 0x10);
        if ((o0 & 1) != 0) { Error = "BAR0 is an I/O BAR"; return false; }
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

        if (Bar == 0) { Error = "BAR0 not assigned by firmware"; return false; }
        if (BarSize < 0x1000 || BarSize > 0x4000000) { Error = "BAR size looks wrong"; return false; }

        int rc = Paging.MapMmio(Bar, BarSize);
        if (rc != 0) { Error = "MapMmio failed"; return false; }

        // ---- capability registers ----
        Cap = (byte*)Bar;
        uint cap0 = Rd(Cap, 0);
        if (cap0 == 0xFFFFFFFF || cap0 == 0) { Error = "capability registers read as 0 / all ones"; return false; }

        CapLen = (byte)(cap0 & 0xFF);
        Version = (ushort)(cap0 >> 16);
        Hcs1 = Rd(Cap, 4);
        Hcs2 = Rd(Cap, 8);
        Hcc1 = Rd(Cap, 0x10);
        DbOff = Rd(Cap, 0x14) & ~3u;
        RtsOff = Rd(Cap, 0x18) & ~0x1Fu;

        if (CapLen < 0x20) { Error = "CAPLENGTH is implausible"; return false; }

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
        if (!Ready) { Error = "not initialised"; return false; }
        ResetDone = false;

        uint cmd = Rd(Op, 0);
        if ((cmd & 1) != 0) Wr(Op, 0, cmd & ~1u);                       // clear Run/Stop
        if (!WaitFor(4, 1, 1, 200)) { Error = "controller never halted (USBSTS.HCH)"; return false; }

        Wr(Op, 0, 2);                                                   // HCRST
        if (!WaitFor(0, 2, 0, 2000)) { Error = "HCRST never cleared"; return false; }
        if (!WaitFor(4, 1u << 11, 0, 2000)) { Error = "CNR never cleared"; return false; }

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
}