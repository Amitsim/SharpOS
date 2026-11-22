// Clock.cs - time from the TSC, so it keeps running when no timer interrupt does (tickless).
//
// Cpu.Ticks (10 ms units) is a property: EarlyTicks (counted by the PIT / periodic LAPIC) until Clock.Init(),
// the TSC afterwards. Init() continues from the tick count reached so far, so Ticks never jumps.
// Assumes the TSCs of all CPUs are in step (true on any current laptop: INIT does not reset the TSC).

static unsafe class Clock
{
    public static bool Ready;
    public static ulong Tsc0;                      // TSC value at tick 0

    // TSC cycles per millisecond (the LAPIC calibration measured it). Never 0.
    public static ulong Khz => Apic.TscKhz != 0 ? Apic.TscKhz : 2000000UL;

    // BSP, once, after Apic.Init.
    public static void Init()
    {
        Tsc0 = Cpu.Rdtsc() - Cpu.EarlyTicks * 10 * Khz;
        Ready = true;
    }

    public static ulong Ms()
    {
        ulong t = Cpu.Rdtsc();
        return t > Tsc0 ? (t - Tsc0) / Khz : 0;    // an AP a few cycles behind the BSP must not underflow
    }

    public static ulong Ticks() => Ms() / 10;

    // Busy-loops ~100 ms on the CURRENT cpu and prints its effective frequency: APERF counts at the real clock,
    // MPERF at the TSC rate, both only while the core is running. Ratio > 1 = the core is boosting.
    // Hook it to a shell command (e.g. `freq`). Run it a few times: a migration to another core skews one sample.
    public static void MeasureFreq()
    {
        uint* r = stackalloc uint[4];
        Cpu.Cpuid(6, r);
        if ((r[2] & 1) == 0) { Efi.Print("  no APERF/MPERF on this cpu (or hidden by a hypervisor)\n"); return; }

        ulong a0 = Cpu.Rdmsr(0xE8), m0 = Cpu.Rdmsr(0xE7);
        ulong end = Cpu.Rdtsc() + Khz * 100;
        while (Cpu.Rdtsc() < end) { }
        ulong da = Cpu.Rdmsr(0xE8) - a0, dm = Cpu.Rdmsr(0xE7) - m0;
        if (dm == 0) { Efi.Print("  MPERF did not move\n"); return; }

        ulong effKhz = Khz * da / dm;
        Efi.Print("  cpu "); Efi.PrintDec(Cpu.This()->Id);
        Efi.Print(": effective "); Efi.PrintDec((uint)(effKhz / 1000));
        Efi.Print(" MHz (tsc "); Efi.PrintDec((uint)(Khz / 1000)); Efi.Print(" MHz)\n");
    }
}