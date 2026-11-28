// Timekeeping backed by the invariant TSC so time advances even when tickless CPUs are idle.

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
