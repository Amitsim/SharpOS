using System;

namespace UserSpace;

// Driver kit, layer 2: NVMe controller. Phase 3: several commands in flight, completion by MSI-X.
//
// One DMA "slab" holds everything the controller touches besides the caller's data:
//   page 0 admin SQ, 1 admin CQ, 2 I/O SQ, 3 I/O CQ, 4 identify scratch, 5.. one PRP list page per slot
//
// API:
//   Start(...)  queues one read/write and returns its TAG (a slot number) at once, or a negative error. EBusy = all slots in use.
//   Done(tag)   non-blocking: true once the command has completed
//   Wait(tag)   blocks until it completed, frees the slot, returns the command status
//   Read/Write  Start + Wait (the old synchronous API)
//
// Completion: MSI-X entry 1 -> Irq handle. Loop: Drain; if the tag is not done, WaitAny(irq); IrqAck; repeat.
// If the device has no usable MSI-X the same loop polls the CQ (with a 2 s timeout).
// In interrupt mode Wait has NO timeout: a controller that dies without raising the interrupt blocks the driver.
// Whoever supervises the driver (init) can kill it.
//
// The admin queue stays polled, one command at a time (it is only used by Init).

public unsafe struct NvmeQ
{
    public byte* Sq, Cq;
    public ulong SqBus, CqBus;
    public uint Size, Tail, Head, Phase, Id;
    public Reg32 SqDb, CqDb;
}

public unsafe struct NvmeCtl
{
    public int Dev;                  // slot of the Dev handle
    public byte* Regs;               // BAR0, mapped uncached
    public uint Stride;              // doorbell stride in bytes
    public uint Mqes;                // CAP.MQES, 0-based
    public uint TimeoutMs;           // CAP.TO in ms
    public uint Version;
    public uint Mdts;                // 0 = no limit, else 4 KiB << Mdts
    public uint Nsid, LbaSize;
    public ulong NsLbas;
    public DmaBuf Mem;               // the slab
    public NvmeQ Adm, Io;
    public uint NextCid;             // admin command ids
    public uint LastStatus;          // SCT << 8 | SC of the last completion

    // async I/O queue
    public int Irq;                  // slot of the Irq handle, -1 = polled
    public uint Depth;               // max commands in flight
    public uint Inflight, Peak, Seq;
    public ulong Wakeups;            // interrupts we slept for
    public fixed uint ReqState[32];  // 0 free, 1 in flight, 2 completed and not yet collected
    public fixed uint ReqCid[32];
    public fixed uint ReqStatus[32];

    public fixed byte Model[41];
    public fixed byte Serial[21];
    public fixed byte Firmware[9];
}

public static unsafe class NvmeDrv
{
    const uint PgAsq = 0, PgAcq = 1, PgIsq = 2, PgIcq = 3, PgScratch = 4, PgPrp = 5;
    public const uint Slots = 32;                     // the low 5 bits of a command id are the slot
    const uint SlabPages = PgPrp + Slots;
    const uint QDepth = 64;                           // SQ = 4096 bytes, CQ = 1024 bytes: one page each
    const uint CmdTimeoutMs = 2000;

    // ------------------------------------------------------------ registers

    static uint Rd(NvmeCtl* c, uint off) { Reg32 r = new Reg32(c->Regs, off); return r.Read(); }
    static void Wr(NvmeCtl* c, uint off, uint v) { Reg32 r = new Reg32(c->Regs, off); r.Write(v); }

    static bool WaitRdy(NvmeCtl* c, bool want)
    {
        Deadline dl = Deadline.After(c->TimeoutMs);
        while (((Rd(c, 0x1C) & 1) != 0) != want)
            if (dl.Expired) return false;
        return true;
    }

    static byte* PageVa(NvmeCtl* c, uint pg) => c->Mem.Va + (ulong)pg * 4096;
    static ulong PageBus(NvmeCtl* c, uint pg) => c->Mem.Bus + (ulong)pg * 4096;

    static void CopyTrim(byte* dst, byte* src, int n)
    {
        for (int i = 0; i < n; i++)
        {
            byte ch = src[i];
            dst[i] = (ch >= 0x20 && ch <= 0x7E) ? ch : (byte)' ';
        }
        int len = n;
        while (len > 0 && dst[len - 1] == ' ') len--;
        dst[len] = 0;
    }

    static void InitQ(NvmeCtl* c, NvmeQ* q, uint id, uint size, uint sqPg, uint cqPg)
    {
        q->Sq = PageVa(c, sqPg); q->SqBus = PageBus(c, sqPg);
        q->Cq = PageVa(c, cqPg); q->CqBus = PageBus(c, cqPg);
        q->Size = size; q->Tail = 0; q->Head = 0; q->Phase = 1; q->Id = id;
        q->SqDb = new Reg32(c->Regs, 0x1000 + 2 * id * c->Stride);
        q->CqDb = new Reg32(c->Regs, 0x1000 + (2 * id + 1) * c->Stride);
    }

    // ------------------------------------------------------------ admin commands (polled, one at a time)

    // Builds the 64-byte SQE, then rings the SQ doorbell. The caller guarantees the SQ is not full.
    static void PostSqe(NvmeQ* q, uint op, uint cid, uint nsid, ulong prp1, ulong prp2, uint c10, uint c11, uint c12)
    {
        uint* e = (uint*)(q->Sq + (ulong)q->Tail * 64);
        for (int i = 0; i < 16; i++) e[i] = 0;
        e[0] = op | (cid << 16);                      // FUSE 0, PSDT 0 (PRP)
        e[1] = nsid;
        e[6] = (uint)prp1; e[7] = (uint)(prp1 >> 32);
        e[8] = (uint)prp2; e[9] = (uint)(prp2 >> 32);
        e[10] = c10; e[11] = c11; e[12] = c12;
        Sys.Barrier();                                // the entry is complete before the doorbell moves

        q->Tail++;
        if (q->Tail == q->Size) q->Tail = 0;
        q->SqDb.Write(q->Tail);
    }

    static Err AdminComplete(NvmeCtl* c, uint cid, uint* result)
    {
        NvmeQ* q = &c->Adm;
        Deadline dl = Deadline.After(CmdTimeoutMs);
        uint* e;
        uint d3;
        while (true)
        {
            Sys.Barrier();
            e = (uint*)(q->Cq + (ulong)q->Head * 16);
            d3 = e[3];
            if (((d3 >> 16) & 1) == q->Phase) break;
            if (dl.Expired) return Err.Timeout;
        }
        Sys.Barrier();
        if (result != null) *result = e[0];

        q->Head++;
        if (q->Head == q->Size) { q->Head = 0; q->Phase ^= 1; }
        q->CqDb.Write(q->Head);

        c->LastStatus = (d3 >> 17) & 0x7FF;
        if ((d3 & 0xFFFF) != cid) return Err.Device;
        if (c->LastStatus != 0) return Err.Device;
        return Err.Ok;
    }

    static Err Admin(NvmeCtl* c, uint op, uint nsid, ulong prp1, ulong prp2, uint c10, uint c11, uint c12)
    {
        c->NextCid = (c->NextCid + 1) & 0xFFFF;
        uint cid = c->NextCid;
        PostSqe(&c->Adm, op, cid, nsid, prp1, prp2, c10, c11, c12);
        return AdminComplete(c, cid, null);
    }

    static Err Identify(NvmeCtl* c, uint cns, uint nsid)
    {
        Dma.Zero(PageVa(c, PgScratch), 4096);
        return Admin(c, 0x06, nsid, PageBus(c, PgScratch), 0, cns, 0, 0);
    }

    // ------------------------------------------------------------ init / stop

    public static Err Init(NvmeCtl* c, int dev)
    {
        *c = default;
        c->Dev = dev;
        c->Irq = -1;

        ulong* info = stackalloc ulong[16];
        int rc = Sys.DevInfo(dev, info);
        if (rc < 0) return (Err)rc;
        if (info[1] != 0x010802) return Err.Unsupported;
        if (info[4] == 0 || info[10] < 0x2000) return Err.Unsupported;

        rc = Sys.DevCtl(dev, 1 | 2);                               // memory decode + bus master
        if (rc < 0) return (Err)rc;

        int bar = Sys.DevBar(dev, 0);
        if (bar < 0) return (Err)bar;
        rc = Sys.MemMap(bar, Abi.MapLow, true);
        if (rc < 0) return (Err)rc;
        c->Regs = (byte*)Abi.MapLow;

        uint capLo = Rd(c, 0), capHi = Rd(c, 4);
        if (capLo == 0xFFFFFFFF && capHi == 0xFFFFFFFF) return Err.Device;
        c->Mqes = capLo & 0xFFFF;
        c->TimeoutMs = (((capLo >> 24) & 0xFF) + 1) * 500;
        c->Stride = 4u << (int)(capHi & 0xF);
        if ((capHi & (1u << 5)) == 0) return Err.Unsupported;
        if (((capHi >> 16) & 0xF) != 0) return Err.Unsupported;
        if (0x1000UL + 4UL * c->Stride > info[10]) return Err.Unsupported;
        c->Version = Rd(c, 8);

        Wr(c, 0x14, 0);                                            // CC.EN = 0
        if (!WaitRdy(c, false)) return Err.Timeout;

        Err e = Dma.Alloc(dev, SlabPages, &c->Mem);
        if (e != Err.Ok) return e;

        uint asz = QDepth;
        if (asz > c->Mqes + 1) asz = c->Mqes + 1;
        if (asz < 2) return Err.Unsupported;
        InitQ(c, &c->Adm, 0, asz, PgAsq, PgAcq);

        Wr(c, 0x24, ((asz - 1) << 16) | (asz - 1));                // AQA
        Wr(c, 0x28, (uint)c->Adm.SqBus); Wr(c, 0x2C, (uint)(c->Adm.SqBus >> 32));
        Wr(c, 0x30, (uint)c->Adm.CqBus); Wr(c, 0x34, (uint)(c->Adm.CqBus >> 32));
        Wr(c, 0x0C, 0xFFFFFFFF);                                   // INTMS: no pin interrupts
        Wr(c, 0x14, 1u | (6u << 16) | (4u << 20));                 // EN | IOSQES 64 B | IOCQES 16 B
        if (!WaitRdy(c, true)) return Err.Timeout;
        if ((Rd(c, 0x1C) & 2) != 0) return Err.Device;

        e = Identify(c, 1, 0);
        if (e != Err.Ok) return e;
        byte* idc = PageVa(c, PgScratch);
        CopyTrim(c->Model, idc + 24, 40);
        CopyTrim(c->Serial, idc + 4, 20);
        CopyTrim(c->Firmware, idc + 64, 8);
        c->Mdts = idc[77];

        c->Nsid = 1;
        if (Identify(c, 2, 0) == Err.Ok)
        {
            uint first = *(uint*)PageVa(c, PgScratch);
            if (first != 0) c->Nsid = first;
        }

        e = Identify(c, 0, c->Nsid);
        if (e != Err.Ok) return e;
        byte* ns = PageVa(c, PgScratch);
        c->NsLbas = *(ulong*)ns;
        uint flbas = ns[26];
        uint fi = (flbas & 0xF) | (((flbas >> 5) & 3) << 4);
        uint lbaf = *(uint*)(ns + 128 + fi * 4);
        uint lbads = (lbaf >> 16) & 0xFF;
        uint ms = lbaf & 0xFFFF;
        if (c->NsLbas == 0) return Err.Unsupported;
        if (lbads < 9 || lbads > 12) return Err.Unsupported;
        if (ms != 0) return Err.Unsupported;
        c->LbaSize = 1u << (int)lbads;

        // ---- one I/O queue pair ----
        e = Admin(c, 0x09, 0, 0, 0, 0x07, 0, 0);                   // Set Features: Number of Queues (1 + 1)
        if (e != Err.Ok) return e;

        uint isz = QDepth;
        if (isz > c->Mqes + 1) isz = c->Mqes + 1;
        c->Depth = Slots;
        if (c->Depth > isz - 1) c->Depth = isz - 1;                // the SQ can never be full
        InitQ(c, &c->Io, 1, isz, PgIsq, PgIcq);

        // MSI-X entry 1 = I/O completions. Entry 0 (admin CQ) stays masked by the kernel: the admin queue is polled.
        int irq = Sys.IrqBind(dev, 1);
        c->Irq = irq >= 0 ? irq : -1;                              // negative: no MSI-X, poll
        uint cqFlags = c->Irq >= 0 ? ((1u << 16) | 2u | 1u) : 1u;  // IV 1, IEN, PC   /   PC only

        e = Admin(c, 0x05, 0, c->Io.CqBus, 0, ((isz - 1) << 16) | 1, cqFlags, 0);                 // Create I/O CQ
        if (e != Err.Ok) return e;
        e = Admin(c, 0x01, 0, c->Io.SqBus, 0, ((isz - 1) << 16) | 1, (1u << 16) | 1, 0);          // Create I/O SQ -> CQ 1
        return e;
    }

    // Resets the controller (nothing can DMA afterwards) and frees the slab. The caller's own DmaBufs must be freed after this.
    public static void Stop(NvmeCtl* c)
    {
        if (c->Regs != null)
        {
            Wr(c, 0x14, 0);
            WaitRdy(c, false);
        }
        if (c->Irq >= 0) { Sys.Close(c->Irq); c->Irq = -1; }
        Dma.Free(c->Dev, &c->Mem);
    }

    // ------------------------------------------------------------ async I/O

    // Most blocks one command may carry: limited by MDTS, by one PRP list page (513 pages) and by NLB (16 bit).
    public static uint MaxBlocks(NvmeCtl* c)
    {
        ulong maxBytes = 513UL * 4096;
        if (c->Mdts != 0 && c->Mdts < 20)
        {
            ulong lim = 4096UL << (int)c->Mdts;
            if (lim < maxBytes) maxBytes = lim;
        }
        ulong blocks = maxBytes / c->LbaSize;
        if (blocks > 65536) blocks = 65536;
        return (uint)blocks;
    }

    static int FreeSlot(NvmeCtl* c)
    {
        if (c->Inflight >= c->Depth) return -1;
        for (uint s = 0; s < Slots; s++)
            if (c->ReqState[s] == 0) return (int)s;
        return -1;
    }

    // Queues one command in slot s and rings the doorbell. Returns the tag (= s).
    static int Queue(NvmeCtl* c, uint s, uint op, ulong prp1, ulong prp2, uint c10, uint c11, uint c12)
    {
        c->Seq++;
        uint cid = ((c->Seq & 0x7FF) << 5) | s;
        c->ReqState[s] = 1;
        c->ReqCid[s] = cid;
        c->Inflight++;
        if (c->Inflight > c->Peak) c->Peak = c->Inflight;
        PostSqe(&c->Io, op, cid, c->Nsid, prp1, prp2, c10, c11, c12);
        return (int)s;
    }

    // Like Start, but the buffer is a list of 4 KiB frames (a registered client buffer: NOT contiguous).
    // frames[firstPage ...] must cover count blocks; the caller checked that the buffer is big enough.
    public static int StartSg(NvmeCtl* c, uint op, ulong lba, uint count, ulong* frames, uint firstPage)
    {
        if (c->Io.Size == 0) return (int)Err.Unsupported;
        if (count == 0 || count > MaxBlocks(c)) return Abi.ERange;
        if (lba >= c->NsLbas || lba + count > c->NsLbas) return Abi.ERange;
        int s = FreeSlot(c);
        if (s < 0) return Abi.EBusy;

        ulong bytes = (ulong)count * c->LbaSize;
        uint pages = (uint)((bytes + 4095) / 4096);
        ulong prp1 = frames[firstPage], prp2 = 0;
        if (pages == 2) prp2 = frames[firstPage + 1];
        else if (pages > 2)
        {
            ulong* l = (ulong*)PageVa(c, PgPrp + (uint)s);
            for (uint i = 1; i < pages; i++) l[i - 1] = frames[firstPage + i];
            prp2 = PageBus(c, PgPrp + (uint)s);
        }
        Sys.Barrier();
        return Queue(c, (uint)s, op, prp1, prp2, (uint)lba, (uint)(lba >> 32), count - 1);
    }

    public static int StartFlush(NvmeCtl* c)
    {
        int s = FreeSlot(c);
        if (s < 0) return Abi.EBusy;
        return Queue(c, (uint)s, 0x00, 0, 0, 0, 0, 0);
    }

    // Non-blocking: collects one finished command. true = *tag / *st valid, the slot is free again.
    public static bool Reap(NvmeCtl* c, int* tag, Err* st)
    {
        Drain(c);
        for (uint s = 0; s < Slots; s++)
        {
            if (c->ReqState[s] != 2) continue;
            uint x = c->ReqStatus[s];
            c->ReqState[s] = 0; c->Inflight--; c->LastStatus = x;
            *tag = (int)s; *st = x != 0 ? Err.Device : Err.Ok;
            return true;
        }
        return false;
    }

    // buf must be a DmaBuf; off is a multiple of 4096 inside it. The buffer belongs to the controller until Wait(tag).
    public static int Start(NvmeCtl* c, uint op, ulong lba, uint count, DmaBuf* buf, uint off)
    {
        if (c->Io.Size == 0) return (int)Err.Unsupported;
        if (count == 0 || count > MaxBlocks(c)) return Abi.ERange;
        if (lba >= c->NsLbas || lba + count > c->NsLbas) return Abi.ERange;
        if ((off & 0xFFF) != 0) return Abi.EInval;

        ulong bytes = (ulong)count * c->LbaSize;
        if ((ulong)off + bytes > (ulong)buf->Pages * 4096) return Abi.ERange;

        int s = FreeSlot(c);
        if (s < 0) return Abi.EBusy;

        ulong bus = buf->Bus + off;
        uint pages = (uint)((bytes + 4095) / 4096);
        ulong prp2 = 0;
        if (pages == 2) prp2 = bus + 4096;
        else if (pages > 2)
        {
            ulong* l = (ulong*)PageVa(c, PgPrp + (uint)s);         // this slot's own PRP list page
            for (uint i = 1; i < pages; i++) l[i - 1] = bus + (ulong)i * 4096;
            prp2 = PageBus(c, PgPrp + (uint)s);
        }
        Sys.Barrier();
        return Queue(c, (uint)s, op, bus, prp2, (uint)lba, (uint)(lba >> 32), count - 1);
    }

    // Retires every finished command on the I/O CQ. Returns how many.
    public static uint Drain(NvmeCtl* c)
    {
        NvmeQ* q = &c->Io;
        uint n = 0;
        while (true)
        {
            Sys.Barrier();
            uint d3 = *(uint*)(q->Cq + (ulong)q->Head * 16 + 12);
            if (((d3 >> 16) & 1) != q->Phase) break;
            Sys.Barrier();

            uint cid = d3 & 0xFFFF;
            uint s = cid & (Slots - 1);
            if (c->ReqState[s] == 1 && c->ReqCid[s] == cid)
            {
                c->ReqState[s] = 2;
                c->ReqStatus[s] = (d3 >> 17) & 0x7FF;
            }
            q->Head++;
            if (q->Head == q->Size) { q->Head = 0; q->Phase ^= 1; }
            n++;
        }
        if (n != 0) q->CqDb.Write(q->Head);                        // one doorbell write for the whole batch
        return n;
    }

    public static bool Done(NvmeCtl* c, int tag)
    {
        Drain(c);
        return c->ReqState[(uint)tag] == 2;
    }

    public static Err Wait(NvmeCtl* c, int tag)
    {
        uint s = (uint)tag;
        Deadline dl = Deadline.After(CmdTimeoutMs);
        while (true)
        {
            Drain(c);
            if (c->ReqState[s] == 2) break;
            if (c->Irq >= 0)
            {
                Sys.WaitAny(1UL << c->Irq);                        // ready while an interrupt is pending
                if (Sys.IrqAck(c->Irq) < 0) return Err.Device;     // clear BEFORE the next Drain: no lost wake-up
                c->Wakeups++;
            }
            else if (dl.Expired) return Err.Timeout;               // polled mode only, the slot stays lost
        }
        uint st = c->ReqStatus[s];
        c->ReqState[s] = 0;
        c->Inflight--;
        c->LastStatus = st;
        return st != 0 ? Err.Device : Err.Ok;
    }

    static Err Io(NvmeCtl* c, uint op, ulong lba, uint count, DmaBuf* buf, uint off)
    {
        int tag = Start(c, op, lba, count, buf, off);
        if (tag < 0) return (Err)tag;
        return Wait(c, tag);
    }

    public static Err Read(NvmeCtl* c, ulong lba, uint count, DmaBuf* buf, uint off) => Io(c, 0x02, lba, count, buf, off);
    public static Err Write(NvmeCtl* c, ulong lba, uint count, DmaBuf* buf, uint off) => Io(c, 0x01, lba, count, buf, off);

    public static Err Flush(NvmeCtl* c)
    {
        int s = FreeSlot(c);
        if (s < 0) return (Err)Abi.EBusy;
        return Wait(c, Queue(c, (uint)s, 0x00, 0, 0, 0, 0, 0));
    }
}