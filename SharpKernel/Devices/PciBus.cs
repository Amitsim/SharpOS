// PCI configuration space access via ECAM (MCFG) with legacy 0xCF8/0xCFC fallback.

using SharpKernel.Cpu;
using SharpKernel.Memory;

namespace SharpKernel.Devices;

/// <summary>Standard Type 0/1 PCI configuration space dword register offsets.</summary>
internal enum PciConfigurationRegister : uint
{
    VendorDeviceId = 0x00,
    CommandStatus = 0x04,
    ClassRevision = 0x08,
    HeaderType = 0x0C,
    Bar0 = 0x10,
    CapabilitiesPointer = 0x34,
    InterruptLine = 0x3C,
}

/// <summary>
/// Strongly-typed PCI Bus/Device/Function address with configuration space and BAR/capability helpers.
/// </summary>
internal readonly struct PciAddress
{
    public readonly byte Bus;
    public readonly byte Device;
    public readonly byte Function;

    public PciAddress(uint bus, uint device, uint function)
    {
        Bus = (byte)bus;
        Device = (byte)device;
        Function = (byte)function;
    }

    public uint Packed => ((uint)Bus << 16) | ((uint)Device << 8) | Function;

    /// <summary>Reads a 32-bit PCI configuration register.</summary>
    public uint ReadConfiguration32(PciConfigurationRegister register) =>
        PciBus.Read32(Bus, Device, Function, (uint)register);

    /// <summary>Reads a 32-bit PCI configuration dword at byte <paramref name="offset"/>.</summary>
    public uint ReadConfiguration32(uint offset) =>
        PciBus.Read32(Bus, Device, Function, offset);

    /// <summary>Writes a 32-bit PCI configuration register.</summary>
    public void WriteConfiguration32(PciConfigurationRegister register, uint value) =>
        PciBus.Write32(Bus, Device, Function, (uint)register, value);

    /// <summary>Writes a 32-bit PCI configuration dword at byte <paramref name="offset"/>.</summary>
    public void WriteConfiguration32(uint offset, uint value) =>
        PciBus.Write32(Bus, Device, Function, offset, value);

    /// <summary>
    /// Probes a memory BAR's physical base address and size. Caller must ensure decode is disabled first.
    /// </summary>
    public bool TryProbeMemoryBar(uint barIndex, out PhysicalAddress physicalAddress, out ulong size, out bool is64Bit)
    {
        physicalAddress = PhysicalAddress.Zero;
        size = 0;
        is64Bit = false;

        uint offset = (uint)PciConfigurationRegister.Bar0 + barIndex * 4;
        uint originalLow = ReadConfiguration32(offset);
        if ((originalLow & 1) != 0)
        {
            return false; // I/O BAR not supported
        }

        is64Bit = ((originalLow >> 1) & 3) == 2;
        if (is64Bit && barIndex == 5)
        {
            return false;
        }

        uint originalHigh = is64Bit ? ReadConfiguration32(offset + 4) : 0u;

        WriteConfiguration32(offset, 0xFFFFFFFFu);
        uint maskLow = ReadConfiguration32(offset);
        uint maskHigh = 0xFFFFFFFFu;
        if (is64Bit)
        {
            WriteConfiguration32(offset + 4, 0xFFFFFFFFu);
            maskHigh = ReadConfiguration32(offset + 4);
        }

        WriteConfiguration32(offset, originalLow);
        if (is64Bit)
        {
            WriteConfiguration32(offset + 4, originalHigh);
        }

        if ((maskLow & 0xFFFFFFF0u) == 0 && (!is64Bit || maskHigh == 0))
        {
            return false;
        }

        ulong mask = ((ulong)maskHigh << 32) | (maskLow & 0xFFFFFFF0u);
        size = ~mask + 1;
        physicalAddress = new PhysicalAddress((originalLow & 0xFFFFFFF0u) | (is64Bit ? (ulong)originalHigh << 32 : 0UL));
        return true;
    }

    /// <summary>
    /// Walks the PCI capability list and returns the config-space offset of <paramref name="capabilityId"/>.
    /// </summary>
    public bool TryFindCapability(byte capabilityId, out uint offset)
    {
        offset = 0;
        if (((ReadConfiguration32(PciConfigurationRegister.CommandStatus) >> 16) & 0x10) == 0)
        {
            return false;
        }

        uint pointer = ReadConfiguration32(PciConfigurationRegister.CapabilitiesPointer) & 0xFC;
        for (int guard = 0; guard < 48 && pointer >= 0x40; guard++)
        {
            uint header = ReadConfiguration32(pointer);
            if ((header & 0xFF) == capabilityId)
            {
                offset = pointer;
                return true;
            }
            pointer = (header >> 8) & 0xFC;
        }

        return false;
    }

    /// <summary>Returns whether this address refers to the same bus, device, and function as <paramref name="other"/>.</summary>
    public bool Equals(PciAddress other) =>
        Bus == other.Bus && Device == other.Device && Function == other.Function;

}

/// <summary>
/// Allocation-free enumerator over all present PCI functions on buses 0..255.
/// </summary>
internal ref struct PciFunctionEnumerator
{
    private uint _bus;
    private uint _dev;
    private uint _fn;
    private uint _funcCount;

    public PciAddress Current { get; private set; }

    /// <summary>Returns this enumerator instance for <c>foreach</c> iteration.</summary>
    public PciFunctionEnumerator GetEnumerator() => this;

    /// <summary>Advances to the next present PCI function.</summary>
    public bool MoveNext()
    {
        while (_bus < 256)
        {
            while (_dev < 32)
            {
                if (_funcCount == 0)
                {
                    if ((PciBus.Read32(_bus, _dev, 0, 0) & 0xFFFF) == 0xFFFF)
                    {
                        _dev++;
                        continue;
                    }

                    uint headerType = (PciBus.Read32(_bus, _dev, 0, 0x0C) >> 16) & 0xFF;
                    _funcCount = (headerType & 0x80) != 0 ? 8u : 1u;
                    _fn = 0;
                }

                while (_fn < _funcCount)
                {
                    uint fn = _fn++;
                    if ((PciBus.Read32(_bus, _dev, fn, 0) & 0xFFFF) == 0xFFFF)
                    {
                        continue;
                    }

                    Current = new PciAddress(_bus, _dev, fn);
                    return true;
                }

                _funcCount = 0;
                _dev++;
            }

            _dev = 0;
            _bus++;
        }

        return false;
    }
}

/// <summary>PCI configuration space bus enumeration and ECAM/legacy I/O access.</summary>
internal static unsafe class PciBus
{
    private const uint XhciClassCode = 0x0C0330;

    public static bool UsesEcam { get; private set; }
    public static uint FunctionCount { get; private set; }
    public static uint UsbControllerCount { get; private set; }
    public static uint XhciControllerCount { get; private set; }
    public static bool HasXhciController { get; private set; }
    public static PciAddress FirstXhciAddress { get; private set; }

    /// <summary>Detects whether ACPI MCFG ECAM configuration access is available.</summary>
    public static void Initialize()
    {
        UsesEcam = Acpi.IsReady && Acpi.Mcfg != null && Acpi.McfgCount > 0;
    }

    /// <summary>Returns an allocation-free enumerator over all present PCI functions.</summary>
    public static PciFunctionEnumerator EnumerateFunctions() => default;

    /// <summary>Reads a 32-bit dword from PCI configuration space.</summary>
    public static uint Read32(uint bus, uint device, uint function, uint offset)
    {
        if (UsesEcam)
        {
            uint* ptr = GetEcamPointer(bus, device, function, offset);
            return ptr == null ? 0xFFFFFFFFu : *ptr;
        }

        if (bus > 255)
        {
            return 0xFFFFFFFFu;
        }

        Processor.WritePortUInt32(0xCF8, 0x80000000u | (bus << 16) | (device << 11) | (function << 8) | (offset & 0xFC));
        return Processor.ReadPortUInt32(0xCFC);
    }

    /// <summary>Writes a 32-bit dword to PCI configuration space.</summary>
    public static void Write32(uint bus, uint device, uint function, uint offset, uint value)
    {
        if (UsesEcam)
        {
            uint* ptr = GetEcamPointer(bus, device, function, offset);
            if (ptr != null)
            {
                *ptr = value;
            }
            return;
        }

        Processor.WritePortUInt32(0xCF8, 0x80000000u | (bus << 16) | (device << 11) | (function << 8) | (offset & 0xFC));
        Processor.WritePortUInt32(0xCFC, value);
    }

    /// <summary>Scans all PCI buses, updates controller counts, and returns the total function count.</summary>
    public static uint Scan()
    {
        FunctionCount = 0;
        UsbControllerCount = 0;
        XhciControllerCount = 0;
        HasXhciController = false;

        foreach (PciAddress fn in EnumerateFunctions())
        {
            uint cc = fn.ReadConfiguration32(PciConfigurationRegister.ClassRevision);
            uint cls = cc >> 24;
            uint sub = (cc >> 16) & 0xFF;
            uint pif = (cc >> 8) & 0xFF;

            FunctionCount++;
            if (cls == 0x0C && sub == 0x03)
            {
                UsbControllerCount++;
                if (pif == 0x30)
                {
                    XhciControllerCount++;
                    if (!HasXhciController)
                    {
                        HasXhciController = true;
                        FirstXhciAddress = fn;
                    }
                }
            }
        }

        return FunctionCount;
    }

    /// <summary>Finds the <paramref name="index"/>-th xHCI USB 3.0 controller on the PCI bus.</summary>
    public static bool TryFindXhci(uint index, out PciAddress address)
    {
        uint seen = 0;
        foreach (PciAddress fn in EnumerateFunctions())
        {
            if ((fn.ReadConfiguration32(PciConfigurationRegister.ClassRevision) >> 8) == XhciClassCode && seen++ == index)
            {
                address = fn;
                return true;
            }
        }

        address = default;
        return false;
    }


    private static uint* GetEcamPointer(uint bus, uint device, uint function, uint offset)
    {
        for (uint i = 0; i < Acpi.McfgCount; i++)
        {
            byte* entry = Acpi.Mcfg + 44 + i * 16;
            if (*(ushort*)(entry + 8) != 0) continue; // Segment 0 only
            uint firstBus = entry[10];
            uint lastBus = entry[11];
            if (bus < firstBus || bus > lastBus) continue;

            ulong addr = *(ulong*)entry;
            addr += ((ulong)(bus - firstBus) << 20) | ((ulong)device << 15) | ((ulong)function << 12) | (ulong)(offset & 0xFFC);
            return (uint*)addr;
        }
        return null;
    }

}
