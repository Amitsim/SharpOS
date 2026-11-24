using System;

namespace UserSpace;

// Driver kit, layer 2: NVMe controller, polled, one command in flight (queue depth 1).
// Phase 3 replaces the polling in Complete() with interrupts and tracks several commands; the register
// and command layout in here stays.
//
// One DMA "slab" of SlabPages pages holds everything the controller touches besides the caller's data:
//   page 0 admin SQ, 1 admin CQ, 2 I/O SQ, 3 I/O CQ, 4 identify scratch, 5 PRP list (for transfers > 2 pages)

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
    public uint NextCid;
    public uint LastStatus;          // SCT << 8 | SC of the last completion
    public fixed byte Model[41];
    public fixed byte Serial[21];
    public fixed byte Firmware[9];
}

public static unsafe class NvmeDrv
{
    const uint PgAsq = 0, PgAcq = 1, PgIsq = 2, PgIcq = 3, PgScratch = 4, PgPrp = 5, SlabPages = 6;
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

    // ------------------------------------------------------------ commands

    static void InitQ(NvmeCtl* c, NvmeQ* q, uint id, uint size, uint sqPg, uint cqPg)
    {
        q->Sq = PageVa(c, sqPg); q->SqBus = PageBus(c, sqPg);
        q->Cq = PageVa(c, cqPg); q->CqBus = PageBus(c, cqPg);
        q->Size = size; q->Tail = 0; q->Head = 0; q->Phase = 1; q->Id = id;
        q->SqDb = new Reg32(c->Regs, 0x1000 + 2 * id * c->Stride);
        q->CqDb = new Reg32(c->Regs, 0x1000 + (2 * id + 1) * c->Stride);
    }

    // Builds the 64-byte SQE, then tells the controller. QD1: the SQ can never be full.
    static void Submit(NvmeQ* q, uint op, uint cid, uint nsid, ulong prp1, ulong prp2, uint c10, uint c11, uint c12)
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

    // Polls for the one outstanding completion. After a timeout the queue state is unknown: give up on the controller.
    static Err Complete(NvmeCtl* c, NvmeQ* q, uint cid, uint ms, uint* result)
    {
        Deadline dl = Deadline.After(ms);
        uint* e;
        uint d3;
        while (true)
        {
            Sys.Barrier();                            // the load below must not be hoisted out of the loop
            e = (uint*)(q->Cq + (ulong)q->Head * 16);
            d3 = e[3];
            if (((d3 >> 16) & 1) == q->Phase) break;  // phase tag flipped: a new entry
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

    static Err Cmd(NvmeCtl* c, NvmeQ* q, uint op, uint nsid, ulong prp1, ulong prp2, uint c10, uint c11, uint c12, uint* result)
    {
        c->NextCid = (c->NextCid + 1) & 0xFFFF;
        uint cid = c->NextCid;
        Submit(q, op, cid, nsid, prp1, prp2, c10, c11, c12);
        return Complete(c, q, cid, CmdTimeoutMs, result);
    }

    static Err Identify(NvmeCtl* c, uint cns, uint nsid)
    {
        Dma.Zero(PageVa(c, PgScratch), 4096);
        return Cmd(c, &c->Adm, 0x06, nsid, PageBus(c, PgScratch), 0, cns, 0, 0, null);
    }

    // ------------------------------------------------------------ init / stop

    // dev = slot of the Dev handle (claimed by init, moved into this process). Leaves the controller enabled
    // with an admin queue pair and I/O queue pair 1.
    public static Err Init(NvmeCtl* c, int dev)
    {
        *c = default;
        c->Dev = dev;

        ulong* info = stackalloc ulong[16];
        int rc = Sys.DevInfo(dev, info);
        if (rc < 0) return (Err)rc;
        if (info[1] != 0x010802) return Err.Unsupported;           // not an NVMe controller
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
        if ((capHi & (1u << 5)) == 0) return Err.Unsupported;      // CAP.CSS: NVM command set
        if (((capHi >> 16) & 0xF) != 0) return Err.Unsupported;    // CAP.MPSMIN: needs pages bigger than 4 KiB
        if (0x1000UL + 4UL * c->Stride > info[10]) return Err.Unsupported;
        c->Version = Rd(c, 8);

        Wr(c, 0x14, 0);                                            // CC.EN = 0: start from a clean controller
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
        Wr(c, 0x0C, 0xFFFFFFFF);                                   // INTMS: no pin interrupts, we poll
        Wr(c, 0x14, 1u | (6u << 16) | (4u << 20));                 // EN | IOSQES 64 B | IOCQES 16 B
        if (!WaitRdy(c, true)) return Err.Timeout;
        if ((Rd(c, 0x1C) & 2) != 0) return Err.Device;             // CSTS.CFS

        // ---- Identify Controller ----
        e = Identify(c, 1, 0);
        if (e != Err.Ok) return e;
        byte* idc = PageVa(c, PgScratch);
        CopyTrim(c->Model, idc + 24, 40);
        CopyTrim(c->Serial, idc + 4, 20);
        CopyTrim(c->Firmware, idc + 64, 8);
        c->Mdts = idc[77];

        // ---- first active namespace, falling back to NSID 1 ----
        c->Nsid = 1;
        if (Identify(c, 2, 0) == Err.Ok)
        {
            uint first = *(uint*)PageVa(c, PgScratch);
            if (first != 0) c->Nsid = first;
        }

        // ---- Identify Namespace ----
        e = Identify(c, 0, c->Nsid);
        if (e != Err.Ok) return e;
        byte* ns = PageVa(c, PgScratch);
        c->NsLbas = *(ulong*)ns;                                   // NSZE
        uint flbas = ns[26];
        uint fi = (flbas & 0xF) | (((flbas >> 5) & 3) << 4);
        uint lbaf = *(uint*)(ns + 128 + fi * 4);
        uint lbads = (lbaf >> 16) & 0xFF;
        uint ms = lbaf & 0xFFFF;
        if (c->NsLbas == 0) return Err.Unsupported;
        if (lbads < 9 || lbads > 12) return Err.Unsupported;
        if (ms != 0) return Err.Unsupported;                       // per-block metadata
        c->LbaSize = 1u << (int)lbads;

        // ---- one I/O queue pair ----
        e = Cmd(c, &c->Adm, 0x09, 0, 0, 0, 0x07, 0, 0, null);     // Set Features: Number of Queues (1 + 1)
        if (e != Err.Ok) return e;

        uint isz = QDepth;
        if (isz > c->Mqes + 1) isz = c->Mqes + 1;
        InitQ(c, &c->Io, 1, isz, PgIsq, PgIcq);

        e = Cmd(c, &c->Adm, 0x05, 0, c->Io.CqBus, 0, ((isz - 1) << 16) | 1, 1, 0, null);                 // Create I/O CQ: PC, no interrupts
        if (e != Err.Ok) return e;
        e = Cmd(c, &c->Adm, 0x01, 0, c->Io.SqBus, 0, ((isz - 1) << 16) | 1, (1u << 16) | 1, 0, null);    // Create I/O SQ -> CQ 1
        return e;
    }

    // Resets the controller (nothing can DMA afterwards) and frees the slab. The caller's own DmaBufs must be
    // freed after this.
    public static void Stop(NvmeCtl* c)
    {
        if (c->Regs != null)
        {
            Wr(c, 0x14, 0);
            WaitRdy(c, false);
        }
        Dma.Free(c->Dev, &c->Mem);
    }

    // ------------------------------------------------------------ I/O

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

    // buf must be a DmaBuf; off is a multiple of 4096 inside it.
    static Err Io(NvmeCtl* c, uint op, ulong lba, uint count, DmaBuf* buf, uint off)
    {
        if (c->Io.Size == 0) return Err.Unsupported;
        if (count == 0 || count > MaxBlocks(c)) return (Err)Abi.ERange;
        if (lba >= c->NsLbas || lba + count > c->NsLbas) return (Err)Abi.ERange;
        if ((off & 0xFFF) != 0) return (Err)Abi.EInval;

        ulong bytes = (ulong)count * c->LbaSize;
        if ((ulong)off + bytes > (ulong)buf->Pages * 4096) return (Err)Abi.ERange;

        ulong bus = buf->Bus + off;
        uint pages = (uint)((bytes + 4095) / 4096);
        ulong prp2 = 0;
        if (pages == 2) prp2 = bus + 4096;
        else if (pages > 2)
        {
            ulong* l = (ulong*)PageVa(c, PgPrp);
            for (uint i = 1; i < pages; i++) l[i - 1] = bus + (ulong)i * 4096;
            prp2 = PageBus(c, PgPrp);
        }
        Sys.Barrier();
        return Cmd(c, &c->Io, op, c->Nsid, bus, prp2, (uint)lba, (uint)(lba >> 32), count - 1, null);
    }

    public static Err Read(NvmeCtl* c, ulong lba, uint count, DmaBuf* buf, uint off) => Io(c, 0x02, lba, count, buf, off);
    public static Err Write(NvmeCtl* c, ulong lba, uint count, DmaBuf* buf, uint off) => Io(c, 0x01, lba, count, buf, off);
    public static Err Flush(NvmeCtl* c) => Cmd(c, &c->Io, 0x00, c->Nsid, 0, 0, 0, 0, 0, null);
}