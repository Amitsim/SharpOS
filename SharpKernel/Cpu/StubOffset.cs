namespace SharpKernel.Cpu;

/// <summary>
/// Hard-coded machine code offsets within the bootstrap executable stub page.
/// Layout:
///   0x000..0x0FF : CPU instruction wrappers and low-level helpers
///   0x100..0x3FF : 52 static ISR stubs (16 bytes each)
///   0x440..0x4FF : Per-CPU GS helpers, atomic operations, and string routines
///   0x500..0x67F : Common ISR save/restore/dispatch path
///   0x680..0x8FF : Syscall entry/exit stub
///   0x900..0xCFF : 64 dynamic MSI-X ISR stubs (16 bytes each)
/// </summary>
internal static class StubOffset
{
    // Instruction wrappers & helpers (0x000..0x0FF)
    public const int Lgdt            = 0x000;
    public const int SaveFlags       = 0x020;
    public const int RestoreFlags    = 0x028;
    public const int Xchg            = 0x030;
    public const int SoftYield       = 0x038;
    public const int Lidt            = 0x040;
    public const int Invlpg          = 0x048;
    public const int Cli             = 0x050;
    public const int Sti             = 0x054;
    public const int Hlt             = 0x058;
    public const int Int3            = 0x05C;
    public const int OutByte         = 0x060;
    public const int InByte          = 0x070;
    public const int ReadCr2         = 0x080;
    public const int ReadCr3         = 0x088;
    public const int WriteCr3        = 0x090;
    public const int Pause           = 0x098;
    public const int Rdtsc           = 0x0A0;
    public const int Rdmsr           = 0x0B0;
    public const int Wrmsr           = 0x0C0;
    public const int InUInt32        = 0x0D0;
    public const int OutUInt32       = 0x0E0;
    public const int CallOnStack     = 0x0F0;

    // Static ISR stubs (0x100..0x3FF)
    public const int StaticIsrBase   = 0x100;

    // Per-CPU fast accessors & string/atomic ops (0x440..0x4FF)
    public const int Current         = 0x440;
    public const int CurrentThread   = 0x450;
    public const int IrqDepth        = 0x460;
    public const int ReadCr0         = 0x470;
    public const int ReadCr4         = 0x478;
    public const int Memcpy          = 0x480;
    public const int Memset          = 0x490;
    public const int Wbinvd          = 0x4A0;
    public const int Xadd64          = 0x4B0;
    public const int Xadd32          = 0x4C0;
    public const int Cpuid           = 0x4D0;
    public const int WriteCr4        = 0x4F0;

    // Common ISR dispatch (0x500..)
    public const int CommonIsr       = 0x500;
    public const int Ltr             = 0x600;

    // Syscall stub (0x680..)
    public const int SyscallEntry    = 0x680;

    // Dynamic MSI-X ISR stubs (0x900..0xCFF)
    public const int MsixIsrBase     = 0x900;
}