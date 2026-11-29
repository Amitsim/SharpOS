// Virtio 1.x (modern PCI transport) network driver: split virtqueues, MSI-X completion, zero-copy client slots.
//
// Buffer model: a client-provided memory object is cut into 2 KiB slots (two per page). The first half are RX
// slots, the second half TX slots. Every slot owns two statically chained descriptors (2*i, 2*i+1):
//   RX: [12-byte virtio-net header (driver-owned pool, device-writable)] -> [slot, 2048 bytes, device-writable]
//   TX: [12-byte zero header (driver-owned pool)]                         -> [slot, frame length]
//
// Interrupts: table entry 0 = both queues, entry 1 = configuration change (link status). They are bound once in
// Initialize and survive Reset, because the kernel keeps the binding for the lifetime of the Device handle.

using SharpKernel.Abi;

namespace SharpOS;

internal enum VirtioDeviceStatus : byte
{
    Reset = 0,
    Acknowledge = 1,
    Driver = 2,
    DriverOk = 4,
    FeaturesOk = 8,
}

internal enum VirtioNetFeatures : ulong
{
    None = 0,
    Mac = 1UL << 5,
    Status = 1UL << 16,
    Version1 = 1UL << 32,
}

internal enum VirtQueueDescriptorFlags : ushort
{
    None = 0,
    Next = 1,
    Write = 2,
}

public unsafe struct VirtQueue
{
    public DmaBuffer Memory;
    public byte* Desc;
    public byte* Avail;
    public byte* Used;
    public ulong DescBus, AvailBus, UsedBus;
    public ushort* Notify;
    public uint Size;
    public uint Id;
    public ushort AvailIndex;
    public ushort LastUsedIndex;
}

public unsafe struct VirtioNet
{
    public const uint SlotSize = 2048;
    public const uint HeaderLength = 12;
    public const uint MinFrameLength = 14;
    public const uint MaxFrameLength = 1514;
    public const uint MaxBufferPages = 64;        // => at most 64 RX + 64 TX slots

    private const uint MaxQueueSize = 256;
    private const uint TimeoutMs = 1000;
    private const ushort NoVector = 0xFFFF;

    private const uint CfgDeviceFeatureSelect = 0x00;
    private const uint CfgDeviceFeature = 0x04;
    private const uint CfgDriverFeatureSelect = 0x08;
    private const uint CfgDriverFeature = 0x0C;
    private const uint CfgMsixConfig = 0x10;
    private const uint CfgNumQueues = 0x12;
    private const uint CfgStatus = 0x14;
    private const uint CfgQueueSelect = 0x16;
    private const uint CfgQueueSize = 0x18;
    private const uint CfgQueueMsixVector = 0x1A;
    private const uint CfgQueueEnable = 0x1C;
    private const uint CfgQueueNotifyOff = 0x1E;
    private const uint CfgQueueDesc = 0x20;
    private const uint CfgQueueDriver = 0x28;
    private const uint CfgQueueDevice = 0x30;

    public int DeviceHandle;
    public int IrqHandle;          // queue interrupt, -1 = polled
    public int ConfigIrqHandle;    // config-change interrupt, -1 = none
    public byte* Common, NotifyBase, DeviceCfg;
    public uint NotifyMultiplier, NotifyLength;
    public ulong Features;
    public bool HasLinkStatus;
    public fixed byte Mac[6];

    public VirtQueue Rx, Tx;
    public DmaBuffer HeaderPool;
    public bool HasAttachedBuffers;
    public uint RxSlots, TxSlots;

    public readonly bool IsLinkUp => !HasLinkStatus || (Read16(DeviceCfg, 6) & 1) != 0;

    // ------------------------------------------------------------ Register helpers (natural-width accesses)

    private static byte Read8(byte* b, uint o) { Syscall.MemoryBarrier(); return *(b + o); }
    private static ushort Read16(byte* b, uint o) { Syscall.MemoryBarrier(); return *(ushort*)(b + o); }
    private static uint Read32(byte* b, uint o) { Syscall.MemoryBarrier(); return *(uint*)(b + o); }
    private static void Write8(byte* b, uint o, byte v) { *(b + o) = v; Syscall.MemoryBarrier(); }
    private static void Write16(byte* b, uint o, ushort v) { *(ushort*)(b + o) = v; Syscall.MemoryBarrier(); }
    private static void Write32(byte* b, uint o, uint v) { *(uint*)(b + o) = v; Syscall.MemoryBarrier(); }

    private static void Write64(byte* b, uint o, ulong v)
    {
        Write32(b, o, (uint)v);
        Write32(b, o + 4, (uint)(v >> 32));
    }

    // ------------------------------------------------------------ Initialization & Lifecycle

    public static KernelResult Initialize(out VirtioNet net, int deviceHandle, bool allowInterrupts)
    {
        net = default;
        net.DeviceHandle = deviceHandle;
        net.IrqHandle = -1;
        net.ConfigIrqHandle = -1;

        DeviceInfoRecord info = default;
        int rc = Syscall.GetDeviceInfo(deviceHandle, &info);
        if (rc < 0) return (KernelResult)rc;

        uint pciId = (uint)info.PciId;
        uint vendor = pciId & 0xFFFF;
        uint deviceId = pciId >> 16;
        if (vendor != 0x1AF4 || (deviceId != 0x1041 && deviceId != 0x1000))
        {
            return KernelResult.Unsupported;
        }

        rc = Syscall.SetDeviceControl(deviceHandle, DeviceControlFlags.MemoryDecode | DeviceControlFlags.BusMaster);
        if (rc < 0) return (KernelResult)rc;

        fixed (VirtioNet* n = &net)
        {
            ulong* mappedBars = stackalloc ulong[6];
            for (int i = 0; i < 6; i++) mappedBars[i] = 0;

            KernelResult capResult = FindCapabilities(n, &info, mappedBars);
            if (capResult != KernelResult.Ok) return capResult;

            if (allowInterrupts)
            {
                int irq = Syscall.BindInterrupt(deviceHandle, 0);
                if (irq >= 0) n->IrqHandle = irq;

                int configIrq = Syscall.BindInterrupt(deviceHandle, 1);
                if (configIrq >= 0) n->ConfigIrqHandle = configIrq;
            }

            return Setup(n);
        }
    }

    /// <summary>Full device (re)initialization: reset, feature negotiation, queues, vectors, DRIVER_OK.</summary>
    private static KernelResult Setup(VirtioNet* n)
    {
        byte* c = n->Common;

        Write8(c, CfgStatus, (byte)VirtioDeviceStatus.Reset);
        if (!WaitStatus(c, (byte)VirtioDeviceStatus.Reset)) return KernelResult.Timeout;
        Write8(c, CfgStatus, (byte)VirtioDeviceStatus.Acknowledge);
        Write8(c, CfgStatus, (byte)(VirtioDeviceStatus.Acknowledge | VirtioDeviceStatus.Driver));

        Write32(c, CfgDeviceFeatureSelect, 0);
        ulong offeredRaw = Read32(c, CfgDeviceFeature);
        Write32(c, CfgDeviceFeatureSelect, 1);
        offeredRaw |= (ulong)Read32(c, CfgDeviceFeature) << 32;
        var offered = (VirtioNetFeatures)offeredRaw;

        if ((offered & (VirtioNetFeatures.Version1 | VirtioNetFeatures.Mac)) != (VirtioNetFeatures.Version1 | VirtioNetFeatures.Mac))
        {
            return KernelResult.Unsupported;
        }

        var accepted = VirtioNetFeatures.Version1 | VirtioNetFeatures.Mac | (offered & VirtioNetFeatures.Status);
        Write32(c, CfgDriverFeatureSelect, 0);
        Write32(c, CfgDriverFeature, (uint)(ulong)accepted);
        Write32(c, CfgDriverFeatureSelect, 1);
        Write32(c, CfgDriverFeature, (uint)((ulong)accepted >> 32));

        var featuresOk = VirtioDeviceStatus.Acknowledge | VirtioDeviceStatus.Driver | VirtioDeviceStatus.FeaturesOk;
        Write8(c, CfgStatus, (byte)featuresOk);
        if ((Read8(c, CfgStatus) & (byte)VirtioDeviceStatus.FeaturesOk) == 0) return KernelResult.Unsupported;

        n->Features = (ulong)accepted;
        n->HasLinkStatus = (accepted & VirtioNetFeatures.Status) != 0;
        for (uint i = 0; i < 6; i++) n->Mac[i] = Read8(n->DeviceCfg, i);

        if (Read16(c, CfgNumQueues) < 2) return KernelResult.Unsupported;

        int headerRc = DmaBuffer.Allocate(n->DeviceHandle, 1, out n->HeaderPool);
        if (headerRc < 0) return (KernelResult)headerRc;

        KernelResult rc = AllocateQueue(n, &n->Rx, 0);
        if (rc != KernelResult.Ok) return rc;
        rc = AllocateQueue(n, &n->Tx, 1);
        if (rc != KernelResult.Ok) return rc;

        // Config-change vector (entry 1). The spec requires reading the value back.
        ushort configVector = n->ConfigIrqHandle >= 0 ? (ushort)1 : NoVector;
        Write16(c, CfgMsixConfig, configVector);
        if (configVector != NoVector && Read16(c, CfgMsixConfig) != configVector)
        {
            Write16(c, CfgMsixConfig, NoVector);
            Syscall.Close(n->ConfigIrqHandle);
            n->ConfigIrqHandle = -1;
        }

        // Queue vector (entry 0); fall back to polling if the device rejects it.
        ushort queueVector = n->IrqHandle >= 0 ? (ushort)0 : NoVector;
        if (!AssignVectors(n, queueVector))
        {
            AssignVectors(n, NoVector);
            if (n->IrqHandle >= 0)
            {
                Syscall.Close(n->IrqHandle);
                n->IrqHandle = -1;
            }
        }

        rc = EnableQueue(n, &n->Rx);
        if (rc != KernelResult.Ok) return rc;
        rc = EnableQueue(n, &n->Tx);
        if (rc != KernelResult.Ok) return rc;

        n->HasAttachedBuffers = false;
        n->RxSlots = 0;
        n->TxSlots = 0;
        Write8(c, CfgStatus, (byte)(featuresOk | VirtioDeviceStatus.DriverOk));
        return KernelResult.Ok;
    }

    /// <summary>
    /// Resets the device (stopping all DMA), drops the buffer attachment, and brings the device back up with empty
    /// queues. Call this before unpinning client memory. Interrupt bindings are kept.
    /// </summary>
    public KernelResult Reset()
    {
        fixed (VirtioNet* n = &this)
        {
            Write8(n->Common, CfgStatus, (byte)VirtioDeviceStatus.Reset);
            if (!WaitStatus(n->Common, (byte)VirtioDeviceStatus.Reset)) return KernelResult.Timeout;

            n->HasAttachedBuffers = false;
            n->RxSlots = 0;
            n->TxSlots = 0;
            DmaBuffer.Free(n->DeviceHandle, ref n->Rx.Memory);
            DmaBuffer.Free(n->DeviceHandle, ref n->Tx.Memory);
            DmaBuffer.Free(n->DeviceHandle, ref n->HeaderPool);
            n->Rx = default;
            n->Tx = default;
            return Setup(n);
        }
    }

    public void Dispose()
    {
        fixed (VirtioNet* n = &this)
        {
            if (n->Common != null)
            {
                Write8(n->Common, CfgStatus, (byte)VirtioDeviceStatus.Reset);
                WaitStatus(n->Common, (byte)VirtioDeviceStatus.Reset);
            }

            if (n->IrqHandle >= 0) { Syscall.Close(n->IrqHandle); n->IrqHandle = -1; }
            if (n->ConfigIrqHandle >= 0) { Syscall.Close(n->ConfigIrqHandle); n->ConfigIrqHandle = -1; }

            n->HasAttachedBuffers = false;
            DmaBuffer.Free(n->DeviceHandle, ref n->Rx.Memory);
            DmaBuffer.Free(n->DeviceHandle, ref n->Tx.Memory);
            DmaBuffer.Free(n->DeviceHandle, ref n->HeaderPool);
        }
    }

    public void CopyMac(byte* destination)
    {
        fixed (byte* mac = Mac)
        {
            for (int i = 0; i < 6; i++) destination[i] = mac[i];
        }
    }

    // ------------------------------------------------------------ Data path

    public KernelResult AttachBuffers(ulong* frames, uint pageCount)
    {
        fixed (VirtioNet* n = &this)
        {
            if (n->HasAttachedBuffers) return KernelResult.Busy;
            if (pageCount == 0 || pageCount > MaxBufferPages) return KernelResult.OutOfRange;

            uint rxSlots = pageCount;
            uint txSlots = pageCount;
            if (rxSlots > n->Rx.Size / 2) rxSlots = n->Rx.Size / 2;
            if (txSlots > n->Tx.Size / 2) txSlots = n->Tx.Size / 2;

            ulong headerBus = n->HeaderPool.PhysicalAddress;

            for (uint i = 0; i < rxSlots; i++)
            {
                SetDescriptor(&n->Rx, 2 * i, headerBus + i * 16, HeaderLength, VirtQueueDescriptorFlags.Next | VirtQueueDescriptorFlags.Write, (ushort)(2 * i + 1));
                SetDescriptor(&n->Rx, 2 * i + 1, SlotBus(frames, i), SlotSize, VirtQueueDescriptorFlags.Write, 0);
                Post(&n->Rx, 2 * i);
            }

            for (uint j = 0; j < txSlots; j++)
            {
                SetDescriptor(&n->Tx, 2 * j, headerBus + 2048, HeaderLength, VirtQueueDescriptorFlags.Next, (ushort)(2 * j + 1));
                SetDescriptor(&n->Tx, 2 * j + 1, SlotBus(frames, rxSlots + j), 0, VirtQueueDescriptorFlags.None, 0);
            }

            n->RxSlots = rxSlots;
            n->TxSlots = txSlots;
            n->HasAttachedBuffers = true;
            Kick(&n->Rx);
            return KernelResult.Ok;
        }
    }

    public KernelResult Transmit(uint slot, uint length)
    {
        fixed (VirtioNet* n = &this)
        {
            if (!n->HasAttachedBuffers) return KernelResult.Invalid;
            if (slot < n->RxSlots || slot >= n->RxSlots + n->TxSlots) return KernelResult.OutOfRange;
            if (length < MinFrameLength || length > MaxFrameLength) return KernelResult.OutOfRange;

            uint local = slot - n->RxSlots;
            *(uint*)(n->Tx.Desc + (2 * local + 1) * 16 + 8) = length;
            Post(&n->Tx, 2 * local);
            Kick(&n->Tx);
            return KernelResult.Ok;
        }
    }

    public bool TryReapTransmit(out uint slot)
    {
        fixed (VirtioNet* n = &this)
        {
            if (PopUsed(&n->Tx, out uint head, out _))
            {
                slot = n->RxSlots + head / 2;
                return true;
            }
        }

        slot = 0;
        return false;
    }

    public bool TryReceive(out uint slot, out uint length)
    {
        fixed (VirtioNet* n = &this)
        {
            if (PopUsed(&n->Rx, out uint head, out uint total))
            {
                slot = head / 2;
                length = total > HeaderLength ? total - HeaderLength : 0;
                if (length > SlotSize) length = SlotSize;
                return true;
            }
        }

        slot = 0;
        length = 0;
        return false;
    }

    /// <summary>Hands an RX slot back to the device without notifying it (call <see cref="KickReceive"/> afterwards).</summary>
    public void PostReceive(uint slot)
    {
        fixed (VirtioNet* n = &this)
        {
            Post(&n->Rx, 2 * slot);
        }
    }

    public void KickReceive()
    {
        fixed (VirtioNet* n = &this)
        {
            Kick(&n->Rx);
        }
    }

    // ------------------------------------------------------------ Private helpers

    private static bool WaitStatus(byte* common, byte expected)
    {
        Deadline deadline = Deadline.AfterMilliseconds(TimeoutMs);
        while (Read8(common, CfgStatus) != expected)
        {
            if (deadline.IsExpired) return false;
        }
        return true;
    }

    private static bool ReadConfig(int deviceHandle, uint offset, out uint value)
    {
        uint v = 0;
        int rc = Syscall.GetDeviceConfig(deviceHandle, offset, &v);
        value = v;
        return rc >= 0;
    }

    private static byte* MapBar(int deviceHandle, DeviceInfoRecord* info, ulong* mapped, uint bar)
    {
        if (bar >= 6 || info->BarPhysical[bar] == 0) return null;
        if (mapped[bar] != 0) return (byte*)mapped[bar];

        int barHandle = Syscall.OpenDeviceBar(deviceHandle, (int)bar);
        if (barHandle < 0) return null;

        ulong va = MemoryLayout.MapRangeStart + ((ulong)bar << 28);
        if (Syscall.MapMemory(barHandle, va, writable: true) < 0) return null;

        mapped[bar] = va;
        return (byte*)va;
    }

    private static KernelResult FindCapabilities(VirtioNet* n, DeviceInfoRecord* info, ulong* mapped)
    {
        if (!ReadConfig(n->DeviceHandle, 0x04, out uint statusWord) || ((statusWord >> 16) & 0x10) == 0)
        {
            return KernelResult.Unsupported;
        }

        if (!ReadConfig(n->DeviceHandle, 0x34, out uint pointerWord)) return KernelResult.DeviceError;
        uint pointer = pointerWord & 0xFC;

        for (int guard = 0; guard < 48 && pointer >= 0x40; guard++)
        {
            if (!ReadConfig(n->DeviceHandle, pointer, out uint header)) break;

            uint id = header & 0xFF;
            uint next = (header >> 8) & 0xFC;

            if (id == 0x09)
            {
                uint capLength = (header >> 16) & 0xFF;
                uint type = header >> 24;

                if (capLength >= 16 &&
                    ReadConfig(n->DeviceHandle, pointer + 4, out uint w1) &&
                    ReadConfig(n->DeviceHandle, pointer + 8, out uint offset) &&
                    ReadConfig(n->DeviceHandle, pointer + 12, out uint length))
                {
                    uint bar = w1 & 0xFF;
                    if (bar < 6 && (ulong)offset + length <= info->BarSize[bar])
                    {
                        if (type == 1 && n->Common == null && length >= 0x38)
                        {
                            byte* b = MapBar(n->DeviceHandle, info, mapped, bar);
                            if (b != null) n->Common = b + offset;
                        }
                        else if (type == 2 && n->NotifyBase == null && capLength >= 20 && length >= 2 &&
                                 ReadConfig(n->DeviceHandle, pointer + 16, out uint multiplier))
                        {
                            byte* b = MapBar(n->DeviceHandle, info, mapped, bar);
                            if (b != null)
                            {
                                n->NotifyBase = b + offset;
                                n->NotifyMultiplier = multiplier;
                                n->NotifyLength = length;
                            }
                        }
                        else if (type == 4 && n->DeviceCfg == null && length >= 8)
                        {
                            byte* b = MapBar(n->DeviceHandle, info, mapped, bar);
                            if (b != null) n->DeviceCfg = b + offset;
                        }
                    }
                }
            }

            pointer = next;
        }

        return n->Common != null && n->NotifyBase != null && n->DeviceCfg != null
            ? KernelResult.Ok
            : KernelResult.Unsupported;
    }

    private static KernelResult AllocateQueue(VirtioNet* n, VirtQueue* q, uint index)
    {
        byte* c = n->Common;
        Write16(c, CfgQueueSelect, (ushort)index);

        uint size = Read16(c, CfgQueueSize);
        if (size < 2) return KernelResult.Unsupported;
        if (size > MaxQueueSize) size = MaxQueueSize;
        Write16(c, CfgQueueSize, (ushort)size);

        uint availOffset = size * 16;
        uint usedOffset = (availOffset + 6 + 2 * size + 4095) & ~4095u;
        uint totalBytes = usedOffset + 6 + 8 * size;

        int rc = DmaBuffer.Allocate(n->DeviceHandle, (totalBytes + 4095) / 4096, out q->Memory);
        if (rc < 0) return (KernelResult)rc;

        q->Size = size;
        q->Id = index;
        q->AvailIndex = 0;
        q->LastUsedIndex = 0;
        q->Desc = q->Memory.VirtualAddress;
        q->Avail = q->Memory.VirtualAddress + availOffset;
        q->Used = q->Memory.VirtualAddress + usedOffset;
        q->DescBus = q->Memory.PhysicalAddress;
        q->AvailBus = q->DescBus + availOffset;
        q->UsedBus = q->DescBus + usedOffset;
        return KernelResult.Ok;
    }

    private static bool AssignVectors(VirtioNet* n, ushort vector)
    {
        byte* c = n->Common;
        for (uint i = 0; i < 2; i++)
        {
            Write16(c, CfgQueueSelect, (ushort)i);
            Write16(c, CfgQueueMsixVector, vector);
            if (vector != NoVector && Read16(c, CfgQueueMsixVector) != vector) return false;
        }
        return true;
    }

    private static KernelResult EnableQueue(VirtioNet* n, VirtQueue* q)
    {
        byte* c = n->Common;
        Write16(c, CfgQueueSelect, (ushort)q->Id);
        Write64(c, CfgQueueDesc, q->DescBus);
        Write64(c, CfgQueueDriver, q->AvailBus);
        Write64(c, CfgQueueDevice, q->UsedBus);

        ulong notifyOffset = (ulong)Read16(c, CfgQueueNotifyOff) * n->NotifyMultiplier;
        if (notifyOffset + 2 > n->NotifyLength) return KernelResult.DeviceError;
        q->Notify = (ushort*)(n->NotifyBase + notifyOffset);

        Write16(c, CfgQueueEnable, 1);
        return KernelResult.Ok;
    }

    private static ulong SlotBus(ulong* frames, uint slot) =>
        frames[slot >> 1] + (ulong)(slot & 1) * SlotSize;

    private static void SetDescriptor(VirtQueue* q, uint index, ulong address, uint length, VirtQueueDescriptorFlags flags, ushort next)
    {
        uint* d = (uint*)(q->Desc + index * 16);
        d[0] = (uint)address;
        d[1] = (uint)(address >> 32);
        d[2] = length;
        d[3] = (uint)(ushort)flags | ((uint)next << 16);
    }

    private static void Post(VirtQueue* q, uint head)
    {
        ushort* ring = (ushort*)(q->Avail + 4);
        ring[q->AvailIndex & (q->Size - 1)] = (ushort)head;
        Syscall.MemoryBarrier();
        q->AvailIndex++;
        *(ushort*)(q->Avail + 2) = q->AvailIndex;
        Syscall.MemoryBarrier();
    }

    private static void Kick(VirtQueue* q)
    {
        *q->Notify = (ushort)q->Id;
        Syscall.MemoryBarrier();
    }

    private static bool PopUsed(VirtQueue* q, out uint head, out uint length)
    {
        Syscall.MemoryBarrier();
        if (*(ushort*)(q->Used + 2) == q->LastUsedIndex)
        {
            head = 0;
            length = 0;
            return false;
        }

        Syscall.MemoryBarrier();
        uint* element = (uint*)(q->Used + 4 + (uint)(q->LastUsedIndex & (q->Size - 1)) * 8);
        head = element[0];
        length = element[1];
        q->LastUsedIndex++;
        return true;
    }
}
