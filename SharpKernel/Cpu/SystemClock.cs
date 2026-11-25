// Timekeeping backed by the invariant TSC so time advances even when tickless CPUs are idle.

using SharpKernel.Console;

namespace SharpKernel.Cpu;

public static unsafe class SystemClock
{
    private const ulong DefaultTscFrequencyKilohertz = 2_000_000UL;

    public static bool IsReady { get; private set; }
    public static ulong TscOrigin { get; private set; }

    public static ulong TscFrequencyKilohertz =>
        LocalApic.TscFrequencyKilohertz != 0 ? LocalApic.TscFrequencyKilohertz : DefaultTscFrequencyKilohertz;

    public static void Initialize()
    {
        TscOrigin = Processor.Rdtsc() - Processor.EarlyTicks * 10 * TscFrequencyKilohertz;
        IsReady = true;
    }

    public static ulong GetMilliseconds()
    {
        ulong now = Processor.Rdtsc();
        return now > TscOrigin ? (now - TscOrigin) / TscFrequencyKilohertz : 0;
    }

    public static ulong GetTicks() => GetMilliseconds() / 10;

    public static void MeasureEffectiveFrequency()
    {
        uint* regs = stackalloc uint[4];
        Processor.Cpuid(6, regs);
        if ((regs[2] & 1) == 0)
        {
            KernelConsole.Write("  no APERF/MPERF on this cpu (or hidden by a hypervisor)\n");
            return;
        }

        ulong aperfStart = Processor.Rdmsr(0xE8);
        ulong mperfStart = Processor.Rdmsr(0xE7);
        ulong deadline = Processor.Rdtsc() + TscFrequencyKilohertz * 100;
        while (Processor.Rdtsc() < deadline)
        {
        }

        ulong deltaAperf = Processor.Rdmsr(0xE8) - aperfStart;
        ulong deltaMperf = Processor.Rdmsr(0xE7) - mperfStart;
        if (deltaMperf == 0)
        {
            KernelConsole.Write("  MPERF did not move\n");
            return;
        }

        ulong effectiveKhz = TscFrequencyKilohertz * deltaAperf / deltaMperf;
        KernelConsole.Write("  cpu ");
        KernelConsole.WriteDecimal(Processor.Current->Id);
        KernelConsole.Write(": effective ");
        KernelConsole.WriteDecimal((uint)(effectiveKhz / 1000));
        KernelConsole.Write(" MHz (tsc ");
        KernelConsole.WriteDecimal((uint)(TscFrequencyKilohertz / 1000));
        KernelConsole.Write(" MHz)\n");
    }
}

public readonly struct TscDeadline
{
    private readonly ulong _deadlineTsc;

    private TscDeadline(ulong deadlineTsc) => _deadlineTsc = deadlineTsc;

    public static TscDeadline AfterMilliseconds(ulong milliseconds) =>
        new(Processor.Rdtsc() + milliseconds * SystemClock.TscFrequencyKilohertz);

    public static TscDeadline AfterMicroseconds(ulong microseconds) =>
        new(Processor.Rdtsc() + (microseconds * SystemClock.TscFrequencyKilohertz) / 1000);

    public bool IsExpired => Processor.Rdtsc() >= _deadlineTsc;
}
