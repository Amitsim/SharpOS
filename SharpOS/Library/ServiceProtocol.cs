using System.Runtime.InteropServices;

namespace SharpOS;

public enum ProcessMessageType : uint
{
    StreamData = 0x20,
    GrantCapability = 0x30,
    BootstrapComplete = 0x31,
}

public enum ServiceKind : uint
{
    None = 0,
    FileSystem = 1,
    Network = 2,
    Socket = 3,
}

public enum ControlOperation : uint
{
    Connect = 1,
    AcquireInput = 2,
    ExecuteAdmin = 3,
    ListService = 4,
}

public static class CapabilityRole
{
    public const string Control = "control";
    public const string RootDirectory = "root";
    public const string FileSystem = "filesystem";
}

[StructLayout(LayoutKind.Sequential, Size = 48)]
public unsafe struct ControlRequest
{
    public uint Tag;
    public uint Arg0;
    public ulong Arg1;
    public fixed byte Text[32];
}

[StructLayout(LayoutKind.Sequential, Size = 24)]
public struct ControlReply
{
    public uint Tag;
    public int Status;
    public ulong Arg0;
    public ulong Arg1;
}
