using System;

namespace UserSpace;

public static class Fs
{
    public const uint OpAttach = 1, OpLookup = 2, OpRead = 3, OpReadDir = 4, OpClose = 5, OpConnect = 6;
    public const uint Reply = 0x80;
    public const ulong ClientBufVa = Abi.MapLow + (1UL << 37);
}

public unsafe struct FsReq { public uint Tag, Node; public ulong Off; public uint Len, BufOff; }
public unsafe struct FsRep { public uint Tag; public int Status; public ulong A0, A1; }

public unsafe struct FsConn
{
    public int Ch, BufH;
    public byte* Buf;
    public uint Pages, Tag;
}

public static unsafe class FsClient
{
    static int Roundtrip(FsConn* c, uint op, FsReq* q, int sendH, FsRep* rep, int* gotH)
    {
        q->Tag = ++c->Tag;
        int rc = Sys.ChanSendH(c->Ch, q, sizeof(FsReq), op, sendH, 0);
        if (rc < 0) return rc;

        uint* rec = stackalloc uint[16];
        while (true)
        {
            int r = Sys.ChanRecv(c->Ch, rec);
            if (r == 1)
            {
                int hs = rec[2] == 0xFFFFFFFF ? -1 : (int)rec[2];
                FsRep* p = (FsRep*)(rec + 4);
                if (rec[0] == (op | Fs.Reply) && p->Tag == q->Tag)
                {
                    *rep = *p;
                    if (gotH != null) *gotH = hs; else if (hs >= 0) Sys.Close(hs);
                    return 0;
                }
                if (hs >= 0) Sys.Close(hs);
                continue;
            }
            if (r < 0) return r;
            Sys.ChanWait(c->Ch);
        }
    }

    static int Call(FsConn* c, uint op, FsReq* q, FsRep* r)
    {
        int rc = Roundtrip(c, op, q, -1, r, null);
        return rc < 0 ? rc : r->Status;
    }

    public static int Attach(FsConn* c, int ch, uint pages)
    {
        *c = default;
        c->Ch = ch; c->BufH = -1;
        int h = Sys.MemCreate(pages);
        if (h < 0) return h;
        int rc = Sys.MemMap(h, Fs.ClientBufVa, true);
        if (rc < 0) { Sys.Close(h); return rc; }

        FsReq q = default; FsRep r = default;
        rc = Roundtrip(c, Fs.OpAttach, &q, h, &r, null);
        if (rc < 0 || r.Status < 0) { Sys.Close(h); return rc < 0 ? rc : r.Status; }
        c->BufH = h; c->Buf = (byte*)Fs.ClientBufVa; c->Pages = pages;
        return 0;
    }

    public static int Lookup(FsConn* c, uint dir, byte* name, uint len, ulong* size, uint* attr)
    {
        if (len == 0 || len > 255 || len > c->Pages * 4096) return Abi.ERange;
        for (uint i = 0; i < len; i++) c->Buf[i] = name[i];
        FsReq q = default; FsRep r = default;
        q.Node = dir; q.BufOff = 0; q.Len = len;
        int rc = Call(c, Fs.OpLookup, &q, &r);
        if (rc < 0) return rc;
        if (size != null) *size = r.A0;
        if (attr != null) *attr = (uint)r.A1;
        return rc;
    }

    public static int Close(FsConn* c, uint node)
    {
        if (node == 0) return 0;
        FsReq q = default; FsRep r = default;
        q.Node = node;
        return Call(c, Fs.OpClose, &q, &r);
    }

    public static int Open(FsConn* c, byte* path, ulong* size, uint* attr)
    {
        uint cur = 0;
        if (size != null) *size = 0;
        if (attr != null) *attr = 0x10;
        byte* p = path;
        while (true)
        {
            while (*p == (byte)'/') p++;
            if (*p == 0) return (int)cur;
            byte* s = p;
            while (*p != 0 && *p != (byte)'/') p++;
            int n = Lookup(c, cur, s, (uint)(p - s), size, attr);
            Close(c, cur);
            if (n < 0) return n;
            cur = (uint)n;
        }
    }

    public static int Read(FsConn* c, uint node, ulong off, byte* dst, uint len)
    {
        uint chunk = c->Pages * 4096;
        uint total = 0;
        while (total < len)
        {
            uint n = len - total;
            if (n > chunk) n = chunk;
            FsReq q = default; FsRep r = default;
            q.Node = node; q.Off = off + total; q.Len = n; q.BufOff = 0;
            int rc = Call(c, Fs.OpRead, &q, &r);
            if (rc < 0) return rc;
            if (rc == 0) break;
            for (int i = 0; i < rc; i++) dst[total + (uint)i] = c->Buf[i];
            total += (uint)rc;
            if ((uint)rc < n) break;
        }
        return (int)total;
    }

    public static int ReadDir(FsConn* c, uint node, ulong* cookie, byte* rec)
    {
        FsReq q = default; FsRep r = default;
        q.Node = node; q.Off = *cookie; q.BufOff = 0;
        int rc = Roundtrip(c, Fs.OpReadDir, &q, -1, &r, null);
        if (rc < 0) return rc;
        if (r.Status <= 0) return r.Status;
        for (int i = 0; i < 272; i++) rec[i] = c->Buf[i];
        *cookie = r.A0;
        return 1;
    }

    public static int Connect(int ch, int* newCh)
    {
        FsConn t = default;
        t.Ch = ch;
        FsReq q = default; FsRep r = default;
        int h = -1;
        int rc = Roundtrip(&t, Fs.OpConnect, &q, -1, &r, &h);
        if (rc < 0) return rc;
        if (r.Status < 0) { if (h >= 0) Sys.Close(h); return r.Status; }
        if (h < 0) return Abi.EInval;
        *newCh = h;
        return 0;
    }
}