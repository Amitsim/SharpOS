// Apic.cs - step 4: LAPIC + IOAPIC, LAPIC timer (100 Hz), PIC off.
//
// Vectors reuse the existing 48 stubs: 33 = keyboard (IRQ1 via IOAPIC), 34 = LAPIC timer,
// 47 = LAPIC spurious. If anything fails before the commit point, Init() returns false
// and the legacy PIC path stays exactly as it was.

static unsafe class Apic
{
    public static bool Active;
    public static ulong Base;
    public static uint Id;
    public static ulong TimerPerMs;      // LAPIC timer counts per ms at divide-by-16
    public static ulong TscKhz;          // TSC cycles per ms
    public static bool KbdIrq;
    public static bool Tickless, TscDeadline;

    public static bool StartTickless()               // BSP, after Sched.Init and Clock.Init
    {
        if (!Active || TscKhz == 0) return false;
        uint* r = stackalloc uint[4];
        Cpu.Cpuid(1, r);
        TscDeadline = (r[2] & (1u << 24)) != 0;
        ulong fl = Cpu.SaveFlags();
        Cpu.Cli();
        SetTimerMode();
        Tickless = true;
        ArmAt(Cpu.Rdtsc());                          // enter the scheduler at once, it arms the real deadline
        Cpu.RestoreFlags(fl);
        return true;
    }

    static void SetTimerMode()                       // this CPU only
    {
        Wr(0x320, 0x10000 | VecTimer);
        Wr(0x380, 0);
        Wr(0x3E0, 3);
        Wr(0x320, (TscDeadline ? 0x40000u : 0u) | VecTimer);
        Rd(0x320);                                   // the LVT write must land before the first arm
        uint bar = 0; Cpu.Xchg(&bar, 0);
    }

    public static void ArmAt(ulong tsc)
    {
        if (!Tickless) return;
        if (TscDeadline) { Cpu.Wrmsr(0x6E0, tsc); return; }
        ulong now = Cpu.Rdtsc(), khz = Clock.Khz;
        ulong d = tsc > now ? tsc - now : 0;
        if (d > 100 * khz) d = 100 * khz;            // far away: wake early and look again
        ulong cnt = d * TimerPerMs / khz;
        if (cnt < 1) cnt = 1;
        if (cnt > 0xFFFFFFFFUL) cnt = 0xFFFFFFFFUL;
        Wr(0x380, (uint)cnt);
    }

    public static void Disarm()
    {
        if (!Tickless) return;
        if (TscDeadline) Cpu.Wrmsr(0x6E0, 0); else Wr(0x380, 0);
    }

    const byte VecKbd = 33, VecTimer = 34, VecSpurious = 47;

    static byte* lapic;

    static uint Rd(uint r) => *(uint*)(lapic + r);
    static void Wr(uint r, uint v) { *(uint*)(lapic + r) = v; }
    public static void Eoi() { *(uint*)(lapic + 0xB0) = 0; }

    static uint IoRd(byte* io, uint reg) { *(uint*)io = reg; return *(uint*)(io + 0x10); }
    static void IoWr(byte* io, uint reg, uint v) { *(uint*)io = reg; *(uint*)(io + 0x10) = v; }

    static void WaitIcr()
    {
        ulong s = Cpu.Rdtsc();
        while ((Rd(0x300) & 0x1000) != 0)
            if (Cpu.Rdtsc() - s > 400000000UL) break;        // never hang the sender
    }

    // Fixed-delivery IPI to one CPU. Any context.
    public static void SendIpi(uint apicId, byte vector)
    {
        if (!Active) return;
        SpinLock* l = Locks.IpiLock();
        ulong f = Lock.Acquire(l);
        WaitIcr();
        Wr(0x310, apicId << 24);
        Wr(0x300, 0x4000u | vector);                         // level assert, edge, fixed
        Lock.Release(l, f);
    }

    public static void SendSelf(byte vector)
    {
        if (!Active) return;
        SpinLock* l = Locks.IpiLock();
        ulong f = Lock.Acquire(l);
        WaitIcr();
        Wr(0x300, 0x40000u | 0x4000u | vector);              // shorthand: self
        Lock.Release(l, f);
    }

    public static void SendAllButSelf(byte vector)           // 8b: halt-all, TLB shootdown
    {
        if (!Active) return;
        SpinLock* l = Locks.IpiLock();
        ulong f = Lock.Acquire(l);
        WaitIcr();
        Wr(0x300, 0xC0000u | 0x4000u | vector);
        Lock.Release(l, f);
    }

    public static void SendRaw(uint apicId, uint low)
    {
        SpinLock* l = Locks.IpiLock();
        ulong f = Lock.Acquire(l);
        WaitIcr();
        Wr(0x310, apicId << 24);
        Wr(0x300, low);
        Lock.Release(l, f);
    }

    // Panic only: no lock, NMI to everyone else.
    public static void NmiOthers()
    {
        WaitIcr();
        Wr(0x300, 0xC0000u | 0x4000u | 0x400u);
    }

    public static void Udelay(uint us)
    {
        ulong n = (TscKhz != 0 ? TscKhz : 2000000UL) / 1000 * us;
        ulong s = Cpu.Rdtsc();
        while (Cpu.Rdtsc() - s < n) { }
    }

    // On an AP, IF off. Same setup the BSP gets in Init(), without calibration or IOAPIC.
    public static void InitAp()
    {
        ulong b = Cpu.Rdmsr(0x1B);
        if ((b & 0x400) != 0) { Cpu.Wrmsr(0x1B, b & ~0xC00UL); }
        Cpu.Wrmsr(0x1B, (Base & 0x000FFFFFFFFFF000UL) | 0x800);
        Wr(0x80, 0);
        Wr(0xF0, 0x100 | VecSpurious);
        Wr(0x350, 0x10000);
        Wr(0x360, 0x10000);
        if (Tickless) { SetTimerMode(); return; }
        Wr(0x3E0, 3);
        Wr(0x320, 0x20000 | VecTimer);
        Wr(0x380, (uint)(TimerPerMs * 10));
    }

    // ------------------------------------------------------------ IOAPIC

    static byte* IoFor(uint gsi, uint* pin)
    {
        for (uint i = 0; i < Acpi.IoApicCount; i++)
        {
            byte* io = (byte*)Acpi.IoApicAddr(i);
            uint bas = Acpi.IoApicGsiBase(i);
            uint max = (IoRd(io, 1) >> 16) & 0xFF;
            if (gsi >= bas && gsi <= bas + max) { *pin = gsi - bas; return io; }
        }
        return null;
    }

    // Routes an ISA IRQ (respecting MADT overrides) to a vector on this CPU.
    static bool Route(byte irq, byte vector)
    {
        ushort fl = 0;
        uint gsi = Acpi.IrqToGsi(irq, &fl);
        uint pin = 0;
        byte* io = IoFor(gsi, &pin);
        if (io == null) return false;

        uint low = vector;                                  // fixed delivery, physical destination
        if ((fl & 3) == 3) low |= 1u << 13;                 // active low
        if (((fl >> 2) & 3) == 3) low |= 1u << 15;          // level triggered

        IoWr(io, 0x11 + pin * 2, Id << 24);                 // destination first,
        IoWr(io, 0x10 + pin * 2, low);                      // then unmask
        return true;
    }

    // ------------------------------------------------------------ calibration

    // Measures LAPIC timer counts and TSC cycles over 20 ms. PM timer first (no interrupts
    // needed), PIT ticks as a fallback. Leaves the LAPIC timer stopped and masked.
    static bool Calibrate()
    {
        Wr(0x3E0, 3);                          // divide by 16
        Wr(0x320, 0x10000 | VecTimer);         // masked, one-shot
        ulong perMs = 0;

        uint port = Acpi.PmTimerPort;
        if (port != 0 && port < 0x10000)
        {
            ushort pp = (ushort)port;
            uint t0 = Cpu.In32(pp) & 0xFFFFFF;
            ulong s = Cpu.Rdtsc();
            Wr(0x380, 0xFFFFFFFF);
            bool ok = true;
            while ((((Cpu.In32(pp) & 0xFFFFFF) - t0) & 0xFFFFFF) < 71590)    // 20 ms at 3.579545 MHz
                if (Cpu.Rdtsc() - s > 4000000000UL) { ok = false; break; }
            ulong e = Cpu.Rdtsc();
            uint cur = Rd(0x390);
            Wr(0x380, 0);
            if (ok) { perMs = (0xFFFFFFFFUL - cur) / 20; TscKhz = (e - s) / 20; }
        }

        if (perMs == 0 && !Cpu.TimerDead)      // fallback: count PIT interrupts (needs interrupts on)
        {
            ulong g = Cpu.Rdtsc();
            ulong a = Cpu.Ticks;
            while (Cpu.Ticks == a)
                if (Cpu.Rdtsc() - g > 4000000000UL) return false;

            ulong t = Cpu.Ticks;
            ulong s = Cpu.Rdtsc();
            Wr(0x380, 0xFFFFFFFF);
            while (Cpu.Ticks - t < 2)
                if (Cpu.Rdtsc() - s > 4000000000UL) { Wr(0x380, 0); return false; }
            ulong e = Cpu.Rdtsc();
            uint cur = Rd(0x390);
            Wr(0x380, 0);
            perMs = (0xFFFFFFFFUL - cur) / 20;
            TscKhz = (e - s) / 20;
        }

        TimerPerMs = perMs;
        return perMs > 100;
    }

    // ------------------------------------------------------------ init

    // Call after Paging.Init (LAPIC/IOAPIC pages are mapped uncached there), interrupts on.
    public static bool Init()
    {
        if (!Acpi.Ready || Acpi.Madt == null || Acpi.IoApicCount == 0) return false;

        // Normalise to xAPIC mode. Leaving x2APIC requires passing through "disabled".
        ulong b = Cpu.Rdmsr(0x1B);
        if ((b & 0x400) != 0) { Cpu.Wrmsr(0x1B, b & ~0xC00UL); b &= ~0x400UL; }
        Cpu.Wrmsr(0x1B, b | 0x800);

        Base = b & 0x000FFFFFFFFFF000UL;
        lapic = (byte*)Base;

        Wr(0x80, 0);                           // TPR: accept everything
        Wr(0xF0, 0x100 | VecSpurious);         // software enable + spurious vector
        Id = Rd(0x20) >> 24;
        Cpu.Bsp->ApicId = Id;

        if (!Calibrate()) return false;        // nothing irreversible done yet

        // ---- commit ----
        Cpu.Cli();

        for (uint i = 0; i < Acpi.IoApicCount; i++)        // mask every pin
        {
            byte* io = (byte*)Acpi.IoApicAddr(i);
            uint max = (IoRd(io, 1) >> 16) & 0xFF;
            for (uint pin = 0; pin <= max; pin++)
            {
                IoWr(io, 0x11 + pin * 2, 0);
                IoWr(io, 0x10 + pin * 2, 0x10000 | VecSpurious);
            }
        }
        bool kb = Route(1, VecKbd);

        Cpu.Out(0xA1, 0xFF); Cpu.Out(0x21, 0xFF);          // 8259 off
        Wr(0x350, 0x10000);                                // LINT0 (ExtINT) masked
        Wr(0x360, 0x10000);                                // LINT1 (NMI) masked: NMIs are ignored

        Wr(0x3E0, 3);
        Wr(0x320, 0x20000 | VecTimer);                     // periodic
        Wr(0x380, (uint)(TimerPerMs * 10));                // 10 ms = 100 Hz

        Active = true;
        if (kb) { Keyboard.Poll(); Keyboard.SetIrq(true); KbdIrq = true; }

        Cpu.Sti();
        return true;
    }
}