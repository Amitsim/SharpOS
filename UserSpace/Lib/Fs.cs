using System;

namespace UserSpace;

// File system protocol (Phase 4b), spoken to fatd.
// A connection is a channel plus ONE shared buffer (a Mem object the client registers with OpAttach). Names go in
// through the buffer and file data / directory records come back through it, so paths can be 255 bytes long and a
// message never carries bulk data.
//
// Nodes are small integers, private to the connection (an index into a per-client table), and 0 is the root the
// connection starts with. There is no ".." and no '/' in a lookup name: a client can only reach what it has walked to.
//
//   request  Type = op, payload = FsReq (24 bytes)       reply  Type = op | Reply, payload = FsRep (24 bytes)
//   OpAttach   handle = Mem (Read|Write)                 -> 0
//   OpLookup   Node = dir, BufOff/Len = name in buffer   -> Status = new node, A0 = size, A1 = attr (0x10 = directory)
//   OpRead     Node, Off = file offset, Len, BufOff      -> Status = bytes read (0 = EOF); data is in the buffer at BufOff
//   OpReadDir  Node, Off = cookie (0 first), BufOff      -> Status 1 = a 272-byte record {size u32, attr u32, nameLen u32, name[]}
//                                                           is in the buffer, A0 = next cookie; 0 = end
//   OpClose    Node                                      -> 0
//   OpConnect  -                                         -> reply carries a NEW channel end to the same volume (own nodes, own buffer)
//   Phase 4c (only when the volume is writable; otherwise ERoFs; OpAttach's reply A0 = 1 says it is):
//   OpCreate   Node = dir, BufOff/Len = name, Off bit0 = directory -> Status = new node, A1 = attr (size 0)
//   OpWrite    Node, Off = file offset (<= size, no holes), Len, BufOff (data is in the buffer) -> Status = bytes written
//   OpTrunc    Node, Off = new size (shrink only)                  -> 0
//   OpUnlink   Node = dir, BufOff/Len = name, Off bit0 = rmdir     -> 0 (ENotEmpty for a directory with entries)
//   OpSync     -                                                   -> 0 once the block server has flushed the device

public static class Fs
{
    public const uint OpAttach = 1, OpLookup = 2, OpRead = 3, OpReadDir = 4, OpClose = 5, OpConnect = 6,
                      OpCreate = 7, OpWrite = 8, OpTrunc = 9, OpUnlink = 10, OpSync = 11;
    public const uint Reply = 0x80;
    public const ulong ClientBufVa = Abi.MapLow + (1UL << 37);
}

public unsafe struct FsReq { public uint Tag, Node; public ulong Off; public uint Len, BufOff; }   // 24 bytes
public unsafe struct FsRep { public uint Tag; public int Status; public ulong A0, A1; }              // 24 bytes

public unsafe struct FsConn
{
    public int Ch, BufH;
    public byte* Buf;
    public uint Pages, Tag, Rw;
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

    // ch = a channel to fatd (as handed over by init). Creates the shared buffer and attaches it.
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
        c->BufH = h; c->Buf = (byte*)Fs.ClientBufVa; c->Pages = pages; c->Rw = (uint)r.A0;
        return 0;
    }

    // One path component below dir. Returns the new node or a negative error.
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

    // NUL-terminated path with '/' separators, from the root. Returns a node (0 = the root itself).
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

    // Up to len bytes at file offset off into dst (len may exceed the buffer: it loops). Returns bytes read.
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

    // 1 = rec (272 bytes) filled and *cookie advanced, 0 = end, negative = error.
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

    // ---------------------------------------------------------------- write side (Phase 4c)

    // Walks all components but the last. *leaf / *leafLen = the last component (points into path).
    // Returns the parent node (0 = root, otherwise Close it) or a negative error.
    public static int OpenParent(FsConn* c, byte* path, byte** leaf, uint* leafLen)
    {
        byte* end = path;
        while (*end != 0) end++;
        while (end > path && end[-1] == (byte)'/') end--;
        byte* ls = end;
        while (ls > path && ls[-1] != (byte)'/') ls--;
        if (end == ls) return Abi.EInval;
        *leaf = ls; *leafLen = (uint)(end - ls);

        uint cur = 0;
        byte* p = path;
        while (p < ls)
        {
            while (p < ls && *p == (byte)'/') p++;
            if (p >= ls) break;
            byte* s = p;
            while (p < ls && *p != (byte)'/') p++;
            int n = Lookup(c, cur, s, (uint)(p - s), null, null);
            Close(c, cur);
            if (n < 0) return n;
            cur = (uint)n;
        }
        return (int)cur;
    }

    // New file or directory below dir. Returns its node.
    public static int Create(FsConn* c, uint dir, byte* name, uint len, bool isDir)
    {
        if (len == 0 || len > 255 || len > c->Pages * 4096) return Abi.ERange;
        for (uint i = 0; i < len; i++) c->Buf[i] = name[i];
        FsReq q = default; FsRep r = default;
        q.Node = dir; q.BufOff = 0; q.Len = len; q.Off = isDir ? 1UL : 0UL;
        return Call(c, Fs.OpCreate, &q, &r);
    }

    // len bytes at file offset off. Returns bytes written (may be short when the disk is full) or a negative error.
    public static int Write(FsConn* c, uint node, ulong off, byte* src, uint len)
    {
        uint chunk = c->Pages * 4096;
        uint total = 0;
        while (total < len)
        {
            uint n = len - total;
            if (n > chunk) n = chunk;
            for (uint i = 0; i < n; i++) c->Buf[i] = src[total + i];
            FsReq q = default; FsRep r = default;
            q.Node = node; q.Off = off + total; q.Len = n; q.BufOff = 0;
            int rc = Call(c, Fs.OpWrite, &q, &r);
            if (rc < 0) return total > 0 ? (int)total : rc;
            total += (uint)rc;
            if ((uint)rc < n) break;
        }
        return (int)total;
    }

    public static int Truncate(FsConn* c, uint node, ulong size)
    {
        FsReq q = default; FsRep r = default;
        q.Node = node; q.Off = size;
        return Call(c, Fs.OpTrunc, &q, &r);
    }

    public static int Unlink(FsConn* c, uint dir, byte* name, uint len, bool rmdir)
    {
        if (len == 0 || len > 255 || len > c->Pages * 4096) return Abi.ERange;
        for (uint i = 0; i < len; i++) c->Buf[i] = name[i];
        FsReq q = default; FsRep r = default;
        q.Node = dir; q.BufOff = 0; q.Len = len; q.Off = rmdir ? 1UL : 0UL;
        return Call(c, Fs.OpUnlink, &q, &r);
    }

    public static int Sync(FsConn* c)
    {
        FsReq q = default; FsRep r = default;
        return Call(c, Fs.OpSync, &q, &r);
    }

    // A fresh channel to the same volume (init uses it to hand a client its own connection).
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