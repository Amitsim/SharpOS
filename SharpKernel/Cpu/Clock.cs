// Timekeeping backed by the invariant TSC so time advances even when tickless CPUs are idle.

using SharpKernel.Console;

namespace SharpKernel.Cpu;

/// <summary>Monotonic kernel timekeeping backed by the invariant TSC.</summary>
internal static unsafe class Clock
{
    private const ulong DefaultTscFrequencyKilohertz = 2_000_000UL;

    public static bool IsReady { get; private set; }
    public static ulong TscOrigin { get; private set; }

    public static ulong TscFrequencyKilohertz =>
        LocalApic.TscFrequencyKilohertz != 0 ? LocalApic.TscFrequencyKilohertz : DefaultTscFrequencyKilohertz;

    /// <summary>Anchors the TSC clock origin to preserve continuity with early PIT/LAPIC ticks.</summary>
    public static void Initialize()
    {
        TscOrigin = Processor.ReadTsc() - Processor.EarlyTicks * 10 * TscFrequencyKilohertz;
        IsReady = true;
    }

    /// <summary>Returns elapsed kernel uptime in milliseconds.</summary>
    public static ulong GetMilliseconds()
    {
        ulong now = Processor.ReadTsc();
        return now > TscOrigin ? (now - TscOrigin) / TscFrequencyKilohertz : 0;
    }

    /// <summary>Returns elapsed kernel uptime in 10 ms ticks.</summary>
    public static ulong GetTicks() => GetMilliseconds() / 10;

    /// <summary>Measures and prints the current CPU effective frequency using APERF/MPERF MSRs if supported.</summary>
    public static void MeasureEffectiveFrequency()
    {
        uint* regs = stackalloc uint[4];
        Processor.Cpuid(6, regs);
        if ((regs[2] & 1) == 0)
        {
            KernelConsole.Write("  no APERF/MPERF on this cpu (or hidden by a hypervisor)\n");
            return;
        }

        ulong aperfStart = Processor.ReadMsr(Msr.Aperf);
        ulong mperfStart = Processor.ReadMsr(Msr.Mperf);
        ulong deadline = Processor.ReadTsc() + TscFrequencyKilohertz * 100;
        while (Processor.ReadTsc() < deadline)
        {
        }

        ulong deltaAperf = Processor.ReadMsr(Msr.Aperf) - aperfStart;
        ulong deltaMperf = Processor.ReadMsr(Msr.Mperf) - mperfStart;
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

/// <summary>Lightweight polling deadline measured against the CPU timestamp counter.</summary>
internal readonly struct TscDeadline
{
    private readonly ulong _deadlineTsc;

    private TscDeadline(ulong deadlineTsc) => _deadlineTsc = deadlineTsc;

    /// <summary>Creates a deadline that expires after <paramref name="milliseconds"/> ms.</summary>
    public static TscDeadline AfterMilliseconds(ulong milliseconds) =>
        new(Processor.ReadTsc() + milliseconds * Clock.TscFrequencyKilohertz);

    /// <summary>Creates a deadline that expires after <paramref name="microseconds"/> us.</summary>
    public static TscDeadline AfterMicroseconds(ulong microseconds) =>
        new(Processor.ReadTsc() + (microseconds * Clock.TscFrequencyKilohertz) / 1000);

    public bool IsExpired => Processor.ReadTsc() >= _deadlineTsc;
}
