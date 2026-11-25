using System;
using System.Runtime.InteropServices;

namespace SharpKernel.Abi;

public enum DeviceState : uint
{
    Free = 0,
    Claimed = 1,
    KernelOwned = 2,
    Poisoned = 3,
}
public enum DeviceControlFlags : uint
{
    None = 0,
    MemoryDecode = 1 << 0,
    BusMaster = 1 << 1,
}

/// <summary>
/// User-space record populated by <see cref="RingOperation.GetDeviceList"/> (32 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 32)]
public unsafe struct DeviceListRecord
{
    public uint Location;
    public uint ClassCode;
    public uint PciId;
    public DeviceState State;
    public fixed uint Reserved[4];
}

/// <summary>
/// User-space record populated by <see cref="RingOperation.GetDeviceInfo"/> (128 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 128)]
public unsafe struct DeviceInfoRecord
{
    public ulong Location;
    public ulong ClassCode;
    public ulong PciId;
    public ulong Reserved;
    public fixed ulong BarPhysical[6];
    public fixed ulong BarSize[6];
}
