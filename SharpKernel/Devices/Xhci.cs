// Kernel xHCI host controller driver supporting polled USB HID boot keyboard input.

using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Memory;

namespace SharpKernel.Devices;

/// <summary>Failure codes reported by the kernel xHCI host controller driver.</summary>
public enum XhciError : uint
{
    None = 0,
    PagingNotActive = 1,
    NotXhciController = 2,
    BarIsIoPort = 3,
    BarUnassigned = 4,
    InvalidBarSize = 5,
    MapMmioFailed = 6,
    InvalidCapabilityRegisters = 7,
    InvalidCapabilityLength = 8,
    NotInitialized = 9,
    HaltTimeout = 10,
    ResetTimeout = 11,
    ControllerNotReadyTimeout = 12,
    ResetRequired = 13,
    UnsupportedPageSize = 14,
    OutOfPages = 15,
    StartTimeout = 18,
    HostControllerError = 19,
    EventTimeout = 20,
    ControllerNotRunning = 21,
    ControlTransferFailed = 22,
    EnableSlotFailed = 23,
    AddressDeviceFailed = 24,
    EvaluateContextFailed = 25,
    UnsupportedHub = 26,
    InvalidConfigurationDescriptorSize = 27,
    NotHidBootKeyboard = 28,
    ConfigureEndpointFailed = 29,
    SetConfigurationFailed = 30,
}

/// <summary>Kernel xHCI host controller driver supporting polled USB HID boot keyboards.</summary>
public static unsafe class Xhci
{
    private const uint RingTrbs = 256; // One 4 KiB page per ring; last slot is Link TRB
    private const string LowerKeyMap = "abcdefghijklmnopqrstuvwxyz1234567890\n\0\b\t -=[]\\\0;'`,./";
    private const string UpperKeyMap = "ABCDEFGHIJKLMNOPQRSTUVWXYZ!@#$%^&*()\n\0\b\t _+{}|\0:\"~<>?";

    private struct TransferRing
    {
        public ulong Base;
        public uint Index;
        public uint Cycle;
    }

    private static ulong s_scratchpadArray;
    private static uint s_cmdIndex, s_cmdCycle, s_eventIndex, s_eventCycle;
    private static TransferRing* s_ep0Ring;
    private static TransferRing* s_keyboardRing;
    private static ulong s_inputContext, s_ep0Page, s_keyboardPage, s_scratchBufferPage;
    private static byte* s_scratchBuffer;
    private static uint s_contextSize;

    public static bool IsReady { get; private set; }
    public static bool IsResetDone { get; private set; }
    public static bool IsRunning { get; private set; }
    public static bool IsKeyboardActive { get; private set; }
    public static XhciError LastError { get; private set; }

    public static PciAddress Address { get; private set; }
    public static PhysicalAddress BarAddress { get; private set; }
    public static ulong BarSize { get; private set; }
    public static byte* CapabilityRegisters { get; private set; }
    public static byte* OperationalRegisters { get; private set; }
    public static byte* RuntimeRegisters { get; private set; }
    public static byte* DoorbellRegisters { get; private set; }

    public static byte CapabilityLength { get; private set; }
    public static ushort Version { get; private set; }
    public static uint HcsParams1 { get; private set; }
    public static uint HcsParams2 { get; private set; }
    public static uint HccParams1 { get; private set; }
    public static uint DoorbellOffset { get; private set; }
    public static uint RuntimeOffset { get; private set; }
    public static uint SlotCount { get; private set; }
    public static uint InterrupterCount { get; private set; }
    public static uint PortCount { get; private set; }
    public static uint ScratchpadCount { get; private set; }
    public static bool Supports64Bit { get; private set; }
    public static bool Uses64BitContext { get; private set; }
    public static bool IsRegisterRangeValid { get; private set; }

    public static ulong Dcbaa { get; private set; }
    public static ulong CommandRing { get; private set; }
    public static ulong EventRing { get; private set; }
    public static ulong EventRingSegmentTable { get; private set; }
    public static uint LastCompletionCode { get; private set; }
    public static uint LastCompletionSlot { get; private set; }
    public static uint SkippedEventCount { get; private set; }

    public static uint DeviceSlot { get; private set; }
    public static uint KeyboardDci { get; private set; }
    public static uint FailureCode { get; private set; }
    public static uint KeyboardReportCount { get; private set; }
    public static ushort DeviceVendorId { get; private set; }
    public static ushort DeviceProductId { get; private set; }
    public static byte DeviceClass { get; private set; }

    /// <summary>Returns a human-readable message for <paramref name="error"/>.</summary>
    public static string GetErrorText(XhciError error) => error switch
    {
        XhciError.PagingNotActive => "own page tables not active",
        XhciError.NotXhciController => "not an xHCI controller",
        XhciError.BarIsIoPort => "BAR0 is an I/O BAR",
        XhciError.BarUnassigned => "BAR0 not assigned by firmware",
        XhciError.InvalidBarSize => "BAR size looks wrong",
        XhciError.MapMmioFailed => "MapMmio failed",
        XhciError.InvalidCapabilityRegisters => "capability registers read as 0 / all ones",
        XhciError.InvalidCapabilityLength => "CAPLENGTH is implausible",
        XhciError.NotInitialized => "not initialized",
        XhciError.HaltTimeout => "controller never halted",
        XhciError.ResetTimeout => "HCRST never cleared",
        XhciError.ControllerNotReadyTimeout => "CNR never cleared",
        XhciError.ResetRequired => "reset the controller first",
        XhciError.UnsupportedPageSize => "page size is not 4 KiB",
        XhciError.OutOfPages => "out of pages",
        XhciError.StartTimeout => "controller never left halt",
        XhciError.HostControllerError => "host controller error (HCE)",
        XhciError.EventTimeout => "no event within 1 s",
        XhciError.ControllerNotRunning => "controller not running",
        XhciError.ControlTransferFailed => "control transfer failed",
        XhciError.EnableSlotFailed => "Enable Slot failed",
        XhciError.AddressDeviceFailed => "Address Device failed",
        XhciError.EvaluateContextFailed => "Evaluate Context failed",
        XhciError.UnsupportedHub => "hub (not supported yet)",
        XhciError.InvalidConfigurationDescriptorSize => "odd configuration descriptor size",
        XhciError.NotHidBootKeyboard => "not a HID boot keyboard",
        XhciError.ConfigureEndpointFailed => "Configure Endpoint failed",
        XhciError.SetConfigurationFailed => "SET_CONFIGURATION failed",
        _ => "unknown error",
    };

    private static bool WaitOperational(uint offset, uint mask, uint expected, uint timeoutMs)
    {
        TscDeadline deadline = TscDeadline.AfterMilliseconds(timeoutMs);
        while ((Mmio.ReadUInt32(OperationalRegisters, offset) & mask) != expected)
        {
            if (deadline.IsExpired)
            {
                return false;
            }
        }
        return true;
    }

    private static void DelayMilliseconds(uint ms)
    {
        TscDeadline deadline = TscDeadline.AfterMilliseconds(ms);
        while (!deadline.IsExpired)
        {
        }
    }

    private static bool Fail(XhciError error)
    {
        LastError = error;
        return false;
    }

    // ------------------------------------------------------------ Init / Reset / Start

    /// <summary>Maps BAR0 MMIO registers and reads xHCI capability parameters for <paramref name="address"/>.</summary>
    public static bool Initialize(PciAddress address)
    {
        IsReady = false;
        IsResetDone = false;
        IsRunning = false;
        Address = address;

        if (PageTables.KernelPml4.IsZero)
        {
            return Fail(XhciError.PagingNotActive);
        }

        if ((address.ReadConfiguration32(PciConfigurationRegister.ClassRevision) >> 8) != 0x0C0330)
        {
            return Fail(XhciError.NotXhciController);
        }

        uint command = address.ReadConfiguration32(PciConfigurationRegister.CommandStatus) & 0xFFFF;
        address.WriteConfiguration32(PciConfigurationRegister.CommandStatus, command & ~7u);

        bool probed = address.TryProbeMemoryBar(0, out PhysicalAddress barPhys, out ulong barSize, out _);
        address.WriteConfiguration32(PciConfigurationRegister.CommandStatus, command | 6u); // Memory decode + bus master

        if (!probed && (address.ReadConfiguration32(PciConfigurationRegister.Bar0) & 1) != 0)
        {
            return Fail(XhciError.BarIsIoPort);
        }

        BarAddress = barPhys;
        BarSize = barSize;
        if (BarAddress.IsZero) return Fail(XhciError.BarUnassigned);
        if (BarSize < 0x1000 || BarSize > 0x4000000) return Fail(XhciError.InvalidBarSize);
        if (PageTables.MapMmio(BarAddress, BarSize) != PageResult.Ok) return Fail(XhciError.MapMmioFailed);

        CapabilityRegisters = BarAddress.ToPointer<byte>();
        uint cap0 = Mmio.ReadUInt32(CapabilityRegisters, 0);
        if (cap0 == 0xFFFFFFFFu || cap0 == 0)
        {
            return Fail(XhciError.InvalidCapabilityRegisters);
        }

        CapabilityLength = (byte)(cap0 & 0xFF);
        if (CapabilityLength < 0x20)
        {
            return Fail(XhciError.InvalidCapabilityLength);
        }

        Version = (ushort)(cap0 >> 16);
        HcsParams1 = Mmio.ReadUInt32(CapabilityRegisters, 0x04);
        HcsParams2 = Mmio.ReadUInt32(CapabilityRegisters, 0x08);
        HccParams1 = Mmio.ReadUInt32(CapabilityRegisters, 0x10);
        DoorbellOffset = Mmio.ReadUInt32(CapabilityRegisters, 0x14) & ~3u;
        RuntimeOffset = Mmio.ReadUInt32(CapabilityRegisters, 0x18) & ~0x1Fu;

        SlotCount = HcsParams1 & 0xFF;
        InterrupterCount = (HcsParams1 >> 8) & 0x7FF;
        PortCount = HcsParams1 >> 24;
        ScratchpadCount = (((HcsParams2 >> 21) & 0x1F) << 5) | ((HcsParams2 >> 27) & 0x1F);
        Supports64Bit = (HccParams1 & 1) != 0;
        Uses64BitContext = (HccParams1 & 4) != 0;

        OperationalRegisters = CapabilityRegisters + CapabilityLength;
        RuntimeRegisters = CapabilityRegisters + RuntimeOffset;
        DoorbellRegisters = CapabilityRegisters + DoorbellOffset;

        ulong required = (ulong)CapabilityLength + 0x400 + 0x10UL * PortCount;
        ulong rtEnd = (ulong)RuntimeOffset + 0x40;
        ulong dbEnd = (ulong)DoorbellOffset + 4UL * (SlotCount + 1);
        if (rtEnd > required) required = rtEnd;
        if (dbEnd > required) required = dbEnd;
        IsRegisterRangeValid = required <= BarSize;

        IsReady = true;
        return true;
    }

    /// <summary>Claims BIOS ownership, halts the controller, and performs a host controller reset (HCRST).</summary>
    public static bool Reset()
    {
        if (!IsReady) return Fail(XhciError.NotInitialized);

        TakeBiosOwnership();
        IsKeyboardActive = false;
        IsResetDone = false;

        uint cmd = Mmio.ReadUInt32(OperationalRegisters, 0);
        if ((cmd & 1) != 0)
        {
            Mmio.WriteUInt32(OperationalRegisters, 0, cmd & ~1u);
        }

        if (!WaitOperational(4, 1, 1, 200)) return Fail(XhciError.HaltTimeout);

        Mmio.WriteUInt32(OperationalRegisters, 0, 2); // HCRST
        if (!WaitOperational(0, 2, 0, 2000)) return Fail(XhciError.ResetTimeout);
        if (!WaitOperational(4, 1u << 11, 0, 2000)) return Fail(XhciError.ControllerNotReadyTimeout);

        IsResetDone = true;
        return true;
    }

    /// <summary>Allocates DCBAA, command/event rings, and scratchpads, then starts the controller.</summary>
    public static bool Start()
    {
        if (!IsReady || !IsResetDone) return Fail(XhciError.ResetRequired);
        if ((Mmio.ReadUInt32(OperationalRegisters, 8) & 1) == 0) return Fail(XhciError.UnsupportedPageSize);

        if (Dcbaa == 0)
        {
            PhysicalAddress dcbaa = PhysicalMemoryAllocator.AllocatePage();
            PhysicalAddress cmdRing = PhysicalMemoryAllocator.AllocatePage();
            PhysicalAddress evRing = PhysicalMemoryAllocator.AllocatePage();
            PhysicalAddress erst = PhysicalMemoryAllocator.AllocatePage();

            if (dcbaa.IsZero || cmdRing.IsZero || evRing.IsZero || erst.IsZero)
            {
                return Fail(XhciError.OutOfPages);
            }

            Dcbaa = dcbaa.Value;
            CommandRing = cmdRing.Value;
            EventRing = evRing.Value;
            EventRingSegmentTable = erst.Value;

            if (ScratchpadCount > 0)
            {
                ulong arrayPages = ((ulong)ScratchpadCount * sizeof(ulong) + 4095) / 4096;
                PhysicalAddress arr = PhysicalMemoryAllocator.AllocateContiguousPages(arrayPages);
                if (arr.IsZero) return Fail(XhciError.OutOfPages);
                PhysicalMemoryAllocator.ZeroPages(arr, arrayPages);
                s_scratchpadArray = arr.Value;

                for (uint i = 0; i < ScratchpadCount; i++)
                {
                    PhysicalAddress page = PhysicalMemoryAllocator.AllocatePage();
                    if (page.IsZero) return Fail(XhciError.OutOfPages);
                    PhysicalMemoryAllocator.ZeroPages(page, 1);
                    ((ulong*)s_scratchpadArray)[i] = page.Value;
                }
            }
        }

        PhysicalMemoryAllocator.ZeroPages(new PhysicalAddress(Dcbaa), 1);
        PhysicalMemoryAllocator.ZeroPages(new PhysicalAddress(CommandRing), 1);
        PhysicalMemoryAllocator.ZeroPages(new PhysicalAddress(EventRing), 1);
        PhysicalMemoryAllocator.ZeroPages(new PhysicalAddress(EventRingSegmentTable), 1);
        ((ulong*)Dcbaa)[0] = s_scratchpadArray;

        uint* link = (uint*)(CommandRing + (ulong)(RingTrbs - 1) * 16);
        link[0] = (uint)CommandRing;
        link[1] = (uint)(CommandRing >> 32);
        link[2] = 0;
        link[3] = (6u << 10) | 2u; // Link TRB | Toggle Cycle

        *(ulong*)EventRingSegmentTable = EventRing;
        *(uint*)(EventRingSegmentTable + 8) = RingTrbs;

        s_cmdIndex = 0;
        s_cmdCycle = 1;
        s_eventIndex = 0;
        s_eventCycle = 1;
        SkippedEventCount = 0;

        Mmio.WriteUInt32(OperationalRegisters, 0x38, SlotCount);
        Mmio.WriteUInt64(OperationalRegisters, 0x30, Dcbaa);
        Mmio.WriteUInt64(OperationalRegisters, 0x18, CommandRing | 1);

        byte* interrupter0 = RuntimeRegisters + 0x20;
        Mmio.WriteUInt32(interrupter0, 0x08, 1);
        Mmio.WriteUInt64(interrupter0, 0x18, EventRing);
        Mmio.WriteUInt64(interrupter0, 0x10, EventRingSegmentTable);

        Mmio.WriteUInt32(OperationalRegisters, 0, Mmio.ReadUInt32(OperationalRegisters, 0) | 1); // Run/Stop
        if (!WaitOperational(4, 1, 0, 200)) return Fail(XhciError.StartTimeout);
        if ((Mmio.ReadUInt32(OperationalRegisters, 4) & (1u << 12)) != 0) return Fail(XhciError.HostControllerError);

        IsRunning = true;
        return true;
    }

    private static void Stop()
    {
        if (!IsReady) return;
        Mmio.WriteUInt32(OperationalRegisters, 0, Mmio.ReadUInt32(OperationalRegisters, 0) & ~1u);
        WaitOperational(4, 1, 1, 200);
        IsRunning = false;
    }

    // ------------------------------------------------------------ Commands & Events

    /// <summary>Submits a command TRB to the xHCI command ring and waits for its completion event.</summary>
    public static bool RunCommand(ulong parameter, uint status, uint control)
    {
        if (!IsRunning) return Fail(XhciError.ControllerNotRunning);

        ulong trbAddr = CommandRing + (ulong)s_cmdIndex * 16;
        uint* trb = (uint*)trbAddr;
        trb[0] = (uint)parameter;
        trb[1] = (uint)(parameter >> 32);
        trb[2] = status;
        Mmio.CompilerBarrier();
        trb[3] = control | s_cmdCycle;

        s_cmdIndex++;
        if (s_cmdIndex == RingTrbs - 1)
        {
            uint* link = (uint*)(CommandRing + (ulong)(RingTrbs - 1) * 16);
            Mmio.CompilerBarrier();
            link[3] = (6u << 10) | 2u | s_cmdCycle;
            s_cmdIndex = 0;
            s_cmdCycle ^= 1;
        }

        Mmio.WriteUInt32(DoorbellRegisters, 0, 0);
        return WaitForEvent(wantType: 33, trbAddr);
    }

    /// <summary>Executes an xHCI No-Op command to verify command/event ring operation.</summary>
    public static bool SendNoOp() => RunCommand(0, 0, 23u << 10);

    /// <summary>Consumes all pending events from the xHCI event ring and returns the count drained.</summary>
    public static uint DrainEvents()
    {
        uint count = 0;
        while (true)
        {
            uint* evt = (uint*)(EventRing + (ulong)s_eventIndex * 16);
            if ((evt[3] & 1) != s_eventCycle) break;
            AdvanceEventPointer();
            count++;
        }
        return count;
    }

    private static void AdvanceEventPointer()
    {
        s_eventIndex++;
        if (s_eventIndex == RingTrbs)
        {
            s_eventIndex = 0;
            s_eventCycle ^= 1;
        }
        Mmio.WriteUInt64(RuntimeRegisters + 0x20, 0x18, (EventRing + (ulong)s_eventIndex * 16) | 8);
    }

    private static bool WaitForEvent(uint wantType, ulong wantTrbPointer)
    {
        TscDeadline deadline = TscDeadline.AfterMilliseconds(1000);
        while (true)
        {
            Mmio.CompilerBarrier();
            uint* evt = (uint*)(EventRing + (ulong)s_eventIndex * 16);
            if ((evt[3] & 1) == s_eventCycle)
            {
                uint type = (evt[3] >> 10) & 0x3F;
                ulong ptr = ((ulong)evt[1] << 32) | evt[0];
                LastCompletionCode = evt[2] >> 24;
                LastCompletionSlot = evt[3] >> 24;
                AdvanceEventPointer();

                if (type == wantType && ptr == wantTrbPointer)
                {
                    return true;
                }

                SkippedEventCount++;
                continue;
            }

            if (deadline.IsExpired)
            {
                return Fail(XhciError.EventTimeout);
            }
        }
    }

    // ------------------------------------------------------------ USB Keyboard Setup & Polling

    /// <summary>Probes all xHCI controllers and activates the first connected USB HID boot keyboard.</summary>
    public static void AutoStart()
    {
        PciBus.Scan();
        KernelConsole.Write("usb: ");
        KernelConsole.WriteDecimal(PciBus.UsbControllerCount);
        KernelConsole.Write(" controllers, ");
        KernelConsole.WriteDecimal(PciBus.XhciControllerCount);
        KernelConsole.Write(" xHCI\n");

        for (uint n = 0; n < PciBus.XhciControllerCount && !IsKeyboardActive; n++)
        {
            if (!PciBus.TryFindXhci(n, out PciAddress address)) break;
            ProbeControllerForKeyboard(n, address);
        }

        KernelConsole.Write(IsKeyboardActive ? "  USB keyboard: ACTIVE\n" : "  USB keyboard: none\n");
    }

    /// <summary>Drains pending xHCI transfer events and dispatches USB HID keyboard reports.</summary>
    public static void Poll()
    {
        if (!IsKeyboardActive || !IsRunning)
        {
            return;
        }

        while (true)
        {
            Mmio.CompilerBarrier();
            uint* evt = (uint*)(EventRing + (ulong)s_eventIndex * 16);
            if ((evt[3] & 1) != s_eventCycle)
            {
                break;
            }

            uint type = (evt[3] >> 10) & 0x3F;
            uint code = evt[2] >> 24;
            uint slot = evt[3] >> 24;
            AdvanceEventPointer();

            if (type == 32 && slot == DeviceSlot)
            {
                if (code == 1 || code == 13)
                {
                    ProcessHidReport();
                }
                RequeueKeyboardReport();
            }
        }
    }

    /// <summary>Enumerates xHCI root hub ports and prints connected device speeds to the console.</summary>
    public static void ScanPorts()
    {
        DelayMilliseconds(100);
        uint connected = 0;

        for (uint i = 0; i < PortCount; i++)
        {
            uint offset = 0x400 + 0x10 * i;
            uint portSc = Mmio.ReadUInt32(OperationalRegisters, offset);
            if ((portSc & 1) == 0) continue;

            connected++;
            KernelConsole.Write("  port "); KernelConsole.WriteDecimal(i + 1); KernelConsole.Write(": device");

            if ((portSc & 2) == 0)
            {
                KernelConsole.Write(", resetting");
                if (!ResetPort(offset))
                {
                    KernelConsole.Write(" - TIMEOUT\n");
                    continue;
                }
                portSc = Mmio.ReadUInt32(OperationalRegisters, offset);
            }

            KernelConsole.Write(", speed "); KernelConsole.Write(GetSpeedName((portSc >> 10) & 0xF));
            KernelConsole.Write(", enabled "); KernelConsole.Write((portSc & 2) != 0 ? "yes" : "NO");
            KernelConsole.Write("  portsc "); KernelConsole.WriteHex(portSc);
            KernelConsole.Write("\n");
        }

        if (connected == 0)
        {
            KernelConsole.Write("  no devices connected\n");
        }
    }

    /// <summary>Prints xHCI capability register parameters to the console.</summary>
    public static void DumpCapabilities()
    {
        KernelConsole.Write("  bar0      : "); KernelConsole.WriteHex(BarAddress.Value);
        KernelConsole.Write("  size "); KernelConsole.WriteHex(BarSize); KernelConsole.Write("\n");
        KernelConsole.Write("  caplen    : "); KernelConsole.WriteDecimal(CapabilityLength);
        KernelConsole.Write("  hciversion "); KernelConsole.WriteHex(Version); KernelConsole.Write("\n");
        KernelConsole.Write("  slots "); KernelConsole.WriteDecimal(SlotCount);
        KernelConsole.Write("  interrupters "); KernelConsole.WriteDecimal(InterrupterCount);
        KernelConsole.Write("  ports "); KernelConsole.WriteDecimal(PortCount);
        KernelConsole.Write("  scratchpads "); KernelConsole.WriteDecimal(ScratchpadCount); KernelConsole.Write("\n");
        KernelConsole.Write("  hccparams1: "); KernelConsole.WriteHex(HccParams1);
        KernelConsole.Write("  64-bit "); KernelConsole.Write(Supports64Bit ? "yes" : "no");
        KernelConsole.Write("  ctx size "); KernelConsole.Write(Uses64BitContext ? "64" : "32"); KernelConsole.Write("\n");
        KernelConsole.Write("  op  "); KernelConsole.WriteHex((ulong)OperationalRegisters); KernelConsole.Write("\n");
        KernelConsole.Write("  rt  "); KernelConsole.WriteHex((ulong)RuntimeRegisters);
        KernelConsole.Write("  (rtsoff "); KernelConsole.WriteHex(RuntimeOffset); KernelConsole.Write(")\n");
        KernelConsole.Write("  db  "); KernelConsole.WriteHex((ulong)DoorbellRegisters);
        KernelConsole.Write("  (dboff "); KernelConsole.WriteHex(DoorbellOffset); KernelConsole.Write(")\n");
        KernelConsole.Write("  BAR covers all registers: ");
        KernelConsole.Write(IsRegisterRangeValid ? "yes\n" : "NO\n");
    }

    /// <summary>Prints xHCI operational register status to the console.</summary>
    public static void DumpOperational()
    {
        KernelConsole.Write("  usbcmd    : "); KernelConsole.WriteHex(Mmio.ReadUInt32(OperationalRegisters, 0)); KernelConsole.Write("\n");
        uint sts = Mmio.ReadUInt32(OperationalRegisters, 4);
        KernelConsole.Write("  usbsts    : "); KernelConsole.WriteHex(sts);
        KernelConsole.Write((sts & 1) != 0 ? " halted" : " running");
        KernelConsole.Write((sts & (1u << 11)) != 0 ? " CNR" : " ready");
        KernelConsole.Write("\n");
        KernelConsole.Write("  config    : "); KernelConsole.WriteHex(Mmio.ReadUInt32(OperationalRegisters, 0x38));
        KernelConsole.Write("  dcbaap "); KernelConsole.WriteHex(Mmio.ReadUInt32(OperationalRegisters, 0x30));
        KernelConsole.Write("\n");
    }

    /// <summary>Prints DCBAA and command/event ring physical addresses to the console.</summary>
    public static void DumpRings()
    {
        KernelConsole.Write("  dcbaa "); KernelConsole.WriteHex(Dcbaa);
        KernelConsole.Write("  cmd ring "); KernelConsole.WriteHex(CommandRing); KernelConsole.Write("\n");
        KernelConsole.Write("  event ring "); KernelConsole.WriteHex(EventRing);
        KernelConsole.Write("  erst "); KernelConsole.WriteHex(EventRingSegmentTable); KernelConsole.Write("\n");
    }

    private static void ProbeControllerForKeyboard(uint index, PciAddress address)
    {
        uint id = address.ReadConfiguration32(PciConfigurationRegister.VendorDeviceId);
        KernelConsole.Write("  xhci #"); KernelConsole.WriteDecimal(index); KernelConsole.Write(" ");
        PciBus.WriteHexDigits(address.Bus, 2); KernelConsole.Write(":");
        PciBus.WriteHexDigits(address.Device, 2); KernelConsole.Write(".");
        PciBus.WriteHexDigits(address.Function, 1); KernelConsole.Write("  ");
        PciBus.WriteHexDigits(id & 0xFFFF, 4); KernelConsole.Write(":");
        PciBus.WriteHexDigits(id >> 16, 4); KernelConsole.Write("\n");

        if (!Initialize(address)) { KernelConsole.Write("    init failed: "); KernelConsole.WriteLine(GetErrorText(LastError)); return; }
        if (!Reset()) { KernelConsole.Write("    reset failed: "); KernelConsole.WriteLine(GetErrorText(LastError)); return; }
        if (!Start()) { KernelConsole.Write("    start failed: "); KernelConsole.WriteLine(GetErrorText(LastError)); return; }

        KernelConsole.Write("    running, "); KernelConsole.WriteDecimal(PortCount);
        KernelConsole.Write(" ports, ctx "); KernelConsole.WriteDecimal(Uses64BitContext ? 64u : 32u);
        KernelConsole.Write("\n");

        DelayMilliseconds(100);
        uint connected = 0;

        for (uint port = 0; port < PortCount; port++)
        {
            uint offset = 0x400 + 0x10 * port;
            uint portSc = Mmio.ReadUInt32(OperationalRegisters, offset);
            if ((portSc & 1) == 0) continue;

            connected++;
            KernelConsole.Write("    port "); KernelConsole.WriteDecimal(port + 1);

            if ((portSc & 2) == 0)
            {
                if (!ResetPort(offset))
                {
                    KernelConsole.Write(": reset timeout\n");
                    continue;
                }
                DelayMilliseconds(20);
                portSc = Mmio.ReadUInt32(OperationalRegisters, offset);
            }

            uint speed = (portSc >> 10) & 0xF;
            KernelConsole.Write(": "); KernelConsole.Write(GetSpeedName(speed));
            if (IsKeyboardActive)
            {
                KernelConsole.Write("\n");
                continue;
            }

            bool opened = OpenKeyboardDevice(port, speed);
            KernelConsole.Write("  "); PciBus.WriteHexDigits(DeviceVendorId, 4);
            KernelConsole.Write(":"); PciBus.WriteHexDigits(DeviceProductId, 4);
            KernelConsole.Write(" class "); KernelConsole.WriteDecimal(DeviceClass);

            if (opened)
            {
                KernelConsole.Write("  -> keyboard\n");
            }
            else
            {
                KernelConsole.Write("  -> "); KernelConsole.Write(GetErrorText(LastError));
                KernelConsole.Write(" (code "); KernelConsole.WriteDecimal(FailureCode); KernelConsole.Write(")\n");

                if (DeviceSlot != 0)
                {
                    RunCommand(0, 0, (10u << 10) | (DeviceSlot << 24)); // Disable Slot
                    ((ulong*)Dcbaa)[DeviceSlot] = 0;
                }
            }
        }

        if (connected == 0) KernelConsole.Write("    no devices on root ports\n");
        if (!IsKeyboardActive) Stop();
    }

    private static bool OpenKeyboardDevice(uint port, uint speed)
    {
        DeviceVendorId = 0;
        DeviceProductId = 0;
        DeviceClass = 0;
        DeviceSlot = 0;
        FailureCode = 0;
        s_contextSize = Uses64BitContext ? 64u : 32u;

        if (s_inputContext == 0)
        {
            PhysicalAddress inCtx = PhysicalMemoryAllocator.AllocatePage();
            PhysicalAddress ep0Pg = PhysicalMemoryAllocator.AllocatePage();
            PhysicalAddress kbdPg = PhysicalMemoryAllocator.AllocatePage();
            PhysicalAddress xbPg = PhysicalMemoryAllocator.AllocatePage();
            PhysicalAddress ringState = PhysicalMemoryAllocator.AllocatePage();

            if (inCtx.IsZero || ep0Pg.IsZero || kbdPg.IsZero || xbPg.IsZero || ringState.IsZero)
            {
                return Fail(XhciError.OutOfPages);
            }

            PhysicalMemoryAllocator.ZeroPages(ringState, 1);
            s_inputContext = inCtx.Value;
            s_ep0Page = ep0Pg.Value;
            s_keyboardPage = kbdPg.Value;
            s_scratchBufferPage = xbPg.Value;
            s_ep0Ring = (TransferRing*)ringState.Value;
            s_keyboardRing = (TransferRing*)(ringState.Value + 64);
            s_scratchBuffer = xbPg.ToPointer<byte>();
        }

        if (!RunCommand(0, 0, 9u << 10)) return false; // Enable Slot
        FailureCode = LastCompletionCode;
        if (LastCompletionCode != 1 || LastCompletionSlot == 0) return Fail(XhciError.EnableSlotFailed);
        DeviceSlot = LastCompletionSlot;

        PhysicalAddress outputCtx = PhysicalMemoryAllocator.AllocatePage();
        if (outputCtx.IsZero) return Fail(XhciError.OutOfPages);
        PhysicalMemoryAllocator.ZeroPages(outputCtx, 1);
        ((ulong*)Dcbaa)[DeviceSlot] = outputCtx.Value;

        PhysicalMemoryAllocator.ZeroPages(new PhysicalAddress(s_ep0Page), 1);
        s_ep0Ring->Base = s_ep0Page;
        s_ep0Ring->Index = 0;
        s_ep0Ring->Cycle = 1;

        PhysicalMemoryAllocator.ZeroPages(new PhysicalAddress(s_inputContext), 1);
        uint* icc = ContextEntry(s_inputContext, 0);
        uint* slotCtx = ContextEntry(s_inputContext, 1);
        uint* ep0Ctx = ContextEntry(s_inputContext, 2);

        icc[1] = 3;
        slotCtx[0] = (speed << 20) | (1u << 27);
        slotCtx[1] = (port + 1) << 16;

        uint maxPacket = speed >= 4 ? 512u : (speed == 2 ? 8u : 64u);
        ep0Ctx[1] = (3u << 1) | (4u << 3) | (maxPacket << 16);
        ep0Ctx[2] = (uint)(s_ep0Page | 1);
        ep0Ctx[3] = (uint)(s_ep0Page >> 32);
        ep0Ctx[4] = 8;

        if (!RunCommand(s_inputContext, 0, (11u << 10) | (DeviceSlot << 24))) return false; // Address Device
        FailureCode = LastCompletionCode;
        if (LastCompletionCode != 1) return Fail(XhciError.AddressDeviceFailed);
        DelayMilliseconds(10);

        PhysicalMemoryAllocator.ZeroPages(new PhysicalAddress(s_scratchBufferPage), 1);
        if (!ControlTransfer(BuildSetupPacket(0x80, 6, 0x0100, 0, 8), s_scratchBufferPage, 8)) return false;

        uint actualMaxPacket = s_scratchBuffer[7];
        if (speed >= 4)
        {
            actualMaxPacket = actualMaxPacket < 16 ? (1u << (int)actualMaxPacket) : 0u;
        }

        if (actualMaxPacket != 0 && actualMaxPacket != maxPacket)
        {
            ep0Ctx[1] = (3u << 1) | (4u << 3) | (actualMaxPacket << 16);
            icc[1] = 2;
            if (!RunCommand(s_inputContext, 0, (13u << 10) | (DeviceSlot << 24))) return false; // Evaluate Context
            FailureCode = LastCompletionCode;
            if (LastCompletionCode != 1) return Fail(XhciError.EvaluateContextFailed);
        }

        PhysicalMemoryAllocator.ZeroPages(new PhysicalAddress(s_scratchBufferPage), 1);
        if (!ControlTransfer(BuildSetupPacket(0x80, 6, 0x0100, 0, 18), s_scratchBufferPage, 18)) return false;
        DeviceClass = s_scratchBuffer[4];
        DeviceVendorId = (ushort)(s_scratchBuffer[8] | (s_scratchBuffer[9] << 8));
        DeviceProductId = (ushort)(s_scratchBuffer[10] | (s_scratchBuffer[11] << 8));
        if (DeviceClass == 9) return Fail(XhciError.UnsupportedHub);

        PhysicalMemoryAllocator.ZeroPages(new PhysicalAddress(s_scratchBufferPage), 1);
        if (!ControlTransfer(BuildSetupPacket(0x80, 6, 0x0200, 0, 9), s_scratchBufferPage, 9)) return false;
        uint totalLen = (uint)(s_scratchBuffer[2] | (s_scratchBuffer[3] << 8));
        if (totalLen < 9 || totalLen > 2048) return Fail(XhciError.InvalidConfigurationDescriptorSize);

        PhysicalMemoryAllocator.ZeroPages(new PhysicalAddress(s_scratchBufferPage), 1);
        if (!ControlTransfer(BuildSetupPacket(0x80, 6, 0x0200, 0, totalLen), s_scratchBufferPage, totalLen)) return false;

        uint configValue = s_scratchBuffer[5];
        bool inKeyboardInterface = false;
        bool foundEndpoint = false;
        uint interfaceNum = 0, epAddress = 0, epMaxPacket = 0, epInterval = 0;

        uint pos = 0;
        while (pos + 2 <= totalLen)
        {
            uint len = s_scratchBuffer[pos];
            uint descType = s_scratchBuffer[pos + 1];
            if (len < 2) break;

            if (descType == 4 && pos + 9 <= totalLen)
            {
                inKeyboardInterface = !foundEndpoint &&
                    s_scratchBuffer[pos + 5] == 3 &&
                    s_scratchBuffer[pos + 6] == 1 &&
                    s_scratchBuffer[pos + 7] == 1;

                if (inKeyboardInterface)
                {
                    interfaceNum = s_scratchBuffer[pos + 2];
                }
            }
            else if (descType == 5 && inKeyboardInterface && pos + 7 <= totalLen)
            {
                if ((s_scratchBuffer[pos + 2] & 0x80) != 0 && (s_scratchBuffer[pos + 3] & 3) == 3)
                {
                    epAddress = s_scratchBuffer[pos + 2];
                    epMaxPacket = (uint)(s_scratchBuffer[pos + 4] | (s_scratchBuffer[pos + 5] << 8)) & 0x7FF;
                    epInterval = s_scratchBuffer[pos + 6];
                    foundEndpoint = true;
                    inKeyboardInterface = false;
                }
            }

            pos += len;
        }

        if (!foundEndpoint) return Fail(XhciError.NotHidBootKeyboard);

        uint dci = (epAddress & 15) * 2 + 1;
        uint interval;
        if (speed >= 3)
        {
            interval = epInterval == 0 ? 0u : epInterval - 1;
            if (interval > 15) interval = 15;
        }
        else
        {
            uint frames = (epInterval == 0 ? 1u : epInterval) * 8;
            interval = 0;
            while ((frames >> 1) != 0) { frames >>= 1; interval++; }
            if (interval < 3) interval = 3;
            if (interval > 10) interval = 10;
        }

        PhysicalMemoryAllocator.ZeroPages(new PhysicalAddress(s_keyboardPage), 1);
        s_keyboardRing->Base = s_keyboardPage;
        s_keyboardRing->Index = 0;
        s_keyboardRing->Cycle = 1;

        icc[0] = 0;
        icc[1] = 1u | (1u << (int)dci);
        slotCtx[0] = (speed << 20) | (dci << 27);

        uint* epCtx = ContextEntry(s_inputContext, dci + 1);
        epCtx[0] = interval << 16;
        epCtx[1] = (3u << 1) | (7u << 3) | (epMaxPacket << 16);
        epCtx[2] = (uint)(s_keyboardPage | 1);
        epCtx[3] = (uint)(s_keyboardPage >> 32);
        epCtx[4] = 8 | (8u << 16);

        if (!RunCommand(s_inputContext, 0, (12u << 10) | (DeviceSlot << 24))) return false; // Configure Endpoint
        FailureCode = LastCompletionCode;
        if (LastCompletionCode != 1) return Fail(XhciError.ConfigureEndpointFailed);

        if (!ControlTransfer(BuildSetupPacket(0x00, 9, configValue, 0, 0), 0, 0))
        {
            return Fail(XhciError.SetConfigurationFailed);
        }

        ControlTransfer(BuildSetupPacket(0x21, 0x0B, 0, interfaceNum, 0), 0, 0); // SET_PROTOCOL(boot)

        KeyboardDci = dci;
        MemoryOperations.Zero(s_scratchBuffer + 3072, 32);
        RequeueKeyboardReport();
        IsKeyboardActive = true;
        return true;
    }

    private static void TakeBiosOwnership()
    {
        uint xecp = (HccParams1 >> 16) & 0xFFFF;
        for (int guard = 0; xecp != 0 && guard < 64; guard++)
        {
            uint offset = xecp * 4;
            if (offset + 8 > BarSize) break;

            uint header = Mmio.ReadUInt32(CapabilityRegisters, offset);
            if ((header & 0xFF) == 1)
            {
                if ((header & (1u << 16)) != 0)
                {
                    Mmio.WriteUInt32(CapabilityRegisters, offset, header | (1u << 24));
                    TscDeadline timeout = TscDeadline.AfterMilliseconds(1000);
                    while ((Mmio.ReadUInt32(CapabilityRegisters, offset) & (1u << 16)) != 0 && !timeout.IsExpired)
                    {
                    }
                }
                Mmio.WriteUInt32(CapabilityRegisters, offset + 4, 0);
                break;
            }

            uint next = (header >> 8) & 0xFF;
            if (next == 0) break;
            xecp += next;
        }
    }

    private static ulong PushTrb(TransferRing* ring, ulong parameter, uint status, uint control)
    {
        ulong addr = ring->Base + (ulong)ring->Index * 16;
        uint* trb = (uint*)addr;
        trb[0] = (uint)parameter;
        trb[1] = (uint)(parameter >> 32);
        trb[2] = status;
        Mmio.CompilerBarrier();
        trb[3] = control | ring->Cycle;

        ring->Index++;
        if (ring->Index == RingTrbs - 1)
        {
            uint* link = (uint*)(ring->Base + (ulong)(RingTrbs - 1) * 16);
            link[0] = (uint)ring->Base;
            link[1] = (uint)(ring->Base >> 32);
            link[2] = 0;
            Mmio.CompilerBarrier();
            link[3] = (6u << 10) | 2u | ring->Cycle;
            ring->Index = 0;
            ring->Cycle ^= 1;
        }

        return addr;
    }

    private static ulong BuildSetupPacket(uint requestType, uint request, uint value, uint index, uint length) =>
        requestType | ((ulong)request << 8) | ((ulong)value << 16) | ((ulong)index << 32) | ((ulong)length << 48);

    private static uint* ContextEntry(ulong baseAddr, uint index) =>
        (uint*)(baseAddr + (ulong)index * s_contextSize);

    private static bool ControlTransfer(ulong setup, ulong buffer, uint length)
    {
        bool dataIn = (setup & 0x80) != 0;
        uint transferType = length == 0 ? 0u : (dataIn ? 3u : 2u);
        PushTrb(s_ep0Ring, setup, 8, (2u << 10) | (1u << 6) | (transferType << 16));
        if (length != 0)
        {
            PushTrb(s_ep0Ring, buffer, length, (3u << 10) | (dataIn ? 1u << 16 : 0u));
        }

        ulong statusTrb = PushTrb(
            s_ep0Ring,
            0,
            0,
            (4u << 10) | (1u << 5) | ((length == 0 || !dataIn) ? 1u << 16 : 0u));

        Mmio.WriteUInt32(DoorbellRegisters, DeviceSlot * 4, 1);
        if (!WaitForEvent(wantType: 32, statusTrb)) return false;

        FailureCode = LastCompletionCode;
        return LastCompletionCode == 1 || Fail(XhciError.ControlTransferFailed);
    }

    private static bool ResetPort(uint portOffset)
    {
        Mmio.WriteUInt32(OperationalRegisters, portOffset, 0x200 | 0x10);
        if (!WaitOperational(portOffset, 1u << 21, 1u << 21, 500)) return false;
        Mmio.WriteUInt32(OperationalRegisters, portOffset, 0x200 | 0x00FE0000);
        return true;
    }

    private static void RequeueKeyboardReport()
    {
        MemoryOperations.Zero(s_scratchBuffer + 3072, 8);
        PushTrb(s_keyboardRing, (ulong)s_scratchBuffer + 3072, 8, (1u << 10) | (1u << 5) | (1u << 2));
        Mmio.WriteUInt32(DoorbellRegisters, DeviceSlot * 4, KeyboardDci);
    }

    private static void ProcessHidReport()
    {
        byte* report = s_scratchBuffer + 3072;
        byte* previous = s_scratchBuffer + 3088;
        KeyboardReportCount++;

        if (report[2] == 1) return; // Rollover error

        uint modsByte = report[0];
        bool shift = (modsByte & 0x22) != 0;
        uint mods = (shift ? Keyboard.ModifierShift : 0u) |
                    ((modsByte & 0x11) != 0 ? Keyboard.ModifierControl : 0u) |
                    ((modsByte & 0x44) != 0 ? Keyboard.ModifierAlt : 0u);

        for (int i = 2; i < 8; i++)
        {
            byte keyCode = previous[i];
            if (keyCode < 4) continue;

            bool stillHeld = false;
            for (int j = 2; j < 8; j++)
            {
                if (report[j] == keyCode) { stillHeld = true; break; }
            }

            if (stillHeld) continue;
            uint key = MapHidKey(keyCode, (previous[0] & 0x22) != 0);
            if (key != 0) Keyboard.RecordEvent( false, key, mods);
        }

        for (int i = 2; i < 8; i++)
        {
            byte keyCode = report[i];
            if (keyCode < 4) continue;

            bool wasHeld = false;
            for (int j = 2; j < 8; j++)
            {
                if (previous[j] == keyCode) { wasHeld = true; break; }
            }

            if (wasHeld) continue;
            uint key = MapHidKey(keyCode, shift);
            if (key != 0) Keyboard.RecordEvent(true, key, mods);
        }

        MemoryOperations.Copy(previous, report, 8);
    }

    private static uint MapHidKey(byte usage, bool shift)
    {
        if (usage >= 4 && usage <= 0x38)
        {
            char ch = shift ? UpperKeyMap[usage - 4] : LowerKeyMap[usage - 4];
            if (ch != '\0') return ch;
        }

        return usage switch
        {
            0x29 => Keyboard.KeyEscape,
            >= 0x3A and <= 0x45 => Keyboard.KeyF1 + (uint)(usage - 0x3A),
            0x49 => Keyboard.KeyInsert,
            0x4A => Keyboard.KeyHome,
            0x4B => Keyboard.KeyPageUp,
            0x4C => Keyboard.KeyDelete,
            0x4D => Keyboard.KeyEnd,
            0x4E => Keyboard.KeyPageDown,
            0x4F => Keyboard.KeyRight,
            0x50 => Keyboard.KeyLeft,
            0x51 => Keyboard.KeyDown,
            0x52 => Keyboard.KeyUp,
            _ => 0,
        };
    }

    private static string GetSpeedName(uint speed) => speed switch
    {
        1 => "full (12 Mb/s)",
        2 => "low (1.5 Mb/s)",
        3 => "high (480 Mb/s)",
        4 => "super (5 Gb/s)",
        5 => "super+ (10 Gb/s)",
        _ => "?",
    };
}
