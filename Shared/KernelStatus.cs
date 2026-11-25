namespace SharpKernel.Abi;

/// <summary>
/// Status codes returned by ring operations and kernel subsystems.
/// </summary>
public enum KernelStatus : int
{
    Ok = 0,
    Invalid = -1,
    Fault = -2,
    TooBig = -3,
    BadObject = -4,
    OutOfMemory = -5,
    OutOfRange = -6,
    Busy = -7,
    NoVolume = -8,
    IOError = -9,
    NotFound = -10,
    WrongType = -11,
    NoCapability = -12,
    Closed = -13,
    QuotaExceeded = -14,
    Full = -15,
    AlreadyExists = -16,
    NoSpace = -17,
    ReadOnly = -18,
    NotEmpty = -19,

    // User-space driver status codes
    Timeout = -100,
    DeviceError = -101,
    Unsupported = -102,
}

public static class KernelStatusExtensions
{
    public static string GetDescription(this KernelStatus status) => status switch
    {
        KernelStatus.Ok => "ok",
        KernelStatus.Invalid => "bad op or flags",
        KernelStatus.Fault => "bad user pointer",
        KernelStatus.TooBig => "too long",
        KernelStatus.BadObject => "bad handle slot",
        KernelStatus.OutOfMemory => "out of memory",
        KernelStatus.OutOfRange => "out of range",
        KernelStatus.Busy => "no free slot (or already mapped)",
        KernelStatus.NoVolume => "no volume mounted",
        KernelStatus.IOError => "I/O failed",
        KernelStatus.NotFound => "no such file, directory, or device",
        KernelStatus.WrongType => "wrong object type",
        KernelStatus.NoCapability => "no capability for this operation",
        KernelStatus.Closed => "peer closed the channel or binding",
        KernelStatus.QuotaExceeded => "over the process memory quota",
        KernelStatus.Full => "queue or table full",
        KernelStatus.AlreadyExists => "already exists",
        KernelStatus.NoSpace => "no space left on the volume",
        KernelStatus.ReadOnly => "volume is read-only",
        KernelStatus.NotEmpty => "directory not empty",
        _ => "error",
    };
}
