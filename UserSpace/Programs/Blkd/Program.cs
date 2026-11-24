using System;

namespace UserSpace.Blkd;

// Phase 4a: block server. Owns one NVMe controller (Dev handle in slot 0) and serves slices of it over channels.
//   blkd.elf [-w]     slot 0 = Dev handle (moved), slot 1 = the master channel (moved): the whole disk,
//                     read-only unless -w. The master is for whoever supervises (init): it creates slices for the others.
// Protocol: see Blk.cs. Single threaded: one loop over the MSI-X interrupt and the client channels.

unsafe struct Client { public int Slot; public uint State, Out, Bufs, Rw; public ulong Lo, Len; }   // State: 0 free, 1 live, 2 closing
unsafe struct BufRec { public uint Used, Owner, Busy, Pages; public int Slot; }
unsafe struct Req { public uint Used, Client, Tag, Op, Buf; }                                       // indexed by NVMe tag

static unsafe class Program
{
    const int MaxClients = 8, MaxBufs = 24, BufPages = 64;
    const uint MaxBufsPerClient = 4;
    const uint NoBuf = 0xFFFFFFFF;

    static NvmeCtl* nv;
    static Client* cl;
    static BufRec* bufs;
    static Req* reqs;
    static ulong* frames;            // MaxBufs * BufPages physical addresses

    static void Fail(string what, int rc)
    {
        Sys.Print("blkd: "); Sys.Print(what); Sys.Print(" failed, rc "); Sys.PrintI(rc); Sys.Print("\n");
        Sys.Exit(1);
    }

    // ------------------------------------------------------------ replies

    static int Reply(int ci, uint op, uint tag, int status, ulong a0, ulong a1, ulong a2, int hslot)
    {
        if (cl[ci].State != 1) return Abi.EClosed;
        BlkRep r = default;
        r.Tag = tag; r.Status = status; r.A0 = a0; r.A1 = a1; r.A2 = a2;
        int rc = Sys.ChanSendH(cl[ci].Slot, &r, sizeof(BlkRep), op | Blk.Reply, hslot, 0);
        if (rc < 0) cl[ci].State = 2;                  // gone, or not reading: cut it off
        return rc;
    }

    static void Nak(int ci, uint op, uint tag, int status) { Reply(ci, op, tag, status, 0, 0, 0, -1); }

    // ------------------------------------------------------------ buffers

    static BufRec* GetBuf(int ci, uint id)
    {
        if (id >= MaxBufs || bufs[id].Used == 0 || bufs[id].Owner != (uint)ci) return null;
        return bufs + id;
    }

    static void DoReg(int ci, BlkReq* q, int hs)
    {
        Client* c = cl + ci;
        uint tag = q->Tag;
        if (hs < 0) { Nak(ci, Blk.OpReg, tag, Abi.EInval); return; }
        if (c->Bufs >= MaxBufsPerClient) { Sys.Close(hs); Nak(ci, Blk.OpReg, tag, Abi.EQuota); return; }
        int id = -1;
        for (int i = 0; i < MaxBufs; i++) if (bufs[i].Used == 0) { id = i; break; }
        if (id < 0) { Sys.Close(hs); Nak(ci, Blk.OpReg, tag, Abi.EFull); return; }

        int rc = Sys.DmaMap(0, hs, frames + (ulong)id * BufPages, BufPages);   // pins the object for the device, returns its page count
        if (rc < 0) { Sys.Close(hs); Nak(ci, Blk.OpReg, tag, rc); return; }
        if (rc == 0 || rc > BufPages) { Sys.DmaUnmap(0, hs); Sys.Close(hs); Nak(ci, Blk.OpReg, tag, Abi.ERange); return; }

        bufs[id].Used = 1; bufs[id].Owner = (uint)ci; bufs[id].Busy = 0; bufs[id].Pages = (uint)rc; bufs[id].Slot = hs;
        c->Bufs++;
        Reply(ci, Blk.OpReg, tag, 0, (ulong)id, (ulong)rc, 0, -1);
    }

    static void DoUnreg(int ci, BlkReq* q)
    {
        BufRec* b = GetBuf(ci, q->Buf);
        if (b == null) { Nak(ci, Blk.OpUnreg, q->Tag, Abi.EBadObj); return; }
        if (b->Busy != 0) { Nak(ci, Blk.OpUnreg, q->Tag, Abi.EBusy); return; }
        Sys.DmaUnmap(0, b->Slot);
        Sys.Close(b->Slot);
        b->Used = 0;
        cl[ci].Bufs--;
        Nak(ci, Blk.OpUnreg, q->Tag, 0);
    }

    // ------------------------------------------------------------ I/O

    static void DoIo(int ci, BlkReq* q, uint op)
    {
        Client* c = cl + ci;
        uint tag = q->Tag;
        bool wr = op == Blk.OpWrite;
        if (wr && c->Rw == 0) { Nak(ci, op, tag, Abi.ENoCap); return; }
        BufRec* b = GetBuf(ci, q->Buf);
        if (b == null) { Nak(ci, op, tag, Abi.EBadObj); return; }
        if (q->Count == 0 || q->Count > NvmeDrv.MaxBlocks(nv)) { Nak(ci, op, tag, Abi.ERange); return; }
        if (q->Lba >= c->Len || q->Count > c->Len - q->Lba) { Nak(ci, op, tag, Abi.ERange); return; }
        if ((q->Off & 0xFFF) != 0) { Nak(ci, op, tag, Abi.EInval); return; }
        ulong bytes = (ulong)q->Count * nv->LbaSize;
        if ((ulong)q->Off + bytes > (ulong)b->Pages * 4096) { Nak(ci, op, tag, Abi.ERange); return; }
        if (c->Out >= Blk.MaxOut) { Nak(ci, op, tag, Abi.EBusy); return; }

        int t = NvmeDrv.StartSg(nv, wr ? 0x01u : 0x02u, c->Lo + q->Lba, q->Count, frames + (ulong)q->Buf * BufPages, q->Off / 4096);
        if (t < 0) { Nak(ci, op, tag, t); return; }
        Req* r = reqs + t;
        r->Used = 1; r->Client = (uint)ci; r->Tag = tag; r->Op = op; r->Buf = q->Buf;
        c->Out++; b->Busy++;
    }

    static void DoFlush(int ci, BlkReq* q)
    {
        Client* c = cl + ci;
        if (c->Rw == 0) { Nak(ci, Blk.OpFlush, q->Tag, 0); return; }          // nothing can be dirty
        if (c->Out >= Blk.MaxOut) { Nak(ci, Blk.OpFlush, q->Tag, Abi.EBusy); return; }
        int t = NvmeDrv.StartFlush(nv);
        if (t < 0) { Nak(ci, Blk.OpFlush, q->Tag, t); return; }
        Req* r = reqs + t;
        r->Used = 1; r->Client = (uint)ci; r->Tag = q->Tag; r->Op = Blk.OpFlush; r->Buf = NoBuf;
        c->Out++;
    }

    static void DoSlice(int ci, BlkReq* q)
    {
        Client* c = cl + ci;
        ulong lba = q->A0, count = q->A1;
        if (lba > c->Len) { Nak(ci, Blk.OpSlice, q->Tag, Abi.ERange); return; }
        if (count == 0) count = c->Len - lba;
        if (count > c->Len - lba) { Nak(ci, Blk.OpSlice, q->Tag, Abi.ERange); return; }
        int ni = -1;
        for (int i = 0; i < MaxClients; i++) if (cl[i].State == 0) { ni = i; break; }
        if (ni < 0) { Nak(ci, Blk.OpSlice, q->Tag, Abi.EFull); return; }
        int cc = Sys.ChanCreate();
        if (cc < 0) { Nak(ci, Blk.OpSlice, q->Tag, cc); return; }
        int mine = cc & 0xFFFF, theirs = cc >> 16;

        Client* n = cl + ni;
        n->Slot = mine; n->State = 1; n->Out = 0; n->Bufs = 0;
        n->Lo = c->Lo + lba; n->Len = count;
        n->Rw = (c->Rw != 0 && (q->Off & Blk.SliceRw) != 0) ? 1u : 0u;      // rights only shrink

        int rc = Reply(ci, Blk.OpSlice, q->Tag, 0, count, (ulong)n->Rw, 0, theirs);  // moves `theirs` to the client
        if (rc < 0) { Sys.Close(theirs); Sys.Close(mine); n->State = 0; }
    }

    static void Dispatch(int ci, uint* rec)
    {
        uint op = rec[0];
        int hs = rec[2] == 0xFFFFFFFF ? -1 : (int)rec[2];
        BlkReq* q = (BlkReq*)(rec + 4);
        if (rec[1] < (uint)sizeof(BlkReq))
        {
            Nak(ci, op, rec[1] >= 4 ? q->Tag : 0, Abi.EInval);
            if (hs >= 0) Sys.Close(hs);
            return;
        }
        if (op == Blk.OpReg) { DoReg(ci, q, hs); return; }
        if (hs >= 0) Sys.Close(hs);                                  // only OpReg carries a handle

        if (op == Blk.OpInfo)
            Reply(ci, op, q->Tag, 0, (ulong)nv->LbaSize | ((ulong)cl[ci].Rw << 32), cl[ci].Len, NvmeDrv.MaxBlocks(nv), -1);
        else if (op == Blk.OpUnreg) DoUnreg(ci, q);
        else if (op == Blk.OpRead || op == Blk.OpWrite) DoIo(ci, q, op);
        else if (op == Blk.OpFlush) DoFlush(ci, q);
        else if (op == Blk.OpSlice) DoSlice(ci, q);
        else Nak(ci, op, q->Tag, Abi.EInval);
    }

    // ------------------------------------------------------------ completions, cleanup

    static void Complete()
    {
        int tag = 0;
        Err st = Err.Ok;
        while (NvmeDrv.Reap(nv, &tag, &st))
        {
            Req* r = reqs + tag;
            if (r->Used == 0) continue;
            int ci = (int)r->Client;
            r->Used = 0;
            if (r->Buf < MaxBufs) bufs[r->Buf].Busy--;
            cl[ci].Out--;
            Nak(ci, r->Op, r->Tag, st == Err.Ok ? 0 : Abi.EIo);
        }
    }

    static void Cleanup(int ci)
    {
        for (int i = 0; i < MaxBufs; i++)
        {
            if (bufs[i].Used == 0 || bufs[i].Owner != (uint)ci) continue;
            Sys.DmaUnmap(0, bufs[i].Slot);
            Sys.Close(bufs[i].Slot);
            bufs[i].Used = 0;
        }
        Sys.Close(cl[ci].Slot);
        cl[ci].State = 0; cl[ci].Bufs = 0;
    }

    // ------------------------------------------------------------ main

    public const ulong ServerMemVa = Abi.MapLow + (1UL << 35);

    static void Main()
    {
        Sys.InitArgs();
        bool writes = Sys.Argc >= 2 && Sys.Argv[1][0] == (byte)'-' && Sys.Argv[1][1] == (byte)'w';
        if (Sys.NHandles < 2) Fail("needs a Dev handle in slot 0 and the master channel in slot 1", -1);

        // Allocate server structures (4 pages = 16 KiB total) via OpMemCreate to avoid giant stackalloc
        int mh = Sys.MemCreate(4, false);
        if (mh < 0) Fail("MemCreate server memory", mh);
        int mrc = Sys.MemMap(mh, ServerMemVa, true);
        if (mrc < 0) Fail("MemMap server memory", mrc);

        byte* p = (byte*)ServerMemVa;
        cl = (Client*)p;                       // 8 * 40 = 320 B
        bufs = (BufRec*)(p + 512);             // 24 * 16 = 384 B
        reqs = (Req*)(p + 1024);               // 32 * 20 = 640 B
        frames = (ulong*)(p + 2048);           // 24 * 64 * 8 = 12,288 B (up to 14,336 B)

        NvmeCtl ctl = default;
        nv = &ctl;

        Err e = NvmeDrv.Init(nv, 0);
        if (e != Err.Ok) Fail("NvmeDrv.Init", (int)e);

        cl[0].Slot = 1; cl[0].State = 1; cl[0].Lo = 0; cl[0].Len = nv->NsLbas; cl[0].Rw = writes ? 1u : 0u;

        Sys.Print("blkd: "); Sys.Print(nv->Model);
        Sys.Print(", "); Sys.PrintI((long)nv->NsLbas); Sys.Print(" blocks of "); Sys.PrintI(nv->LbaSize);
        Sys.Print(nv->Irq >= 0 ? ", MSI-X" : ", polled");
        Sys.Print(writes ? ", writes ENABLED\n" : ", read-only\n");

        uint* rec = stackalloc uint[16];
        while (true)
        {
            if (nv->Irq >= 0) Sys.IrqAck(nv->Irq);
            Complete();

            int live = 0;
            for (int ci = 0; ci < MaxClients; ci++)
            {
                if (cl[ci].State == 2 && cl[ci].Out == 0) Cleanup(ci);
                if (cl[ci].State == 0) continue;
                live++;
                if (cl[ci].State != 1) continue;
                while (nv->Inflight < nv->Depth)
                {
                    int r = Sys.ChanRecv(cl[ci].Slot, rec);
                    if (r == 1) { Dispatch(ci, rec); if (cl[ci].State != 1) break; continue; }
                    if (r == Abi.EClosed) cl[ci].State = 2;
                    break;
                }
            }
            if (live == 0) break;

            if (nv->Irq < 0 && nv->Inflight != 0) { Sys.Sleep(1); continue; }

            ulong mask = 0;
            if (nv->Irq >= 0 && nv->Inflight != 0) mask |= 1UL << nv->Irq;
            if (nv->Inflight < nv->Depth)
                for (int ci = 0; ci < MaxClients; ci++)
                    if (cl[ci].State == 1) mask |= 1UL << cl[ci].Slot;
            if (mask == 0) { Sys.Sleep(1); continue; }
            Sys.WaitAny(mask);
        }

        NvmeDrv.Stop(nv);
        Sys.Print("blkd: no clients left, exit\n");
        Sys.Exit(0);
    }
}