using System;

namespace UserSpace;

// Block protocol (Phase 4a). One channel = one capability: a slice [Lo, Lo+Len) of the disk, read-only or read-write.
// The server (blkd) enforces the range and the rights, so a client cannot reach outside its slice, and nobody
// can write unless blkd was started with -w AND the channel was created writable.
//
// Messages are one request per channel message (payload <= 48 bytes), replies come in any order, matched by Tag.
//   request  Type = op,          payload = BlkReq (40 bytes)
//   reply    Type = op | Reply,  payload = BlkRep (32 bytes)
//
//   OpInfo   -                                   -> A0 = lbaSize | rw << 32, A1 = blocks in the slice, A2 = max blocks per request
//   OpReg    handle = Mem object (needs Read|Write, copied, not moved)
//                                                -> A0 = buffer id, A1 = pages.  The server pins it for the device ONCE.
//   OpUnreg  Buf                                 -> 0 (EBusy while a request still uses it)
//   OpRead   Buf, Lba, Count, Off                -> 0 or a negative error. Data lands in buffer Buf at byte Off (multiple of 4096).
//   OpWrite  same, data is taken from the buffer (needs a read-write slice)
//   OpFlush  -                                   -> 0 (read-write slice only)
//   OpSlice  A0 = lba, A1 = count (0 = to the end), Off = flags (SliceRw)
//                                                -> reply carries the new channel end (a sub-slice, rights only shrink)
// A client may have MaxOut requests in flight. Bulk data never travels in a message (registered buffers, like io_uring
// fixed buffers). A client that does not read its replies fills its 16-message queue and is cut off.

public static class Blk
{
    public const uint OpInfo = 1, OpReg = 2, OpUnreg = 3, OpRead = 4, OpWrite = 5, OpFlush = 6, OpSlice = 7;
    public const uint Reply = 0x80;
    public const uint MaxOut = 8;
    public const uint SliceRw = 1;
}

public unsafe struct BlkReq { public uint Tag, Buf; public ulong Lba; public uint Count, Off; public ulong A0, A1; }   // 40 bytes
public unsafe struct BlkRep { public uint Tag; public int Status; public ulong A0, A1, A2; }                            // 32 bytes

public unsafe struct BlkConn
{
    public int Ch;                   // channel slot
    public uint LbaSize, Rw, MaxBlocks, Tag;
    public ulong Lbas;               // blocks in the slice
    public int BufId, BufH;          // registered buffer
    public byte* Va;                 // where it is mapped in this process
    public uint Pages;
}

// Synchronous client: one request at a time. Every function returns 0 / a count, or a negative Abi.E* code.
public static unsafe class BlkClient
{
    public const ulong BufVa = Abi.MapLow + (1UL << 36);
    static uint tagSeq;

    static int Roundtrip(int ch, uint op, BlkReq* q, int sendH, BlkRep* rep, int* gotH)
    {
        int rc = Sys.ChanSendH(ch, q, sizeof(BlkReq), op, sendH, 0);
        if (rc < 0) return rc;

        uint* rec = stackalloc uint[16];
        while (true)
        {
            int r = Sys.ChanRecv(ch, rec);
            if (r == 1)
            {
                int hs = rec[2] == 0xFFFFFFFF ? -1 : (int)rec[2];
                BlkRep* p = (BlkRep*)(rec + 4);
                if (rec[0] == (op | Blk.Reply) && p->Tag == q->Tag)
                {
                    *rep = *p;
                    if (gotH != null) *gotH = hs; else if (hs >= 0) Sys.Close(hs);
                    return 0;
                }
                if (hs >= 0) Sys.Close(hs);                     // stray reply
                continue;
            }
            if (r < 0) return r;                                // EClosed: the server is gone
            Sys.ChanWait(ch);
        }
    }

    public static int Info(BlkConn* c, int ch)
    {
        *c = default;
        c->Ch = ch; c->BufId = -1; c->BufH = -1;
        BlkReq q = default; BlkRep r = default;
        q.Tag = ++tagSeq;
        int rc = Roundtrip(ch, Blk.OpInfo, &q, -1, &r, null);
        if (rc < 0) return rc;
        if (r.Status < 0) return r.Status;
        c->LbaSize = (uint)r.A0; c->Rw = (uint)(r.A0 >> 32);
        c->Lbas = r.A1; c->MaxBlocks = (uint)r.A2;
        return 0;
    }

    // Makes a buffer of `pages` pages, maps it at va and registers it with the server.
    public static int Register(BlkConn* c, uint pages, ulong va)
    {
        int h = Sys.MemCreate(pages);
        if (h < 0) return h;
        int rc = Sys.MemMap(h, va, true);
        if (rc < 0) { Sys.Close(h); return rc; }

        BlkReq q = default; BlkRep r = default;
        q.Tag = ++tagSeq;
        rc = Roundtrip(c->Ch, Blk.OpReg, &q, h, &r, null);
        if (rc < 0 || r.Status < 0) { Sys.Close(h); return rc < 0 ? rc : r.Status; }
        c->BufH = h; c->BufId = (int)r.A0; c->Va = (byte*)va; c->Pages = pages;
        return 0;
    }

    public static int Unregister(BlkConn* c)
    {
        if (c->BufId < 0) return 0;
        BlkReq q = default; BlkRep r = default;
        q.Tag = ++tagSeq; q.Buf = (uint)c->BufId;
        int rc = Roundtrip(c->Ch, Blk.OpUnreg, &q, -1, &r, null);
        if (rc < 0) return rc;
        if (r.Status < 0) return r.Status;
        Sys.Close(c->BufH);
        c->BufId = -1; c->BufH = -1; c->Va = null; c->Pages = 0;
        return 0;
    }

    static int Io(BlkConn* c, uint op, ulong lba, uint count, uint off)
    {
        BlkReq q = default; BlkRep r = default;
        q.Tag = ++tagSeq; q.Buf = (uint)c->BufId; q.Lba = lba; q.Count = count; q.Off = off;
        int rc = Roundtrip(c->Ch, op, &q, -1, &r, null);
        return rc < 0 ? rc : r.Status;
    }

    // Data goes to / comes from the registered buffer at byte offset off (multiple of 4096).
    public static int Read(BlkConn* c, ulong lba, uint count, uint off) => Io(c, Blk.OpRead, lba, count, off);
    public static int Write(BlkConn* c, ulong lba, uint count, uint off) => Io(c, Blk.OpWrite, lba, count, off);

    public static int Flush(BlkConn* c)
    {
        BlkReq q = default; BlkRep r = default;
        q.Tag = ++tagSeq;
        int rc = Roundtrip(c->Ch, Blk.OpFlush, &q, -1, &r, null);
        return rc < 0 ? rc : r.Status;
    }

    // Asks the server on channel ch for a sub-slice. *newCh = the new channel end (a slot in this process).
    public static int Slice(int ch, ulong lba, ulong count, bool rw, int* newCh)
    {
        BlkReq q = default; BlkRep r = default;
        q.Tag = ++tagSeq; q.A0 = lba; q.A1 = count; q.Off = rw ? Blk.SliceRw : 0;
        int h = -1;
        int rc = Roundtrip(ch, Blk.OpSlice, &q, -1, &r, &h);
        if (rc < 0) return rc;
        if (r.Status < 0) { if (h >= 0) Sys.Close(h); return r.Status; }
        if (h < 0) return Abi.EInval;
        *newCh = h;
        return 0;
    }
}