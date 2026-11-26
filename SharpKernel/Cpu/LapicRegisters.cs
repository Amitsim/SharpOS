namespace SharpKernel.Cpu;

/// <summary>
/// Local APIC MMIO register offsets (relative to LAPIC base address).
/// </summary>
internal static class LapicRegister
{
    public const uint Id                   = 0x20;
    public const uint TaskPriority         = 0x80;
    public const uint EndOfInterrupt       = 0xB0;
    public const uint SpuriousInterrupt    = 0xF0;
    public const uint IcrLow               = 0x300;
    public const uint IcrHigh              = 0x310;
    public const uint LvtTimer             = 0x320;
    public const uint LvtLint0             = 0x350;
    public const uint LvtLint1             = 0x360;
    public const uint InitialCount         = 0x380;
    public const uint CurrentCount         = 0x390;
    public const uint DivideConfiguration  = 0x3E0;
}

/// <summary>
/// Bitflags and operating modes for the Local APIC timer.
/// </summary>
internal static class LapicTimerMode
{
    public const uint OneShot     = 0x00000u;
    public const uint Masked      = 0x10000u;
    public const uint Periodic    = 0x20000u;
    public const uint TscDeadline = 0x40000u;
}