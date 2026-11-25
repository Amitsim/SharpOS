namespace SharpKernel.Abi;

/// <summary>
/// Status codes returned by ring operations and kernel subsystems.
/// </summary>
public enum KernelResult : int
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
    IoError = -9,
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

public static class KernelResultExtensions
{
    public static string GetDescription(this KernelResult status) => status switch
    {
        KernelResult.Ok => "ok",
        KernelResult.Invalid => "bad op or flags",
        KernelResult.Fault => "bad user pointer",
        KernelResult.TooBig => "too long",
        KernelResult.BadObject => "bad handle slot",
        KernelResult.OutOfMemory => "out of memory",
        KernelResult.OutOfRange => "out of range",
        KernelResult.Busy => "no free slot (or already mapped)",
        KernelResult.NoVolume => "no volume mounted",
        KernelResult.IoError => "I/O failed",
        KernelResult.NotFound => "no such file, directory, or device",
        KernelResult.WrongType => "wrong object type",
        KernelResult.NoCapability => "no capability for this operation",
        KernelResult.Closed => "peer closed the channel or binding",
        KernelResult.QuotaExceeded => "over the process memory quota",
        KernelResult.Full => "queue or table full",
        KernelResult.AlreadyExists => "already exists",
        KernelResult.NoSpace => "no space left on the volume",
        KernelResult.ReadOnly => "volume is read-only",
        KernelResult.NotEmpty => "directory not empty",
        _ => "error",
    };
}
