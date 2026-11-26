namespace SharpKernel.Cpu;

/// <summary>
/// Architectural Model-Specific Register (MSR) addresses for x86-64.
/// </summary>
internal static class Msr
{
    public const uint ApicBase      = 0x1B;
    public const uint Mperf         = 0xE7;
    public const uint Aperf         = 0xE8;
    public const uint Pat           = 0x277;
    public const uint TscDeadline   = 0x6E0;
    public const uint Efer          = 0xC0000080;
    public const uint Star          = 0xC0000081;
    public const uint Lstar         = 0xC0000082;
    public const uint Sfmask        = 0xC0000084;
    public const uint FsBase        = 0xC0000100;
    public const uint GsBase        = 0xC0000101;
    public const uint KernelGsBase  = 0xC0000102;
}