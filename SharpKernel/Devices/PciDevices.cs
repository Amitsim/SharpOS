// PCI endpoint functions assigned to user-space drivers.
//
// Lifetime: RefCount = 1 (the Device handle) + 1 per mapped BAR MemoryObject.
// Closing the Device handle quiesces the hardware (FLR, or NVMe CC.EN=0 fallback), disables MSI-X,
// and releases DMA pins outside Locks.DeviceTable once the device can no longer access memory.
// If the function cannot be safely reset, it is marked poisoned and remains claimed permanently.

using System;
using System.Runtime.InteropServices;
using SharpKernel.Abi;
using SharpKernel.Cpu;
using SharpKernel.Processes;
using SharpKernel.Memory;
using SharpKernel.Synchronization;

namespace SharpKernel.Devices;
internal enum PciCommandFlags : uint
{
    MemorySpace      = 1 << 1,
    BusMaster        = 1 << 2,
    DecodeMask       = (1 << 0) | MemorySpace | BusMaster,
    InterruptDisable = 1 << 10,
}

internal enum PciCapabilityId : byte
{
    PciExpress = 0x10,
    Msix       = 0x11,
}

[StructLayout(LayoutKind.Sequential)]
internal struct MsixTableEntry
{
    public uint MessageAddressLow;
    public uint MessageAddressHigh;
    public uint MessageData;
    public uint VectorControl;

    public const uint MaskedBit = 1u;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PciDevice
{
    public const int BarCount = 6;
    public const int MaxPinnedBuffers = 32;
    public const int MaxBoundIrqs = 16;

    public PciAddress Address;
    public uint ClassCode;
    public uint VendorDeviceId;

    public bool IsClaimed;
    public bool IsSized;
    public bool IsPoisoned;
    public uint RefCount;

    public VirtualAddress ResetAlias;
    public fixed ulong BarPhysicalAddresses[BarCount];
    public fixed ulong BarSizes[BarCount];

    public uint PinCount;
    private fixed ulong _pinnedMemoryObjects[MaxPinnedBuffers];

    public uint MsixCapabilityOffset;
    public uint MsixVectorCount;
    public uint MsixTableBar;
    public uint MsixTableOffset;
    public uint MsixPbaBar;
    public uint MsixPbaOffset;
    public bool IsMsixEnabled;
    public VirtualAddress MsixTableAlias;

    public uint BoundIrqCount;
    public fixed uint BoundIrqEntries[MaxBoundIrqs];
    public fixed uint BoundIrqVectors[MaxBoundIrqs];

    public readonly bool IsPinned(MemoryObject* memoryObject)
    {
        ulong target = (ulong)memoryObject;
        for (uint i = 0; i < PinCount; i++)
        {
            if (_pinnedMemoryObjects[i] == target)
            {
                return true;
            }
        }
        return false;
    }

    public bool AddPin(MemoryObject* memoryObject)
    {
        if (PinCount >= MaxPinnedBuffers)
        {
            return false;
        }

        _pinnedMemoryObjects[PinCount++] = (ulong)memoryObject;
        return true;
    }

    public bool RemovePin(MemoryObject* memoryObject)
    {
        ulong target = (ulong)memoryObject;
        for (uint i = 0; i < PinCount; i++)
        {
            if (_pinnedMemoryObjects[i] != target)
            {
                continue;
            }

            _pinnedMemoryObjects[i] = _pinnedMemoryObjects[PinCount - 1];
            _pinnedMemoryObjects[PinCount - 1] = 0;
            PinCount--;
            return true;
        }
        return false;
    }

    public uint DrainPins(MemoryObject** destination, uint capacity)
    {
        uint count = PinCount < capacity ? PinCount : capacity;
        for (uint i = 0; i < count; i++)
        {
            destination[i] = (MemoryObject*)_pinnedMemoryObjects[i];
            _pinnedMemoryObjects[i] = 0;
        }
        PinCount = 0;
        return count;
    }
}

/// <summary>
/// Manages PCI endpoint discovery, exclusive driver claims, BAR mapping, DMA pinning, and MSI-X bindings.
/// </summary>
internal static unsafe class PciDevices
{
    public const uint MaxDevices = 64;

    private const uint PciClassBridge            = 0x06;
    private const uint PciClassDisplay           = 0x03;
    private const uint PciClassNvme              = 0x010802;
    private const uint PciClassXhci              = 0x0C0330;
    private const uint PciHeaderEndpointTypeMask = 0x7F;
    private const uint PciConfigHeaderWords      = 16;
    private const uint MaxMsixTableIndex         = 2047;

    private const uint PcieDevCapFlrSupported    = 1u << 28;
    private const uint PcieDevCtlInitiateFlr     = 1u << 15;
    private const uint PcieDevStatusPending      = 1u << 21;

    private const uint MsixControlEnable         = 1u << 15;
    private const uint MsixControlFunctionMask   = 1u << 14;
    private const uint MsixControlSizeMask       = 0x7FFu;
    private const uint MsixMessageAddressBase    = 0xFEE00000u;

    private const uint NvmeRegisterConfig        = 0x14;
    private const uint NvmeRegisterStatus        = 0x1C;
    private const uint NvmeStatusReadyBit        = 1u;

    private static PciDevice* s_devices;
    private static uint s_deviceCount;

    public static uint Count => s_deviceCount;

    public static bool Initialize()
    {
        s_devices = KernelHeap.AllocateZeroed<PciDevice>(MaxDevices);
        if (s_devices == null)
        {
            return false;
        }

        s_deviceCount = 0;
        foreach (PciAddress address in PciBus.EnumerateFunctions())
        {
            uint headerType = (address.ReadConfiguration32(PciConfigurationRegister.HeaderType) >> 16) & PciHeaderEndpointTypeMask;
            if (headerType != 0)
            {
                continue;
            }

            uint classCode = address.ReadConfiguration32(PciConfigurationRegister.ClassRevision) >> 8;
            if ((classCode >> 16) == PciClassBridge)
            {
                continue;
            }

            if (s_deviceCount >= MaxDevices)
            {
                break;
            }

            PciDevice* device = s_devices + s_deviceCount++;
            device->Address = address;
            device->ClassCode = classCode;
            device->VendorDeviceId = address.ReadConfiguration32(PciConfigurationRegister.VendorDeviceId);
        }

        return true;
    }

    // ------------------------------------------------------------ Ownership & Probing

    private static bool IsOwnedByKernel(PciDevice* device)
    {
        if ((device->ClassCode >> 16) == PciClassDisplay)
        {
            return true;
        }

        return false;
    }

    private static DeviceState GetStateLocked(PciDevice* device)
    {
        if (device->IsClaimed)
        {
            return device->IsPoisoned ? DeviceState.Poisoned : DeviceState.Claimed;
        }

        return IsOwnedByKernel(device) ? DeviceState.KernelOwned : DeviceState.Free;
    }

    private static void ProbeBarsAndMsixLocked(PciDevice* device)
    {
        uint command = device->Address.ReadConfiguration32(PciConfigurationRegister.CommandStatus) & 0xFFFF;
        device->Address.WriteConfiguration32(PciConfigurationRegister.CommandStatus, command & ~(uint)PciCommandFlags.DecodeMask);

        for (uint barIndex = 0; barIndex < PciDevice.BarCount; barIndex++)
        {
            device->BarPhysicalAddresses[barIndex] = 0;
            device->BarSizes[barIndex] = 0;

            if (device->Address.TryProbeMemoryBar(barIndex, out PhysicalAddress phys, out ulong size, out bool is64Bit))
            {
                device->BarPhysicalAddresses[barIndex] = phys.Value;
                device->BarSizes[barIndex] = size;
            }

            if (is64Bit)
            {
                barIndex++; // Upper 32 bits belong to the 64-bit BAR we just probed
            }
        }

        device->Address.WriteConfiguration32(
            PciConfigurationRegister.CommandStatus,
            (command & ~(uint)(PciCommandFlags.MemorySpace | PciCommandFlags.BusMaster)) | (uint)PciCommandFlags.InterruptDisable);

        ParseMsixCapabilityLocked(device);
        device->IsSized = true;
    }

    // ------------------------------------------------------------ Quiesce & Lifecycle

    private static bool FunctionLevelResetLocked(PciDevice* device)
    {
        if (!device->Address.TryFindCapability((byte)PciCapabilityId.PciExpress, out uint pcieCap))
        {
            return false;
        }

        uint devCaps = device->Address.ReadConfiguration32(pcieCap + 0x04);
        if ((devCaps & PcieDevCapFlrSupported) == 0)
        {
            return false;
        }

        uint* savedHeader = stackalloc uint[(int)PciConfigHeaderWords];
        for (uint word = 0; word < PciConfigHeaderWords; word++)
        {
            savedHeader[word] = device->Address.ReadConfiguration32(word * 4);
        }

        uint deviceControl = device->Address.ReadConfiguration32(pcieCap + 0x08) & 0xFFFF;

        for (int attempt = 0; attempt < 10; attempt++)
        {
            if ((device->Address.ReadConfiguration32(pcieCap + 0x08) & PcieDevStatusPending) == 0)
            {
                break;
            }
            Scheduler.Sleep(10);
        }

        device->Address.WriteConfiguration32(pcieCap + 0x08, deviceControl | PcieDevCtlInitiateFlr);
        Scheduler.Sleep(100);

        bool cameBack = false;
        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (device->Address.ReadConfiguration32(PciConfigurationRegister.VendorDeviceId) == savedHeader[0])
            {
                cameBack = true;
                break;
            }
            Scheduler.Sleep(10);
        }

        if (!cameBack)
        {
            return false;
        }

        for (uint word = 4; word < 10; word++)
        {
            device->Address.WriteConfiguration32(word * 4, savedHeader[word]);
        }

        device->Address.WriteConfiguration32(0x30, savedHeader[12]); // Expansion ROM BAR
        device->Address.WriteConfiguration32(0x3C, savedHeader[15]); // Interrupt line / pin
        device->Address.WriteConfiguration32(pcieCap + 0x08, deviceControl);
        device->Address.WriteConfiguration32(PciConfigurationRegister.CommandStatus, (uint)PciCommandFlags.InterruptDisable);
        return true;
    }

    private static bool ResetNvmeControllerLocked(PciDevice* device)
    {
        if (device->BarPhysicalAddresses[0] == 0 || device->BarSizes[0] < 0x2000)
        {
            return false;
        }

        if (device->ResetAlias.IsZero)
        {
            device->ResetAlias = PageTables.MapMmioAlias(
                new PhysicalAddress(device->BarPhysicalAddresses[0]),
                device->BarSizes[0]);
        }

        if (device->ResetAlias.IsZero)
        {
            return false;
        }

        uint command = device->Address.ReadConfiguration32(PciConfigurationRegister.CommandStatus) & 0xFFFF;
        device->Address.WriteConfiguration32(PciConfigurationRegister.CommandStatus, command | (uint)PciCommandFlags.MemorySpace);

        byte* registers = device->ResetAlias.ToPointer<byte>();
        uint capLow = Mmio.ReadUInt32(registers, 0);
        bool resetCompleted = false;

        if (capLow != 0xFFFFFFFFu)
        {
            ulong timeoutMs = (((capLow >> 24) & 0xFF) + 1) * 500UL;
            TscDeadline deadline = TscDeadline.AfterMilliseconds(timeoutMs);

            Mmio.WriteUInt32(registers, NvmeRegisterConfig, 0); // CC.EN = 0
            resetCompleted = true;

            while ((Mmio.ReadUInt32(registers, NvmeRegisterStatus) & NvmeStatusReadyBit) != 0)
            {
                if (deadline.IsExpired)
                {
                    resetCompleted = false;
                    break;
                }
                Processor.Pause();
            }
        }

        device->Address.WriteConfiguration32(
            PciConfigurationRegister.CommandStatus,
            (command & ~(uint)(PciCommandFlags.MemorySpace | PciCommandFlags.BusMaster)) | (uint)PciCommandFlags.InterruptDisable);

        return resetCompleted;
    }

    private static bool WaitXhciBits(byte* regs, uint offset, uint mask, uint expected, TscDeadline deadline)
    {
        while ((Mmio.ReadUInt32(regs, offset) & mask) != expected)
        {
            if (deadline.IsExpired)
            {
                return false;
            }
            Processor.Pause();
        }
        return true;
    }

    private static bool ResetXhciControllerLocked(PciDevice* device)
    {
        if (device->BarPhysicalAddresses[0] == 0 || device->BarSizes[0] < 0x1000)
        {
            return false;
        }

        if (device->ResetAlias.IsZero)
        {
            device->ResetAlias = PageTables.MapMmioAlias(
                new PhysicalAddress(device->BarPhysicalAddresses[0]),
                device->BarSizes[0]);
        }

        if (device->ResetAlias.IsZero)
        {
            return false;
        }

        uint command = device->Address.ReadConfiguration32(PciConfigurationRegister.CommandStatus) & 0xFFFF;
        device->Address.WriteConfiguration32(PciConfigurationRegister.CommandStatus, command | (uint)PciCommandFlags.MemorySpace);

        byte* regs = device->ResetAlias.ToPointer<byte>();
        uint cap0 = Mmio.ReadUInt32(regs, 0);
        bool resetCompleted = false;

        if (cap0 != 0xFFFFFFFFu && (cap0 & 0xFF) >= 0x20)
        {
            uint op = cap0 & 0xFF;
            TscDeadline deadline = TscDeadline.AfterMilliseconds(2000);

            Mmio.WriteUInt32(regs, op, Mmio.ReadUInt32(regs, op) & ~1u);            // USBCMD.R/S = 0
            resetCompleted =
                WaitXhciBits(regs, op + 4, 1, 1, deadline) &&                       // USBSTS.HCH
                Write(regs, op, 2) &&                                               // USBCMD.HCRST
                WaitXhciBits(regs, op, 2, 0, deadline) &&
                WaitXhciBits(regs, op + 4, 1u << 11, 0, deadline);                  // USBSTS.CNR
        }

        device->Address.WriteConfiguration32(
            PciConfigurationRegister.CommandStatus,
            (command & ~(uint)(PciCommandFlags.MemorySpace | PciCommandFlags.BusMaster)) | (uint)PciCommandFlags.InterruptDisable);

        return resetCompleted;

        static bool Write(byte* r, uint offset, uint value)
        {
            Mmio.WriteUInt32(r, offset, value);
            return true;
        }
    }

    private static bool ResetVirtioLocked(PciDevice* device)
    {
        if ((device->VendorDeviceId & 0xFFFF) != 0x1AF4) return false;
        if (((device->Address.ReadConfiguration32(PciConfigurationRegister.CommandStatus) >> 16) & 0x10) == 0) return false;

        // Locate the common configuration capability (vendor cap 0x09, cfg_type 1)
        uint pointer = device->Address.ReadConfiguration32(PciConfigurationRegister.CapabilitiesPointer) & 0xFC;
        uint bar = 0, offset = 0;
        bool found = false;

        for (int guard = 0; guard < 48 && pointer >= 0x40; guard++)
        {
            uint header = device->Address.ReadConfiguration32(pointer);
            if ((header & 0xFF) == 0x09 && (header >> 24) == 1)
            {
                bar = device->Address.ReadConfiguration32(pointer + 4) & 0xFF;
                offset = device->Address.ReadConfiguration32(pointer + 8);
                found = true;
                break;
            }
            pointer = (header >> 8) & 0xFC;
        }

        if (!found || bar >= PciDevice.BarCount) return false;
        if (device->BarPhysicalAddresses[bar] == 0 || (ulong)offset + 0x38 > device->BarSizes[bar]) return false;

        if (device->ResetAlias.IsZero)
        {
            // Map only the page holding the common cfg (virtio BARs are usually BAR4, not BAR0)
            device->ResetAlias = PageTables.MapMmioAlias(
                new PhysicalAddress(device->BarPhysicalAddresses[bar] + (offset & ~0xFFFu)),
                PhysicalMemoryAllocator.PageSize);
        }

        if (device->ResetAlias.IsZero) return false;

        uint command = device->Address.ReadConfiguration32(PciConfigurationRegister.CommandStatus) & 0xFFFF;
        device->Address.WriteConfiguration32(PciConfigurationRegister.CommandStatus, command | (uint)PciCommandFlags.MemorySpace);

        byte* status = device->ResetAlias.ToPointer<byte>() + (offset & 0xFFF) + 0x14; // device_status
        *status = 0;
        Mmio.CompilerBarrier();

        TscDeadline deadline = TscDeadline.AfterMilliseconds(1000);
        bool resetCompleted = true;
        while (*status != 0)
        {
            if (deadline.IsExpired) { resetCompleted = false; break; }
            Processor.Pause();
        }

        device->Address.WriteConfiguration32(
            PciConfigurationRegister.CommandStatus,
            (command & ~(uint)(PciCommandFlags.MemorySpace | PciCommandFlags.BusMaster)) | (uint)PciCommandFlags.InterruptDisable);

        return resetCompleted;
    }

    private static bool QuiesceLocked(PciDevice* device)
    {
        uint command = device->Address.ReadConfiguration32(PciConfigurationRegister.CommandStatus) & 0xFFFF;
        device->Address.WriteConfiguration32(
            PciConfigurationRegister.CommandStatus,
            (command & ~(uint)(PciCommandFlags.MemorySpace | PciCommandFlags.BusMaster)) | (uint)PciCommandFlags.InterruptDisable);

        if (FunctionLevelResetLocked(device))
        {
            return true;
        }

        if (device->ClassCode == PciClassNvme) return ResetNvmeControllerLocked(device);
        if (device->ClassCode == PciClassXhci) return ResetXhciControllerLocked(device);
        if ((device->VendorDeviceId & 0xFFFF) == 0x1AF4) return ResetVirtioLocked(device);
        return false;
    }

    private static void ReleaseRefCountLocked(PciDevice* device)
    {
        if (device->RefCount != 0)
        {
            device->RefCount--;
        }

        if (device->RefCount == 0 && !device->IsPoisoned)
        {
            device->IsClaimed = false;
        }
    }

    public static void ReleaseBarReference(PciDevice* device)
    {
        using (Locks.DeviceTable.Enter())
        {
            ReleaseRefCountLocked(device);
        }
    }

    public static void Close(PciDevice* device)
    {
        ulong* rawPins = stackalloc ulong[PciDevice.MaxPinnedBuffers];
        var pinnedToRelease = (MemoryObject**)rawPins;
        uint releaseCount = 0;

        using (Locks.DeviceTable.Enter())
        {
            bool stopped = QuiesceLocked(device);
            DisableMsixLocked(device);

            if (stopped)
            {
                releaseCount = device->DrainPins(pinnedToRelease, PciDevice.MaxPinnedBuffers);
            }
            else
            {
                device->IsPoisoned = true;
            }

            ReleaseRefCountLocked(device);
        }

        for (uint i = 0; i < releaseCount; i++)
        {
            pinnedToRelease[i]->Release();
        }
    }

    // ------------------------------------------------------------ MSI-X

    private static bool PageOverlapsRange(ulong pageOffset, ulong regionOffset, ulong regionLength) =>
        regionLength != 0 &&
        regionOffset < pageOffset + PhysicalMemoryAllocator.PageSize &&
        pageOffset < regionOffset + regionLength;

    private static void ParseMsixCapabilityLocked(PciDevice* device)
    {
        device->MsixCapabilityOffset = 0;
        device->MsixVectorCount = 0;

        if (!device->Address.TryFindCapability((byte)PciCapabilityId.Msix, out uint capOffset))
        {
            return;
        }

        uint vectorCount = ((device->Address.ReadConfiguration32(capOffset) >> 16) & MsixControlSizeMask) + 1;
        uint tableInfo = device->Address.ReadConfiguration32(capOffset + 0x04);
        uint pbaInfo = device->Address.ReadConfiguration32(capOffset + 0x08);

        uint tableBar = tableInfo & 7u;
        uint pbaBar = pbaInfo & 7u;
        uint tableOffset = tableInfo & ~7u;
        uint pbaOffset = pbaInfo & ~7u;

        ulong tableBytes = (ulong)vectorCount * (ulong)sizeof(MsixTableEntry);
        ulong pbaBytes = (((ulong)vectorCount + 63) / 64) * 8;

        if (tableBar >= PciDevice.BarCount || pbaBar >= PciDevice.BarCount) return;
        if (device->BarSizes[tableBar] == 0 || (ulong)tableOffset + tableBytes > device->BarSizes[tableBar]) return;
        if (device->BarSizes[pbaBar] == 0 || (ulong)pbaOffset + pbaBytes > device->BarSizes[pbaBar]) return;

        device->MsixCapabilityOffset = capOffset;
        device->MsixVectorCount = vectorCount;
        device->MsixTableBar = tableBar;
        device->MsixTableOffset = tableOffset;
        device->MsixPbaBar = pbaBar;
        device->MsixPbaOffset = pbaOffset;
    }

    private static void MaskAllMsixEntries(PciDevice* device)
    {
        MsixTableEntry* entries = device->MsixTableAlias.ToPointer<MsixTableEntry>();
        for (uint i = 0; i < device->MsixVectorCount; i++)
        {
            Mmio.WriteUInt32(&entries[i].VectorControl, MsixTableEntry.MaskedBit);
        }
    }

    private static bool ProgramMsixEntryLocked(PciDevice* device, uint entryIndex, uint vector)
    {
        uint capOffset = device->MsixCapabilityOffset;
        uint command = device->Address.ReadConfiguration32(PciConfigurationRegister.CommandStatus) & 0xFFFF;
        device->Address.WriteConfiguration32(
            PciConfigurationRegister.CommandStatus,
            command | (uint)(PciCommandFlags.MemorySpace | PciCommandFlags.InterruptDisable));

        if (device->MsixTableAlias.IsZero)
        {
            var tablePhys = new PhysicalAddress(device->BarPhysicalAddresses[device->MsixTableBar] + device->MsixTableOffset);
            device->MsixTableAlias = PageTables.MapMmioAlias(
                tablePhys,
                (ulong)device->MsixVectorCount * (ulong)sizeof(MsixTableEntry));
        }

        bool succeeded = !device->MsixTableAlias.IsZero;
        if (succeeded)
        {
            uint headerWord = device->Address.ReadConfiguration32(capOffset);
            uint control = headerWord >> 16;

            if (!device->IsMsixEnabled)
            {
                uint maskedEnable = control | MsixControlEnable | MsixControlFunctionMask;
                device->Address.WriteConfiguration32(capOffset, (headerWord & 0xFFFF) | (maskedEnable << 16));
                MaskAllMsixEntries(device);
                device->IsMsixEnabled = true;
            }

            MsixTableEntry* entry = device->MsixTableAlias.ToPointer<MsixTableEntry>() + entryIndex;
            Mmio.WriteUInt32(&entry->VectorControl, MsixTableEntry.MaskedBit);
            Mmio.WriteUInt32(&entry->MessageAddressLow, MsixMessageAddressBase | (LocalApic.BootstrapApicId << 12));
            Mmio.WriteUInt32(&entry->MessageAddressHigh, 0);
            Mmio.WriteUInt32(&entry->MessageData, vector);
            Mmio.WriteUInt32(&entry->VectorControl, 0);

            headerWord = device->Address.ReadConfiguration32(capOffset);
            control = (headerWord >> 16) | MsixControlEnable;
            control &= ~MsixControlFunctionMask;
            device->Address.WriteConfiguration32(capOffset, (headerWord & 0xFFFF) | (control << 16));
        }

        device->Address.WriteConfiguration32(PciConfigurationRegister.CommandStatus, command | (uint)PciCommandFlags.InterruptDisable);
        return succeeded;
    }

    private static void DisableMsixLocked(PciDevice* device)
    {
        if (device->IsMsixEnabled && !device->MsixTableAlias.IsZero)
        {
            uint capOffset = device->MsixCapabilityOffset;
            uint command = device->Address.ReadConfiguration32(PciConfigurationRegister.CommandStatus) & 0xFFFF;

            device->Address.WriteConfiguration32(
                PciConfigurationRegister.CommandStatus,
                command | (uint)(PciCommandFlags.MemorySpace | PciCommandFlags.InterruptDisable));

            MaskAllMsixEntries(device);

            uint headerWord = device->Address.ReadConfiguration32(capOffset);
            uint control = (headerWord >> 16) & ~(MsixControlEnable | MsixControlFunctionMask);
            device->Address.WriteConfiguration32(capOffset, (headerWord & 0xFFFF) | (control << 16));
            device->Address.WriteConfiguration32(PciConfigurationRegister.CommandStatus, command | (uint)PciCommandFlags.InterruptDisable);
        }

        device->IsMsixEnabled = false;
        for (uint i = 0; i < device->BoundIrqCount; i++)
        {
            InterruptObject.FromVector(device->BoundIrqVectors[i])->Release();
        }
        device->BoundIrqCount = 0;
    }

    // ------------------------------------------------------------ Ring Operations

    public static int List(Process* process, ulong index, VirtualAddress userRecordAddress)
    {
        if (!process->IsTrusted)
        {
            return (int)KernelResult.NoCapability;
        }

        if (index >= s_deviceCount)
        {
            return 0;
        }

        if (!UserMemory.IsWritable(process->PageMapAddress, userRecordAddress, (ulong)sizeof(DeviceListRecord)))
        {
            return (int)KernelResult.Fault;
        }

        PciDevice* device = s_devices + index;
        DeviceListRecord record = default;
        record.Location = device->Address.Packed;
        record.ClassCode = device->ClassCode;
        record.PciId = device->VendorDeviceId;

        using (Locks.DeviceTable.Enter())
        {
            record.State = GetStateLocked(device);
        }

        return UserMemory.CopyToUser(process->PageMapAddress, userRecordAddress, &record, (ulong)sizeof(DeviceListRecord))
            ? 1
            : (int)KernelResult.Fault;
    }

    public static int Open(Process* process, ulong classCodeFilter, ulong matchIndex, ulong flags)
    {
        if (!process->IsTrusted) return (int)KernelResult.NoCapability;
        if (!process->Handles.IsInitialized || flags != 0) return (int)KernelResult.Invalid;

        if (!process->Handles.TryAllocateSlot(out int slot))
        {
            return (int)KernelResult.Busy;
        }

        using (Locks.DeviceTable.Enter())
        {
            ulong matchCount = 0;
            for (uint i = 0; i < s_deviceCount; i++)
            {
                PciDevice* device = s_devices + i;
                if (classCodeFilter != 0xFFFFFFFFu && device->ClassCode != (uint)classCodeFilter)
                {
                    continue;
                }

                if (matchCount++ != matchIndex)
                {
                    continue;
                }

                if (GetStateLocked(device) != DeviceState.Free)
                {
                    return (int)KernelResult.Busy;
                }

                if (!device->IsSized)
                {
                    ProbeBarsAndMsixLocked(device);
                }

                device->IsClaimed = true;
                device->RefCount = 1;
                device->PinCount = 0;

                process->Handles[slot] = Handle.CreateDevice(
                    device,
                    HandleRights.Map | HandleRights.Dma | HandleRights.Irq | HandleRights.Control | HandleRights.Transfer);
                return slot;
            }

            return (int)KernelResult.NotFound;
        }
    }

    public static KernelResult GetInfo(Process* process, ulong deviceSlot, VirtualAddress userInfoAddress)
    {
        if (!process->Handles.TryGet(deviceSlot, HandleKind.Device, HandleRights.Map, out Handle* deviceHandle, out KernelResult error))
        {
            return error;
        }

        if (!UserMemory.IsWritable(process->PageMapAddress, userInfoAddress, (ulong)sizeof(DeviceInfoRecord)))
        {
            return KernelResult.Fault;
        }

        PciDevice* device = deviceHandle->AsDevice();
        DeviceInfoRecord info = default;
        info.Location = device->Address.Packed;
        info.ClassCode = device->ClassCode;
        info.PciId = device->VendorDeviceId;

        for (int i = 0; i < PciDevice.BarCount; i++)
        {
            info.BarPhysical[i] = device->BarPhysicalAddresses[i];
            info.BarSize[i] = device->BarSizes[i];
        }

        return UserMemory.CopyToUser(process->PageMapAddress, userInfoAddress, &info, (ulong)sizeof(DeviceInfoRecord))
            ? KernelResult.Ok
            : KernelResult.Fault;
    }

    public static KernelResult ReadConfig(Process* process, ulong deviceSlot, ulong offset, VirtualAddress userValueAddress)
    {
        if (!process->Handles.TryGet(deviceSlot, HandleKind.Device, HandleRights.Map, out Handle* deviceHandle, out KernelResult error))
        {
            return error;
        }

        if (offset >= 256 || (offset & 3) != 0) return KernelResult.OutOfRange;
        if (!UserMemory.IsWritable(process->PageMapAddress, userValueAddress, 4)) return KernelResult.Fault;

        PciDevice* device = deviceHandle->AsDevice();
        uint value;
        using (Locks.DeviceTable.Enter())
        {
            value = device->Address.ReadConfiguration32((uint)offset);
        }

        return UserMemory.CopyToUser(process->PageMapAddress, userValueAddress, &value, 4)
            ? KernelResult.Ok
            : KernelResult.Fault;
    }

    public static int OpenBar(Process* process, ulong deviceSlot, ulong barIndex)
    {
        if (!process->Handles.IsInitialized) return (int)KernelResult.Invalid;

        if (!process->Handles.TryGet(deviceSlot, HandleKind.Device, HandleRights.Map, out Handle* deviceHandle, out KernelResult error))
        {
            return (int)error;
        }

        if (barIndex >= PciDevice.BarCount) return (int)KernelResult.OutOfRange;

        PciDevice* device = deviceHandle->AsDevice();
        ulong physicalBase = device->BarPhysicalAddresses[barIndex];
        ulong barSize = device->BarSizes[barIndex];

        if (physicalBase == 0 || barSize == 0) return (int)KernelResult.NotFound;
        if (barSize < PhysicalMemoryAllocator.PageSize || (physicalBase & 0xFFF) != 0) return (int)KernelResult.OutOfRange;

        ulong pageCount = (barSize + 4095) >> 12;
        if (pageCount > MemoryObject.MaxPagesPerObject) return (int)KernelResult.TooBig;

        if (!process->Handles.TryAllocateSlot(out int slot)) return (int)KernelResult.Busy;
        if (!KernelHeap.TryAllocateZeroed(out MemoryObject* barObject)) return (int)KernelResult.OutOfMemory;
        if (!KernelHeap.TryAllocate(pageCount, out barObject->Frames))
        {
            KernelHeap.Free(barObject);
            return (int)KernelResult.OutOfMemory;
        }

        ulong tableBytes = (ulong)device->MsixVectorCount * (ulong)sizeof(MsixTableEntry);
        ulong pbaBytes = (((ulong)device->MsixVectorCount + 63) / 64) * 8;

        for (ulong i = 0; i < pageCount; i++)
        {
            ulong pageOffset = i * PhysicalMemoryAllocator.PageSize;
            bool overlapsMsix = device->MsixVectorCount != 0 &&
                ((barIndex == device->MsixTableBar && PageOverlapsRange(pageOffset, device->MsixTableOffset, tableBytes)) ||
                 (barIndex == device->MsixPbaBar && PageOverlapsRange(pageOffset, device->MsixPbaOffset, pbaBytes)));

            barObject->Frames[i] = overlapsMsix ? 0UL : physicalBase + pageOffset;
        }

        barObject->PageCount = (uint)pageCount;
        barObject->RefCount = 1;
        barObject->IsMmio = true;
        barObject->OwnerDevice = device;

        using (Locks.DeviceTable.Enter())
        {
            device->RefCount++;
        }

        process->Handles[slot] = Handle.CreateMemory(
            barObject,
            HandleRights.Read | HandleRights.Write | HandleRights.Map); // No Transfer: BAR cannot outlive Device
        return slot;
    }

    public static KernelResult Control(Process* process, ulong deviceSlot, ulong rawFlags)
    {
        if (!process->Handles.TryGet(deviceSlot, HandleKind.Device, HandleRights.Control, out Handle* deviceHandle, out KernelResult error))
        {
            return error;
        }

        const ulong AllowedMask = (ulong)(DeviceControlFlags.MemoryDecode | DeviceControlFlags.BusMaster);
        if ((rawFlags & ~AllowedMask) != 0) return KernelResult.Invalid;

        var flags = (DeviceControlFlags)rawFlags;
        PciDevice* device = deviceHandle->AsDevice();

        using (Locks.DeviceTable.Enter())
        {
            uint command = device->Address.ReadConfiguration32(PciConfigurationRegister.CommandStatus) & 0xFFFF;
            command &= ~(uint)(PciCommandFlags.MemorySpace | PciCommandFlags.BusMaster);
            command |= (uint)PciCommandFlags.InterruptDisable;

            if ((flags & DeviceControlFlags.MemoryDecode) != 0) command |= (uint)PciCommandFlags.MemorySpace;
            if ((flags & DeviceControlFlags.BusMaster) != 0) command |= (uint)PciCommandFlags.BusMaster;

            device->Address.WriteConfiguration32(PciConfigurationRegister.CommandStatus, command);
        }

        return KernelResult.Ok;
    }

    public static int BindIrq(Process* process, ulong deviceSlot, ulong entryIndex)
    {
        if (!process->Handles.IsInitialized) return (int)KernelResult.Invalid;

        if (!process->Handles.TryGet(deviceSlot, HandleKind.Device, HandleRights.Irq, out Handle* deviceHandle, out KernelResult error))
        {
            return (int)error;
        }

        if (entryIndex > MaxMsixTableIndex) return (int)KernelResult.OutOfRange;
        if (!process->Handles.TryAllocateSlot(out int slot)) return (int)KernelResult.Busy;

        PciDevice* device = deviceHandle->AsDevice();
        using (Locks.DeviceTable.Enter())
        {
            if (!LocalApic.IsActive || !Scheduler.IsReady || device->MsixVectorCount == 0)
            {
                return (int)KernelResult.NotFound;
            }

            if (entryIndex >= device->MsixVectorCount) return (int)KernelResult.OutOfRange;
            if (device->BoundIrqCount >= PciDevice.MaxBoundIrqs) return (int)KernelResult.Full;

            uint entry = (uint)entryIndex;
            for (uint i = 0; i < device->BoundIrqCount; i++)
            {
                if (device->BoundIrqEntries[i] == entry) return (int)KernelResult.Busy;
            }

            InterruptObject* binding = InterruptObject.Allocate(device, entry);
            if (binding == null) return (int)KernelResult.Full;

            if (!ProgramMsixEntryLocked(device, entry, binding->Vector))
            {
                binding->Release();
                return (int)KernelResult.IoError;
            }

            device->BoundIrqEntries[device->BoundIrqCount] = entry;
            device->BoundIrqVectors[device->BoundIrqCount] = binding->Vector;
            device->BoundIrqCount++;

            process->Handles[slot] = Handle.CreateIrq(binding, binding->Generation, HandleRights.Wait | HandleRights.Irq);
            return slot;
        }
    }

    public static int MapDma(
        Process* process,
        ulong deviceSlot,
        ulong memorySlot,
        VirtualAddress userFrameArrayAddress,
        ulong arrayCapacity)
    {
        if (!process->Handles.IsInitialized) return (int)KernelResult.Invalid;

        if (!TryGetDmaArguments(process, deviceSlot, memorySlot, out PciDevice* device, out MemoryObject* memory, out KernelResult error))
        {
            return (int)error;
        }

        ulong copyCount = arrayCapacity < memory->PageCount ? arrayCapacity : memory->PageCount;
        if (copyCount != 0 && !UserMemory.IsWritable(process->PageMapAddress, userFrameArrayAddress, copyCount * sizeof(ulong)))
        {
            return (int)KernelResult.Fault;
        }

        using (Locks.DeviceTable.Enter())
        {
            if (!device->IsPinned(memory))
            {
                if (!device->AddPin(memory)) return (int)KernelResult.Full;
                Processor.Xadd(&memory->RefCount, 1u);
            }
        }

        if (copyCount != 0 &&
            !UserMemory.CopyToUser(process->PageMapAddress, userFrameArrayAddress, memory->Frames, copyCount * sizeof(ulong)))
        {
            return (int)KernelResult.Fault;
        }

        return (int)memory->PageCount;
    }

    public static KernelResult UnmapDma(Process* process, ulong deviceSlot, ulong memorySlot)
    {
        if (!process->Handles.IsInitialized) return KernelResult.Invalid;

        if (!TryGetDmaArguments(process, deviceSlot, memorySlot, out PciDevice* device, out MemoryObject* memory, out KernelResult error))
        {
            return error;
        }

        bool removed;
        using (Locks.DeviceTable.Enter())
        {
            removed = device->RemovePin(memory);
        }

        if (!removed) return KernelResult.NotFound;

        memory->Release();
        return KernelResult.Ok;
    }

    private static bool TryGetDmaArguments(
        Process* process,
        ulong deviceSlot,
        ulong memorySlot,
        out PciDevice* device,
        out MemoryObject* memory,
        out KernelResult error)
    {
        device = null;
        memory = null;

        if (!process->Handles.TryGet(deviceSlot, HandleKind.Device, HandleRights.Dma, out Handle* deviceHandle, out error))
        {
            return false;
        }

        if (!process->Handles.TryGet(memorySlot, HandleKind.Memory, HandleRights.Read | HandleRights.Write, out Handle* memHandle, out error))
        {
            return false;
        }

        MemoryObject* candidate = memHandle->AsMemory();
        if (candidate->IsMmio || candidate->IsSurface)
        {
            error = KernelResult.Invalid;
            return false;
        }

        device = deviceHandle->AsDevice();
        memory = candidate;
        return true;
    }
}
