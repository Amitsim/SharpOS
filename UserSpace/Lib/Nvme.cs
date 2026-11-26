// Asynchronous NVMe controller driver with MSI-X interrupt completion and queue depth management.

using SharpKernel.Abi;

namespace UserSpace;

public unsafe struct NvmeQueue
{
    public byte* Sq, Cq;
    public ulong SqBus, CqBus;
    public uint Size, Tail, Head, Phase, Id;
    public MmioRegister32 SqDb, CqDb;
}

public unsafe struct Nvme
{
    public const uint MaxSlots = 32;
    private const uint QueueDepth = 64;
    private const uint CommandTimeoutMs = 2000;

    private const uint PageAdminSq = 0;
    private const uint PageAdminCq = 1;
    private const uint PageIoSq = 2;
    private const uint PageIoCq = 3;
    private const uint PageScratch = 4;
    private const uint PagePrpList = 5;
    private const uint SlabPages = PagePrpList + MaxSlots;

    public int DeviceHandle;
    public byte* Registers;
    public uint DoorbellStride;
    public uint MaxQueueEntriesSupported;
    public uint TimeoutMilliseconds;
    public uint Version;
    public uint MaxDataTransferSize;
    public uint NamespaceId;
    public uint BlockSize;
    public ulong BlockCount;
    public DmaBuffer SlabMemory;
    public NvmeQueue AdminQueue;
    public NvmeQueue IoQueue;
    public uint NextAdminCommandId;
    public uint LastCompletionStatus;

    public int IrqHandle;
    public uint Depth;
    public uint InflightCount;
    public uint PeakInflight;
    public uint Sequence;
    public ulong InterruptWakeups;

    public fixed uint RequestState[32]; // 0 free, 1 inflight, 2 completed
    public fixed uint RequestCid[32];
    public fixed uint RequestStatus[32];

    public fixed byte Model[41];
    public fixed byte Serial[21];
    public fixed byte Firmware[9];

    public static int Initialize(out Nvme ctl, int deviceHandle)
    {
        ctl = default;
        ctl.DeviceHandle = deviceHandle;
        ctl.IrqHandle = -1;

        DeviceInfoRecord info = default;
        int rc = Syscall.GetDeviceInfo(deviceHandle, &info);
        if (rc < 0) return rc;
        if (info.ClassCode != 0x010802 || info.BarPhysical[0] == 0 || info.BarSize[0] < 0x2000)
        {
            return (int)KernelResult.Unsupported;
        }

        rc = Syscall.SetDeviceControl(deviceHandle, DeviceControlFlags.MemoryDecode | DeviceControlFlags.BusMaster);
        if (rc < 0) return rc;

        int barHandle = Syscall.OpenDeviceBar(deviceHandle, 0);
        if (barHandle < 0) return barHandle;

        rc = Syscall.MapMemory(barHandle, MemoryLayout.MapRangeStart, writable: true);
        if (rc < 0) return rc;

        fixed (Nvme* c = &ctl)
        {
            c->Registers = (byte*)MemoryLayout.MapRangeStart;

            uint capLo = MmioRead(c, 0);
            uint capHi = MmioRead(c, 4);
            if (capLo == 0xFFFFFFFFu && capHi == 0xFFFFFFFFu) return (int)KernelResult.DeviceError;

            c->MaxQueueEntriesSupported = capLo & 0xFFFF;
            c->TimeoutMilliseconds = (((capLo >> 24) & 0xFF) + 1) * 500;
            c->DoorbellStride = 4u << (int)(capHi & 0xF);

            if ((capHi & (1u << 5)) == 0 || ((capHi >> 16) & 0xF) != 0 || 0x1000UL + 4UL * c->DoorbellStride > info.BarSize[0])
            {
                return (int)KernelResult.Unsupported;
            }

            c->Version = MmioRead(c, 8);

            MmioWrite(c, 0x14, 0); // CC.EN = 0
            if (!WaitReady(c, expected: false)) return (int)KernelResult.Timeout;

            rc = DmaBuffer.Allocate(deviceHandle, SlabPages, out c->SlabMemory);
            if (rc < 0) return rc;

            uint adminSize = QueueDepth;
            if (adminSize > c->MaxQueueEntriesSupported + 1) adminSize = c->MaxQueueEntriesSupported + 1;
            if (adminSize < 2) return (int)KernelResult.Unsupported;

            InitQueue(c, &c->AdminQueue, 0, adminSize, PageAdminSq, PageAdminCq);

            MmioWrite(c, 0x24, ((adminSize - 1) << 16) | (adminSize - 1));
            MmioWrite(c, 0x28, (uint)c->AdminQueue.SqBus);
            MmioWrite(c, 0x2C, (uint)(c->AdminQueue.SqBus >> 32));
            MmioWrite(c, 0x30, (uint)c->AdminQueue.CqBus);
            MmioWrite(c, 0x34, (uint)(c->AdminQueue.CqBus >> 32));
            MmioWrite(c, 0x0C, 0xFFFFFFFFu); // Mask legacy INTx
            MmioWrite(c, 0x14, 1u | (6u << 16) | (4u << 20)); // Enable, IOSQES=64B, IOCQES=16B

            if (!WaitReady(c, expected: true)) return (int)KernelResult.Timeout;
            if ((MmioRead(c, 0x1C) & 2) != 0) return (int)KernelResult.DeviceError;

            rc = Identify(c, 1, 0);
            if (rc < 0) return rc;

            byte* idData = GetSlabPageVa(c, PageScratch);
            CopyTrimmedString(c->Model, idData + 24, 40);
            CopyTrimmedString(c->Serial, idData + 4, 20);
            CopyTrimmedString(c->Firmware, idData + 64, 8);
            c->MaxDataTransferSize = idData[77];

            c->NamespaceId = 1;
            if (Identify(c, 2, 0) == 0)
            {
                uint firstNs = *(uint*)GetSlabPageVa(c, PageScratch);
                if (firstNs != 0) c->NamespaceId = firstNs;
            }

            rc = Identify(c, 0, c->NamespaceId);
            if (rc < 0) return rc;

            byte* nsData = GetSlabPageVa(c, PageScratch);
            c->BlockCount = *(ulong*)nsData;
            uint flbas = nsData[26];
            uint fi = (flbas & 0xF) | (((flbas >> 5) & 3) << 4);
            uint lbaf = *(uint*)(nsData + 128 + fi * 4);
            uint lbads = (lbaf >> 16) & 0xFF;
            uint ms = lbaf & 0xFFFF;

            if (c->BlockCount == 0 || lbads < 9 || lbads > 12 || ms != 0)
            {
                return (int)KernelResult.Unsupported;
            }
            c->BlockSize = 1u << (int)lbads;

            // Set features: 1 I/O queue pair
            rc = RunAdminCommand(c, 0x09, 0, 0, 0, 0x07, 0, 0);
            if (rc < 0) return rc;

            uint ioSize = QueueDepth;
            if (ioSize > c->MaxQueueEntriesSupported + 1) ioSize = c->MaxQueueEntriesSupported + 1;
            c->Depth = MaxSlots;
            if (c->Depth > ioSize - 1) c->Depth = ioSize - 1;

            InitQueue(c, &c->IoQueue, 1, ioSize, PageIoSq, PageIoCq);

            int irq = Syscall.BindInterrupt(deviceHandle, 1);
            c->IrqHandle = irq >= 0 ? irq : -1;
            uint cqFlags = c->IrqHandle >= 0 ? ((1u << 16) | 2u | 1u) : 1u; // IV 1, IEN, PC

            rc = RunAdminCommand(c, 0x05, 0, c->IoQueue.CqBus, 0, ((ioSize - 1) << 16) | 1, cqFlags, 0);
            if (rc < 0) return rc;

            rc = RunAdminCommand(c, 0x01, 0, c->IoQueue.SqBus, 0, ((ioSize - 1) << 16) | 1, (1u << 16) | 1, 0);
            return rc;
        }
    }

    public static void Stop(ref Nvme ctl)
    {
        fixed (Nvme* c = &ctl)
        {
            if (c->Registers != null)
            {
                MmioWrite(c, 0x14, 0);
                WaitReady(c, expected: false);
            }

            if (c->IrqHandle >= 0)
            {
                Syscall.Close(c->IrqHandle);
                c->IrqHandle = -1;
            }

            DmaBuffer.Free(c->DeviceHandle, ref c->SlabMemory);
        }
    }

    public static uint GetMaxBlocks(in Nvme ctl)
    {
        ulong maxBytes = 513UL * 4096;
        if (ctl.MaxDataTransferSize != 0 && ctl.MaxDataTransferSize < 20)
        {
            ulong limit = 4096UL << (int)ctl.MaxDataTransferSize;
            if (limit < maxBytes) maxBytes = limit;
        }

        ulong blocks = maxBytes / ctl.BlockSize;
        return (uint)(blocks > 65536 ? 65536 : blocks);
    }

    public static int StartScatterGather(
        ref Nvme ctl,
        uint op,
        ulong lba,
        uint count,
        ulong* frames,
        uint firstFrameIndex)
    {
        fixed (Nvme* c = &ctl)
        {
            if (c->IoQueue.Size == 0) return (int)KernelResult.Unsupported;
            if (count == 0 || count > GetMaxBlocks(in *c)) return (int)KernelResult.OutOfRange;
            if (lba >= c->BlockCount || lba + count > c->BlockCount) return (int)KernelResult.OutOfRange;

            int slot = AllocateSlot(c);
            if (slot < 0) return (int)KernelResult.Busy;

            ulong bytes = (ulong)count * c->BlockSize;
            uint pages = (uint)((bytes + 4095) / 4096);
            ulong prp1 = frames[firstFrameIndex];
            ulong prp2 = 0;

            if (pages == 2)
            {
                prp2 = frames[firstFrameIndex + 1];
            }
            else if (pages > 2)
            {
                ulong* prpList = (ulong*)GetSlabPageVa(c, PagePrpList + (uint)slot);
                for (uint i = 1; i < pages; i++)
                {
                    prpList[i - 1] = frames[firstFrameIndex + i];
                }
                prp2 = GetSlabPageBus(c, PagePrpList + (uint)slot);
            }

            Syscall.MemoryBarrier();
            return QueueIoCommand(c, (uint)slot, op, prp1, prp2, (uint)lba, (uint)(lba >> 32), count - 1);
        }
    }

    public static int Start(
        ref Nvme ctl,
        uint op,
        ulong lba,
        uint count,
        in DmaBuffer buffer,
        uint byteOffset)
    {
        fixed (Nvme* c = &ctl)
        {
            if (c->IoQueue.Size == 0) return (int)KernelResult.Unsupported;
            if (count == 0 || count > GetMaxBlocks(in *c)) return (int)KernelResult.OutOfRange;
            if (lba >= c->BlockCount || lba + count > c->BlockCount) return (int)KernelResult.OutOfRange;
            if ((byteOffset & 0xFFF) != 0) return (int)KernelResult.Invalid;

            ulong bytes = (ulong)count * c->BlockSize;
            if ((ulong)byteOffset + bytes > (ulong)buffer.PageCount * 4096) return (int)KernelResult.OutOfRange;

            int slot = AllocateSlot(c);
            if (slot < 0) return (int)KernelResult.Busy;

            ulong busAddr = buffer.PhysicalAddress + byteOffset;
            uint pages = (uint)((bytes + 4095) / 4096);
            ulong prp2 = 0;

            if (pages == 2)
            {
                prp2 = busAddr + 4096;
            }
            else if (pages > 2)
            {
                ulong* prpList = (ulong*)GetSlabPageVa(c, PagePrpList + (uint)slot);
                for (uint i = 1; i < pages; i++)
                {
                    prpList[i - 1] = busAddr + (ulong)i * 4096;
                }
                prp2 = GetSlabPageBus(c, PagePrpList + (uint)slot);
            }

            Syscall.MemoryBarrier();
            return QueueIoCommand(c, (uint)slot, op, busAddr, prp2, (uint)lba, (uint)(lba >> 32), count - 1);
        }
    }

    public static int StartFlush(ref Nvme ctl)
    {
        fixed (Nvme* c = &ctl)
        {
            int slot = AllocateSlot(c);
            if (slot < 0) return (int)KernelResult.Busy;
            return QueueIoCommand(c, (uint)slot, 0x00, 0, 0, 0, 0, 0);
        }
    }

    public static uint DrainCompletions(ref Nvme ctl)
    {
        fixed (Nvme* c = &ctl)
        {
            NvmeQueue* q = &c->IoQueue;
            uint completed = 0;

            while (true)
            {
                Syscall.MemoryBarrier();
                uint d3 = *(uint*)(q->Cq + (ulong)q->Head * 16 + 12);
                if (((d3 >> 16) & 1) != q->Phase) break;
                Syscall.MemoryBarrier();

                uint cid = d3 & 0xFFFF;
                uint slot = cid & (MaxSlots - 1);
                if (c->RequestState[slot] == 1 && c->RequestCid[slot] == cid)
                {
                    c->RequestState[slot] = 2;
                    c->RequestStatus[slot] = (d3 >> 17) & 0x7FF;
                }

                q->Head++;
                if (q->Head == q->Size)
                {
                    q->Head = 0;
                    q->Phase ^= 1;
                }
                completed++;
            }

            if (completed != 0)
            {
                q->CqDb.Write(q->Head);
            }

            return completed;
        }
    }

    public static bool TryReap(ref Nvme ctl, out int tag, out int status)
    {
        DrainCompletions(ref ctl);
        fixed (Nvme* c = &ctl)
        {
            for (uint s = 0; s < MaxSlots; s++)
            {
                if (c->RequestState[s] != 2) continue;

                uint statusBits = c->RequestStatus[s];
                c->RequestState[s] = 0;
                c->InflightCount--;
                c->LastCompletionStatus = statusBits;

                tag = (int)s;
                status = statusBits != 0 ? (int)KernelResult.DeviceError : 0;
                return true;
            }
        }

        tag = -1;
        status = 0;
        return false;
    }

    public static int Wait(ref Nvme ctl, int tag)
    {
        uint slot = (uint)tag;
        Deadline timeout = Deadline.AfterMilliseconds(CommandTimeoutMs);

        fixed (Nvme* c = &ctl)
        {
            while (true)
            {
                DrainCompletions(ref *c);
                if (c->RequestState[slot] == 2) break;

                if (c->IrqHandle >= 0)
                {
                    Syscall.WaitAny(1UL << c->IrqHandle);
                    if (Syscall.AcknowledgeInterrupt(c->IrqHandle) < 0) return (int)KernelResult.DeviceError;
                    c->InterruptWakeups++;
                }
                else if (timeout.IsExpired)
                {
                    return (int)KernelResult.Timeout;
                }
            }

            uint st = c->RequestStatus[slot];
            c->RequestState[slot] = 0;
            c->InflightCount--;
            c->LastCompletionStatus = st;
            return st != 0 ? (int)KernelResult.DeviceError : 0;
        }
    }

    public static int Read(ref Nvme ctl, ulong lba, uint count, in DmaBuffer buffer, uint byteOffset)
    {
        int tag = Start(ref ctl, 0x02, lba, count, in buffer, byteOffset);
        if (tag < 0) return tag;
        return Wait(ref ctl, tag);
    }

    public static int Write(ref Nvme ctl, ulong lba, uint count, in DmaBuffer buffer, uint byteOffset)
    {
        int tag = Start(ref ctl, 0x01, lba, count, in buffer, byteOffset);
        if (tag < 0) return tag;
        return Wait(ref ctl, tag);
    }

    public static int Flush(ref Nvme ctl)
    {
        int tag = StartFlush(ref ctl);
        if (tag < 0) return tag;
        return Wait(ref ctl, tag);
    }

    // ------------------------------------------------------------ Private Helpers

    private static uint MmioRead(Nvme* c, uint offset)
    {
        var reg = new MmioRegister32(c->Registers, offset);
        return reg.Read();
    }

    private static void MmioWrite(Nvme* c, uint offset, uint value)
    {
        var reg = new MmioRegister32(c->Registers, offset);
        reg.Write(value);
    }

    private static bool WaitReady(Nvme* c, bool expected)
    {
        Deadline deadline = Deadline.AfterMilliseconds(c->TimeoutMilliseconds);
        while (((MmioRead(c, 0x1C) & 1) != 0) != expected)
        {
            if (deadline.IsExpired) return false;
        }
        return true;
    }

    private static byte* GetSlabPageVa(Nvme* c, uint pageIndex) =>
        c->SlabMemory.VirtualAddress + (ulong)pageIndex * 4096;

    private static ulong GetSlabPageBus(Nvme* c, uint pageIndex) =>
        c->SlabMemory.PhysicalAddress + (ulong)pageIndex * 4096;

    private static void InitQueue(Nvme* c, NvmeQueue* q, uint id, uint size, uint sqPage, uint cqPage)
    {
        q->Sq = GetSlabPageVa(c, sqPage); q->SqBus = GetSlabPageBus(c, sqPage);
        q->Cq = GetSlabPageVa(c, cqPage); q->CqBus = GetSlabPageBus(c, cqPage);
        q->Size = size; q->Tail = 0; q->Head = 0; q->Phase = 1; q->Id = id;
        q->SqDb = new MmioRegister32(c->Registers, 0x1000 + 2 * id * c->DoorbellStride);
        q->CqDb = new MmioRegister32(c->Registers, 0x1000 + (2 * id + 1) * c->DoorbellStride);
    }

    private static void PostSqe(NvmeQueue* q, uint op, uint cid, uint nsid, ulong prp1, ulong prp2, uint c10, uint c11, uint c12)
    {
        uint* sqe = (uint*)(q->Sq + (ulong)q->Tail * 64);
        for (int i = 0; i < 16; i++) sqe[i] = 0;

        sqe[0] = op | (cid << 16);
        sqe[1] = nsid;
        sqe[6] = (uint)prp1; sqe[7] = (uint)(prp1 >> 32);
        sqe[8] = (uint)prp2; sqe[9] = (uint)(prp2 >> 32);
        sqe[10] = c10; sqe[11] = c11; sqe[12] = c12;

        Syscall.MemoryBarrier();
        q->Tail++;
        if (q->Tail == q->Size) q->Tail = 0;
        q->SqDb.Write(q->Tail);
    }

    private static int RunAdminCommand(
        Nvme* c,
        uint op,
        uint nsid,
        ulong prp1,
        ulong prp2,
        uint c10,
        uint c11,
        uint c12)
    {
        c->NextAdminCommandId = (c->NextAdminCommandId + 1) & 0xFFFF;     // Increment the 16-bit command identifier (CID) with wraparound at 0xFFFF
        uint cid = c->NextAdminCommandId;

        // Build the 64-byte SQE in the Admin Submission Queue and ring the SQ doorbell
        PostSqe(&c->AdminQueue, op, cid, nsid, prp1, prp2, c10, c11, c12);

        NvmeQueue* q = &c->AdminQueue;
        Deadline timeout = Deadline.AfterMilliseconds(CommandTimeoutMs);
        uint* cqe;
        uint d3;

        // Poll until hardware writes the completion entry or timeout expires
        while (true)
        {
            Syscall.MemoryBarrier();
            cqe = (uint*)(q->Cq + (ulong)q->Head * 16); // Calculate the address of the CQE at the current head index (each CQE is 16 bytes)
            d3 = cqe[3];
            if (((d3 >> 16) & 1) == q->Phase)
                break;

            if (timeout.IsExpired)
                return (int)KernelResult.Timeout;
        }

        Syscall.MemoryBarrier();  // Ensure all CQE reads are finished before modifying the head index
        q->Head++;  // Advance the local completion queue head pointer

        if (q->Head == q->Size) {
            q->Head = 0;      // Wrap the head index back to the beginning of the queue
            q->Phase ^= 1;    // Invert the expected phase tag bit (0 -> 1 or 1 -> 0) for the next pass over the ring
        }

        q->CqDb.Write(q->Head);

        c->LastCompletionStatus = (d3 >> 17) & 0x7FF;
        if ((d3 & 0xFFFF) != cid || c->LastCompletionStatus != 0)
        {
            return (int)KernelResult.DeviceError;
        }

        return 0;
    }

    private static int Identify(Nvme* c, uint cns, uint nsid)
    {
        MemoryOperations.Zero(GetSlabPageVa(c, PageScratch), 4096);
        return RunAdminCommand(c, 0x06, nsid, GetSlabPageBus(c, PageScratch), 0, cns, 0, 0);
    }

    private static int AllocateSlot(Nvme* c)
    {
        if (c->InflightCount >= c->Depth) return -1;
        for (uint s = 0; s < MaxSlots; s++)
        {
            if (c->RequestState[s] == 0) return (int)s;
        }
        return -1;
    }

    private static int QueueIoCommand(
        Nvme* c,
        uint slot,
        uint op,
        ulong prp1,
        ulong prp2,
        uint c10,
        uint c11,
        uint c12)
    {
        c->Sequence++;
        uint cid = ((c->Sequence & 0x7FF) << 5) | slot;
        c->RequestState[slot] = 1;
        c->RequestCid[slot] = cid;
        c->InflightCount++;
        if (c->InflightCount > c->PeakInflight) c->PeakInflight = c->InflightCount;

        PostSqe(&c->IoQueue, op, cid, c->NamespaceId, prp1, prp2, c10, c11, c12);
        return (int)slot;
    }

    private static void CopyTrimmedString(byte* destination, byte* source, int length)
    {
        for (int i = 0; i < length; i++)
        {
            byte ch = source[i];
            destination[i] = (ch >= 0x20 && ch <= 0x7E) ? ch : (byte)' ';
        }

        int trimmedLen = length;
        while (trimmedLen > 0 && destination[trimmedLen - 1] == ' ') trimmedLen--;
        destination[trimmedLen] = 0;
    }
}