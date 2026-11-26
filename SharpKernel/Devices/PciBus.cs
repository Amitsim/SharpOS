// PCI configuration space access via ECAM (MCFG) with legacy 0xCF8/0xCFC fallback.

using SharpKernel.Boot;
using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Memory;
using SharpKernel.Text;

namespace SharpKernel.Devices;

/// <summary>Standard Type 0/1 PCI configuration space dword register offsets.</summary>
public enum PciConfigurationRegister : uint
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
public readonly struct PciAddress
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
public ref struct PciFunctionEnumerator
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
public static unsafe class PciBus
{
    private const uint XhciClassCode = 0x0C0330;

    private static uint s_printedLines;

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
        Walk(usbOnly: false, print: false, pause: false);
        return FunctionCount;
    }

    /// <summary>Prints all discovered PCI functions to the kernel console.</summary>
    public static void Dump()
    {
        KernelConsole.Write("  config access: ");
        KernelConsole.Write(UsesEcam ? "ECAM (MCFG)\n" : "legacy 0xCF8/0xCFC\n");
        Walk(usbOnly: false, print: true, pause: !BootHandoff.HasBootServicesExited);
        KernelConsole.Write("  ");
        KernelConsole.WriteDecimal(FunctionCount);
        KernelConsole.Write(" functions, ");
        KernelConsole.WriteDecimal(UsbControllerCount);
        KernelConsole.Write(" USB controllers (");
        KernelConsole.WriteDecimal(XhciControllerCount);
        KernelConsole.Write(" xHCI)\n");
    }

    /// <summary>Prints detailed BAR and capability information for discovered USB host controllers.</summary>
    public static void DumpUsb()
    {
        Walk(usbOnly: true, print: true, pause: !BootHandoff.HasBootServicesExited);
        if (UsbControllerCount == 0)
        {
            KernelConsole.Write("  no USB controllers found\n");
        }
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

    internal static void WriteHexDigits(uint value, int digits)
    {
        char* buffer = stackalloc char[10];
        Ascii.FormatHexDigits(value, buffer, digits);
        KernelConsole.WriteRaw(buffer);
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

    private static void Walk(bool usbOnly, bool print, bool pause)
    {
        FunctionCount = 0;
        UsbControllerCount = 0;
        XhciControllerCount = 0;
        s_printedLines = 0;
        HasXhciController = false;

        foreach (PciAddress fn in EnumerateFunctions())
        {
            uint id = fn.ReadConfiguration32(PciConfigurationRegister.VendorDeviceId);
            uint cc = fn.ReadConfiguration32(PciConfigurationRegister.ClassRevision);
            uint cls = cc >> 24;
            uint sub = (cc >> 16) & 0xFF;
            uint pif = (cc >> 8) & 0xFF;
            bool isUsb = cls == 0x0C && sub == 0x03;

            FunctionCount++;
            if (isUsb)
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

            if (!print || (usbOnly && !isUsb))
            {
                continue;
            }

            PrintFunctionLine(fn, id, cc, cls, sub, pif, pause);
            if (usbOnly)
            {
                PrintUsbDetails(fn, pif);
                AdvanceLine(pause);
                AdvanceLine(pause);
                AdvanceLine(pause);
            }
        }
    }

    private static void PrintFunctionLine(PciAddress fn, uint id, uint cc, uint cls, uint sub, uint pif, bool pause)
    {
        KernelConsole.Write("  ");
        WriteHexDigits(fn.Bus, 2); KernelConsole.Write(":");
        WriteHexDigits(fn.Device, 2); KernelConsole.Write(".");
        WriteHexDigits(fn.Function, 1); KernelConsole.Write(" ");
        WriteHexDigits(id & 0xFFFF, 4); KernelConsole.Write(":");
        WriteHexDigits(id >> 16, 4); KernelConsole.Write(" ");
        WriteHexDigits(cc >> 24, 2);
        WriteHexDigits((cc >> 16) & 0xFF, 2); KernelConsole.Write(".");
        WriteHexDigits((cc >> 8) & 0xFF, 2); KernelConsole.Write(" ");

        string vendor = GetVendorName(id & 0xFFFF);
        KernelConsole.Write(vendor);
        for (int pad = vendor.Length; pad < 13; pad++)
        {
            KernelConsole.Write(" ");
        }

        KernelConsole.Write(GetClassName(cls, sub, pif));
        KernelConsole.Write("\n");
        AdvanceLine(pause);
    }

    private static void PrintUsbDetails(PciAddress fn, uint progIf)
    {
        uint cmd = fn.ReadConfiguration32(PciConfigurationRegister.CommandStatus);
        uint bar0 = fn.ReadConfiguration32(PciConfigurationRegister.Bar0);

        KernelConsole.Write("    bar0 : ");
        ulong bar = 0;
        bool isMemory = (bar0 & 1) == 0;
        if (!isMemory)
        {
            KernelConsole.Write("I/O ");
            KernelConsole.WriteHex(bar0 & 0xFFFFFFFCUL);
        }
        else
        {
            uint type = (bar0 >> 1) & 3;
            bar = bar0 & 0xFFFFFFF0UL;
            if (type == 2)
            {
                bar |= (ulong)fn.ReadConfiguration32(0x14) << 32;
            }
            KernelConsole.WriteHex(bar);
            KernelConsole.Write(type == 2 ? "  (64-bit mem)" : "  (32-bit mem)");
        }
        KernelConsole.Write("\n");

        if (isMemory && progIf == 0x30)
        {
            PageResult rc = BootHandoff.HasBootServicesExited
                ? PageTables.MapMmio(new PhysicalAddress(bar), 0x10000)
                : PageResult.NotReady;

            if (rc == PageResult.Ok)
            {
                byte* regs = (byte*)bar;
                uint cap0 = Mmio.ReadUInt32(regs, 0);
                uint hcs1 = Mmio.ReadUInt32(regs, 4);
                KernelConsole.Write("    regs : caplen "); KernelConsole.WriteDecimal(cap0 & 0xFF);
                KernelConsole.Write("  hciversion "); KernelConsole.WriteHex(cap0 >> 16);
                KernelConsole.Write("  slots "); KernelConsole.WriteDecimal(hcs1 & 0xFF);
                KernelConsole.Write("  ports "); KernelConsole.WriteDecimal(hcs1 >> 24);
                KernelConsole.Write("\n");
            }
            else
            {
                KernelConsole.Write("    regs : map failed rc=");
                KernelConsole.WriteDecimal((uint)rc);
                KernelConsole.Write("\n");
            }
        }

        uint interruptLine = fn.ReadConfiguration32(PciConfigurationRegister.InterruptLine);
        KernelConsole.Write("    cmd  : "); WriteHexDigits(cmd & 0xFFFF, 4);
        KernelConsole.Write((cmd & 2) != 0 ? " mem-decode" : " NO-mem-decode");
        KernelConsole.Write((cmd & 4) != 0 ? " bus-master" : " NO-bus-master");
        KernelConsole.Write("   irq line "); KernelConsole.WriteDecimal(interruptLine & 0xFF);
        KernelConsole.Write(" pin "); KernelConsole.WriteDecimal((interruptLine >> 8) & 0xFF);
        KernelConsole.Write("\n");

        KernelConsole.Write("    caps :");
        if (((cmd >> 16) & 0x10) != 0)
        {
            uint pointer = fn.ReadConfiguration32(PciConfigurationRegister.CapabilitiesPointer) & 0xFC;
            for (int guard = 0; guard < 48 && pointer >= 0x40; guard++)
            {
                uint header = fn.ReadConfiguration32(pointer);
                KernelConsole.Write(" ");
                PrintCapabilityName(header & 0xFF);
                pointer = (header >> 8) & 0xFC;
            }
        }
        KernelConsole.Write("\n");
    }

    private static void AdvanceLine(bool pause)
    {
        s_printedLines++;
        if (pause && s_printedLines % 22 == 0)
        {
            KernelConsole.Write("  -- press a key --");
            KernelConsole.ReadKeyBlocking();
            KernelConsole.Write("\r                  \r");
        }
    }

    private static void PrintCapabilityName(uint capId)
    {
        switch (capId)
        {
            case 0x01: KernelConsole.Write("PM"); break;
            case 0x05: KernelConsole.Write("MSI"); break;
            case 0x10: KernelConsole.Write("PCIe"); break;
            case 0x11: KernelConsole.Write("MSI-X"); break;
            default: WriteHexDigits(capId, 2); break;
        }
    }

    private static string GetVendorName(uint vendorId) => vendorId switch
    {
        0x8086 => "Intel",
        0x1022 => "AMD",
        0x1002 => "AMD/ATI",
        0x10DE => "NVIDIA",
        0x10EC => "Realtek",
        0x14C3 => "MediaTek",
        0x168C => "Atheros",
        0x17CB => "Qualcomm",
        0x14E4 => "Broadcom",
        0x1B36 or 0x1AF4 => "Red Hat/QEMU",
        0x1234 => "QEMU",
        0x144D => "Samsung",
        0x15B7 => "SanDisk",
        0x1987 => "Phison",
        0x1C5C => "SK hynix",
        0x1E0F => "KIOXIA",
        0x2646 => "Kingston",
        0x1217 => "O2 Micro",
        _ => "",
    };

    private static string GetUsbControllerName(uint progIf) => progIf switch
    {
        0x00 => "USB UHCI",
        0x10 => "USB OHCI",
        0x20 => "USB EHCI",
        0x30 => "USB xHCI",
        0xFE => "USB device port",
        _ => "USB",
    };

    private static string GetClassName(uint cls, uint sub, uint progIf) => ((cls << 8) | sub) switch
    {
        0x0100 => "SCSI storage",
        0x0101 => "IDE controller",
        0x0106 => "SATA controller",
        0x0108 => "NVMe controller",
        0x0200 => "Ethernet",
        0x0280 => "network (other)",
        0x0300 => "VGA display",
        0x0302 => "3D display",
        0x0403 => "HD audio",
        0x0600 => "host bridge",
        0x0601 => "ISA/LPC bridge",
        0x0604 => "PCI-PCI bridge",
        0x0805 => "SD host",
        0x0C03 => GetUsbControllerName(progIf),
        0x0C05 => "SMBus",
        _ => cls switch
        {
            0x01 => "storage",
            0x02 => "network",
            0x03 => "display",
            0x04 => "multimedia",
            0x05 => "memory controller",
            0x06 => "bridge",
            0x07 => "communication",
            0x08 => "system peripheral",
            0x09 => "input device",
            0x0B => "processor",
            0x0C => "serial bus",
            0x0D => "wireless",
            0x10 => "encryption",
            0x11 => "signal processing",
            _ => "device",
        },
    };
}
