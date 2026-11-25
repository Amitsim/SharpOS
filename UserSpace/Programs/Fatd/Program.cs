using System;

namespace UserSpace.Fatd;

// Phase 4b/4c: FAT32 file server on top of a block slice.
//   fatd.elf    slot 0 = block channel (a slice that starts at the FAT boot sector, from blkd),
//               slot 1 = the master file channel (moved). More connections come from OpConnect.
// Protocol: see Fs.cs. Single threaded, synchronous block I/O: fatd waits for blkd, blkd never waits for fatd,
// and the kernel is not involved, so there is no lock inversion (the reason this is not done in the kernel's Fat.cs).
//
// Buffer pages of the block connection: pages 0..15 = one cluster (<= 64 KiB), page 16 = one FAT sector,
// page 17 = staging for small writes. The write path is in FatdWrite.cs (read-write only on a writable slice).

unsafe struct FsCl
{
    public int Slot, BufH;
    public uint State, Pages;
    public byte* Buf;                    // the client's shared buffer, mapped here
    public fixed uint NUsed[32];
    public fixed uint NClu[32];
    public fixed uint NSize[32];
    public fixed uint NAttr[32];
    public fixed uint NCur[32];          // cached position in the chain, for sequential reads
    public fixed uint NCurIdx[32];
    public fixed uint NDirClu[32];       // where the node's directory entry lives (cluster, slot in it)
    public fixed uint NDirIdx[32];
    public fixed uint NEpoch[32];        // value of `epoch` when the cached fields were read
}

static unsafe partial class Program
{
    const int MaxClients = 8, MaxNodes = 32;
    const ulong BlkVa = Abi.MapLow + (1UL << 36);                 // block buffer (BlkClient.BufVa)
    const ulong ClientBase = Abi.MapLow + (1UL << 38);            // client buffers: one 16 MiB window each

    static BlkConn* b;
    static FsCl* cl;
    static byte* nm;                                              // decoded entry name (NUL terminated)
    static byte* lfn;

    // volume
    static uint lbs, bps, spc, cb, clusters, root;
    static ulong fatOff, dataOff, fatSec;      // no static initializers under --stdlib:zero: Mount() sets fatSec
    static uint cbufClu, walkDir, walkIdx, walkClu;
    static byte* cbuf;
    static byte* fbuf;
    static bool lfnOk;
    static uint lfnCount;
    static byte lfnSum;

    static void Fail(string what, int rc)
    {
        Sys.Print("fatd: "); Sys.Print(what); Sys.Print(" failed, rc "); Sys.PrintI(rc); Sys.Print("\n");
        Sys.Exit(1);
    }

    // ------------------------------------------------------------ FAT access through the block connection

    static bool ReadCluster(uint c)
    {
        if (c < 2 || c >= clusters + 2) return false;
        if (cbufClu == c) return true;
        cbufClu = 0;
        ulong byteOff = dataOff + (ulong)(c - 2) * cb;
        if (BlkClient.Read(b, byteOff / lbs, cb / lbs, 0) != 0) return false;
        cbufClu = c;
        return true;
    }

    // Next cluster in the chain, 0 at the end / on error (ioErr is set on error).
    static uint Next(uint c)
    {
        if (LoadFat((ulong)c * 4 / bps) != 0) return 0;
        uint v = *(uint*)(fbuf + (c * 4) % bps) & 0x0FFFFFFFu;
        if (v < 2 || v >= clusters + 2) return 0;
        return v;
    }

    // ------------------------------------------------------------ names (same rules as the kernel's Fat.Dir.cs)

    static byte Low(byte c) => (c >= (byte)'A' && c <= (byte)'Z') ? (byte)(c + 32) : c;

    static bool NameEq(byte* a, byte* w, int n)
    {
        for (int i = 0; i < n; i++)
            if (a[i] == 0 || Low(a[i]) != Low(w[i])) return false;
        return a[n] == 0;
    }

    static byte Sum(byte* e)
    {
        byte s = 0;
        for (int i = 0; i < 11; i++) s = (byte)((((s & 1) != 0) ? 0x80 : 0) + (s >> 1) + e[i]);
        return s;
    }

    static void LfnPart(byte* e)
    {
        uint ord = e[0];
        if ((ord & 0x40) != 0)
        {
            lfnCount = ord & 0x3F;
            lfnSum = e[13];
            lfnOk = lfnCount >= 1 && lfnCount <= 20;
            for (int i = 0; i < 272; i++) lfn[i] = 0;
        }
        if (!lfnOk || e[13] != lfnSum) { lfnOk = false; return; }
        uint idx = ord & 0x3F;
        if (idx < 1 || idx > lfnCount) { lfnOk = false; return; }

        byte* d = lfn + (idx - 1) * 13;
        for (int k = 0; k < 13; k++)
        {
            int off = k < 5 ? 1 + k * 2 : (k < 11 ? 14 + (k - 5) * 2 : 28 + (k - 11) * 2);
            uint lo = e[off], hi = e[off + 1];
            if (lo == 0xFF && hi == 0xFF) d[k] = 0;
            else d[k] = hi != 0 ? (byte)'?' : (byte)lo;
        }
    }

    static void BuildName(byte* e)
    {
        if (lfnOk && Sum(e) == lfnSum)
        {
            int n = 0;
            while (n < 260 && lfn[n] != 0) { nm[n] = lfn[n]; n++; }
            nm[n] = 0;
            lfnOk = false;
            return;
        }
        lfnOk = false;
        byte flags = e[12];
        int p = 0, bl = 8;
        while (bl > 0 && e[bl - 1] == ' ') bl--;
        for (int i = 0; i < bl; i++)
        {
            byte c = e[i];
            if (i == 0 && c == 0x05) c = 0xE5;
            nm[p++] = (flags & 8) != 0 ? Low(c) : c;
        }
        int el = 3;
        while (el > 0 && e[8 + el - 1] == ' ') el--;
        if (el > 0)
        {
            nm[p++] = (byte)'.';
            for (int i = 0; i < el; i++)
            {
                byte c = e[8 + i];
                nm[p++] = (flags & 16) != 0 ? Low(c) : c;
            }
        }
        nm[p] = 0;
    }

    // ------------------------------------------------------------ directories

    // 1 = an entry (name in nm), 0 = end of the directory, -1 = I/O error. *idx = index of the next 32-byte slot.
    // LFN parts are consumed in the same call, so a cookie always points after a short entry.
    static int NextEntry(uint dirClu, uint* idx, uint* attr, uint* clu, uint* size)
    {
        uint per = cb / 32;
        lfnOk = false;
        locN = 0;
        while (true)
        {
            uint ci = *idx / per;
            if (!(walkDir == dirClu && walkIdx <= ci && walkClu >= 2)) { walkDir = dirClu; walkIdx = 0; walkClu = dirClu; }
            while (walkIdx < ci)
            {
                uint n = Next(walkClu);
                if (n == 0) return 0;
                walkClu = n; walkIdx++;
            }
            if (!ReadCluster(walkClu)) return -1;

            byte* e = cbuf + (*idx % per) * 32;
            byte first = e[0];
            if (first == 0) return 0;
            uint slotI = *idx % per;
            (*idx)++;
            if (first == 0xE5) { lfnOk = false; locN = 0; continue; }
            byte a = e[11];
            if (a == 0x0F)
            {
                if ((first & 0x40) != 0) locN = 0;
                LfnPart(e);
                if (locN < 21) { locClu[locN] = walkClu; locIdx[locN] = slotI; locN++; }
                continue;
            }
            if ((a & 8) != 0) { lfnOk = false; locN = 0; continue; }

            BuildName(e);
            if (nm[0] == (byte)'.' && (nm[1] == 0 || (nm[1] == (byte)'.' && nm[2] == 0))) { locN = 0; continue; }
            if (locN < 22) { locClu[locN] = walkClu; locIdx[locN] = slotI; locN++; }
            lastDirClu = walkClu; lastDirIdx = slotI;
            *attr = a;
            *clu = ((uint)(*(ushort*)(e + 20)) << 16) | *(ushort*)(e + 26);
            *size = *(uint*)(e + 28);
            return 1;
        }
    }

    static int Lookup(uint dirClu, byte* want, int wl, uint* attr, uint* clu, uint* size)
    {
        uint idx = 0;
        while (true)
        {
            int r = NextEntry(dirClu, &idx, attr, clu, size);
            if (r <= 0) return r == 0 ? Abi.ENoEnt : Abi.EIo;
            if (NameEq(nm, want, wl)) return 0;
        }
    }

    // ------------------------------------------------------------ requests

    static void Rep(FsCl* c, uint op, uint tag, int status, ulong a0, ulong a1, int hslot)
    {
        if (c->State != 1) return;
        FsRep r = default;
        r.Tag = tag; r.Status = status; r.A0 = a0; r.A1 = a1;
        if (Sys.ChanSendH(c->Slot, &r, sizeof(FsRep), op | Fs.Reply, hslot, 0) < 0) c->State = 2;
    }

    static bool NodeOk(FsCl* c, uint n) => n < MaxNodes && c->NUsed[n] != 0;
    static uint DirClu(FsCl* c, uint n) { uint v = c->NClu[n]; return v < 2 ? root : v; }
    static bool InBuf(FsCl* c, uint off, uint len) => c->Buf != null && (ulong)off + len <= (ulong)c->Pages * 4096;

    static void OnAttach(FsCl* c, int ci, FsReq* q, int hs)
    {
        if (hs < 0) { Rep(c, Fs.OpAttach, q->Tag, Abi.EInval, 0, 0, -1); return; }
        if (c->Buf != null) { Sys.Close(hs); Rep(c, Fs.OpAttach, q->Tag, Abi.EBusy, 0, 0, -1); return; }
        uint* info = stackalloc uint[4];
        if (Sys.HandleInfo(hs, info) < 0 || info[0] != 4 || info[2] == 0 || info[2] > 256)      // 4 = Mem, <= 1 MiB
        { Sys.Close(hs); Rep(c, Fs.OpAttach, q->Tag, Abi.EType, 0, 0, -1); return; }
        ulong va = ClientBase + (ulong)ci * (1UL << 24);
        int rc = Sys.MemMap(hs, va, true);
        if (rc < 0) { Sys.Close(hs); Rep(c, Fs.OpAttach, q->Tag, rc, 0, 0, -1); return; }
        c->BufH = hs; c->Buf = (byte*)va; c->Pages = info[2];
        Rep(c, Fs.OpAttach, q->Tag, 0, rw ? 1UL : 0UL, 0, -1);
    }

    static void OnLookup(FsCl* c, FsReq* q)
    {
        if (!NodeFresh(c, q->Node)) { Rep(c, Fs.OpLookup, q->Tag, Abi.EBadObj, 0, 0, -1); return; }
        if ((c->NAttr[q->Node] & 0x10) == 0) { Rep(c, Fs.OpLookup, q->Tag, Abi.EType, 0, 0, -1); return; }
        if (q->Len == 0 || q->Len > 255 || !InBuf(c, q->BufOff, q->Len)) { Rep(c, Fs.OpLookup, q->Tag, Abi.ERange, 0, 0, -1); return; }

        byte* name = stackalloc byte[264];
        int n = (int)q->Len;
        for (int i = 0; i < n; i++)
        {
            byte ch = c->Buf[q->BufOff + (uint)i];
            if (ch == (byte)'/' || ch == (byte)'\\' || ch == 0) { Rep(c, Fs.OpLookup, q->Tag, Abi.EInval, 0, 0, -1); return; }
            name[i] = ch;
        }
        name[n] = 0;
        if ((n == 1 && name[0] == (byte)'.') || (n == 2 && name[0] == (byte)'.' && name[1] == (byte)'.'))
        { Rep(c, Fs.OpLookup, q->Tag, Abi.EInval, 0, 0, -1); return; }

        uint attr = 0, clu = 0, size = 0;
        int rc = Lookup(DirClu(c, q->Node), name, n, &attr, &clu, &size);
        if (rc < 0) { Rep(c, Fs.OpLookup, q->Tag, rc, 0, 0, -1); return; }

        int id = AllocNode(c, clu, size, attr, lastDirClu, lastDirIdx);
        if (id < 0) { Rep(c, Fs.OpLookup, q->Tag, Abi.EFull, 0, 0, -1); return; }
        Rep(c, Fs.OpLookup, q->Tag, id, size, attr, -1);
    }

    static void OnRead(FsCl* c, FsReq* q)
    {
        uint node = q->Node;
        if (!NodeFresh(c, node)) { Rep(c, Fs.OpRead, q->Tag, Abi.EBadObj, 0, 0, -1); return; }
        if ((c->NAttr[node] & 0x10) != 0) { Rep(c, Fs.OpRead, q->Tag, Abi.EType, 0, 0, -1); return; }
        if (!InBuf(c, q->BufOff, q->Len)) { Rep(c, Fs.OpRead, q->Tag, Abi.ERange, 0, 0, -1); return; }

        uint size = c->NSize[node];
        ulong off = q->Off;
        if (off >= size || q->Len == 0) { Rep(c, Fs.OpRead, q->Tag, 0, 0, 0, -1); return; }
        uint want = q->Len;
        if (want > size - (uint)off) want = size - (uint)off;

        uint idx = (uint)(off / cb);
        uint cl0 = c->NClu[node], ci = 0;
        if (c->NCur[node] >= 2 && c->NCurIdx[node] <= idx) { cl0 = c->NCur[node]; ci = c->NCurIdx[node]; }
        if (cl0 < 2) { Rep(c, Fs.OpRead, q->Tag, Abi.EIo, 0, 0, -1); return; }
        while (ci < idx)
        {
            cl0 = Next(cl0);
            if (cl0 == 0) { Rep(c, Fs.OpRead, q->Tag, Abi.EIo, 0, 0, -1); return; }
            ci++;
        }

        uint inOff = (uint)(off % cb), done = 0;
        byte* dst = c->Buf + q->BufOff;
        while (true)
        {
            if (!ReadCluster(cl0)) { Rep(c, Fs.OpRead, q->Tag, done > 0 ? (int)done : Abi.EIo, 0, 0, -1); return; }
            c->NCur[node] = cl0; c->NCurIdx[node] = ci;
            uint take = cb - inOff;
            if (take > want - done) take = want - done;
            for (uint i = 0; i < take; i++) dst[done + i] = cbuf[inOff + i];
            done += take;
            inOff = 0;
            if (done == want) break;
            cl0 = Next(cl0);
            if (cl0 == 0) break;
            ci++;
        }
        Rep(c, Fs.OpRead, q->Tag, (int)done, 0, 0, -1);
    }

    static void OnReadDir(FsCl* c, FsReq* q)
    {
        if (!NodeFresh(c, q->Node)) { Rep(c, Fs.OpReadDir, q->Tag, Abi.EBadObj, 0, 0, -1); return; }
        if ((c->NAttr[q->Node] & 0x10) == 0) { Rep(c, Fs.OpReadDir, q->Tag, Abi.EType, 0, 0, -1); return; }
        if (!InBuf(c, q->BufOff, 272) || q->Off > 0xFFFFFF) { Rep(c, Fs.OpReadDir, q->Tag, Abi.ERange, 0, 0, -1); return; }

        uint idx = (uint)q->Off, attr = 0, clu = 0, size = 0;
        int r = NextEntry(DirClu(c, q->Node), &idx, &attr, &clu, &size);
        if (r < 0) { Rep(c, Fs.OpReadDir, q->Tag, Abi.EIo, 0, 0, -1); return; }
        if (r == 0) { Rep(c, Fs.OpReadDir, q->Tag, 0, idx, 0, -1); return; }

        byte* rec = c->Buf + q->BufOff;
        for (int i = 0; i < 272; i++) rec[i] = 0;
        uint k = 0;
        while (k < 255 && nm[k] != 0) { rec[12 + k] = nm[k]; k++; }
        *(uint*)rec = size;
        *(uint*)(rec + 4) = attr;
        *(uint*)(rec + 8) = k;
        Rep(c, Fs.OpReadDir, q->Tag, 1, idx, 0, -1);
    }

    static void OnClose(FsCl* c, FsReq* q)
    {
        if (q->Node == 0 || !NodeOk(c, q->Node)) { Rep(c, Fs.OpClose, q->Tag, Abi.EBadObj, 0, 0, -1); return; }
        c->NUsed[q->Node] = 0;
        Rep(c, Fs.OpClose, q->Tag, 0, 0, 0, -1);
    }

    static void NewClient(FsCl* c, int slot)
    {
        c->Slot = slot; c->State = 1; c->BufH = -1; c->Buf = null; c->Pages = 0;
        for (int i = 0; i < MaxNodes; i++) c->NUsed[i] = 0;
        c->NUsed[0] = 1; c->NClu[0] = root; c->NSize[0] = 0; c->NAttr[0] = 0x10; c->NCur[0] = 0; c->NCurIdx[0] = 0; c->NEpoch[0] = epoch;
    }

    static void OnConnect(FsCl* c, FsReq* q)
    {
        int ni = -1;
        for (int i = 0; i < MaxClients; i++) if (cl[i].State == 0) { ni = i; break; }
        if (ni < 0) { Rep(c, Fs.OpConnect, q->Tag, Abi.EFull, 0, 0, -1); return; }
        int cc = Sys.ChanCreate();
        if (cc < 0) { Rep(c, Fs.OpConnect, q->Tag, cc, 0, 0, -1); return; }
        int mine = cc & 0xFFFF, theirs = cc >> 16;
        NewClient(cl + ni, mine);

        FsRep r = default;
        r.Tag = q->Tag;
        int rc = c->State == 1 ? Sys.ChanSendH(c->Slot, &r, sizeof(FsRep), Fs.OpConnect | Fs.Reply, theirs, 0) : Abi.EClosed;
        if (rc < 0) { Sys.Close(theirs); Sys.Close(mine); cl[ni].State = 0; if (c->State == 1) c->State = 2; }
    }

    static void Dispatch(int ci, uint* rec)
    {
        FsCl* c = cl + ci;
        uint op = rec[0];
        int hs = rec[2] == 0xFFFFFFFF ? -1 : (int)rec[2];
        FsReq* q = (FsReq*)(rec + 4);
        if (rec[1] < (uint)sizeof(FsReq))
        {
            Rep(c, op, rec[1] >= 4 ? q->Tag : 0, Abi.EInval, 0, 0, -1);
            if (hs >= 0) Sys.Close(hs);
            return;
        }
        if (op == Fs.OpAttach) { OnAttach(c, ci, q, hs); return; }
        if (hs >= 0) Sys.Close(hs);
        if (op == Fs.OpLookup) OnLookup(c, q);
        else if (op == Fs.OpRead) OnRead(c, q);
        else if (op == Fs.OpReadDir) OnReadDir(c, q);
        else if (op == Fs.OpClose) OnClose(c, q);
        else if (op == Fs.OpConnect) OnConnect(c, q);
        else if (op == Fs.OpCreate) OnCreate(c, q);
        else if (op == Fs.OpWrite) OnWrite(c, q);
        else if (op == Fs.OpTrunc) OnTrunc(c, q);
        else if (op == Fs.OpUnlink) OnUnlink(c, q);
        else if (op == Fs.OpSync) OnSync(c, q);
        else Rep(c, op, q->Tag, Abi.EInval, 0, 0, -1);
    }

    static void Drop(int ci)
    {
        FsCl* c = cl + ci;
        if (c->BufH >= 0) Sys.Close(c->BufH);                   // unmaps it too
        Sys.Close(c->Slot);
        c->State = 0; c->Buf = null; c->BufH = -1;
    }

    // ------------------------------------------------------------ mount

    static int Mount()
    {
        if (BlkClient.Read(b, 0, 1, 0) != 0) return Abi.EIo;
        byte* s = b->Va;
        if (s[510] != 0x55 || s[511] != 0xAA) return Abi.EInval;

        bps = *(ushort*)(s + 11);
        spc = s[13];
        uint rsv = *(ushort*)(s + 14), nf = s[16];
        uint rootEnt = *(ushort*)(s + 17), tot16 = *(ushort*)(s + 19), fsz16 = *(ushort*)(s + 22);
        uint tot32 = *(uint*)(s + 32), fsz32 = *(uint*)(s + 36);
        root = *(uint*)(s + 44);

        if (bps != 512 && bps != 1024 && bps != 2048 && bps != 4096) return Abi.EInval;
        if (spc == 0 || (spc & (spc - 1)) != 0 || spc > 128) return Abi.EInval;
        if (rsv == 0 || nf == 0 || nf > 4 || rootEnt != 0 || fsz16 != 0 || fsz32 == 0) return Abi.EInval;   // not FAT32
        if (bps % lbs != 0) return Abi.EInval;                                    // FAT sector must be a whole number of device blocks

        uint tot = tot16 != 0 ? tot16 : tot32;
        ulong meta = (ulong)rsv + (ulong)nf * fsz32;
        if (tot <= meta) return Abi.EInval;
        clusters = (uint)((tot - meta) / spc);
        if (clusters < 65525 || root < 2) return Abi.EInval;
        cb = bps * spc;
        if (cb > 16 * 4096) return Abi.EInval;                                    // the cluster must fit pages 0..15

        fatOff = (ulong)rsv * bps;
        dataOff = meta * bps;
        fatSec = ~0UL; cbufClu = 0;
        nFats = nf; fatSecs = fsz32; fsiSec = *(ushort*)(s + 48); allocHint = 2; walkDir = 0; epoch = 1;
        rw = b->Rw != 0;
        if (rw) { int r = BeginWrites(); if (r != 0) return r; }
        return 0;
    }

    // ------------------------------------------------------------ main

    static void Main()
    {
        Sys.InitArgs();
        if (Sys.NHandles < 2) Fail("needs the block channel in slot 0 and the file channel in slot 1", -1);

        BlkConn bc = default;
        b = &bc;
        int rc = BlkClient.Info(b, 0);
        if (rc < 0) Fail("block Info", rc);
        lbs = bc.LbaSize;
        rc = BlkClient.Register(b, 18, BlkVa);
        if (rc < 0) Fail("block Register", rc);
        cbuf = b->Va;
        fbuf = b->Va + 16 * 4096;
        stage = b->Va + 17 * 4096;

        int mh = Sys.MemCreate(4, false);
        if (mh < 0) Fail("MemCreate server memory", mh);
        int mrc = Sys.MemMap(mh, Abi.MapLow + (1UL << 35), true);
        if (mrc < 0) Fail("MemMap server memory", mrc);
        byte* p = (byte*)(Abi.MapLow + (1UL << 35));
        cl = (FsCl*)p;
        nm = p + 10240;
        lfn = nm + 272;
        locClu = (uint*)(lfn + 272);
        locIdx = locClu + 22;

        rc = Mount();
        if (rc < 0) Fail("mount (is the slice a FAT32 volume?)", rc);
        Sys.Print("fatd: FAT32, "); Sys.PrintI(bps); Sys.Print(" B/sector, "); Sys.PrintI(spc);
        Sys.Print(" sectors/cluster, "); Sys.PrintI(clusters); Sys.Print(rw ? " clusters, READ-WRITE\n" : " clusters, read-only\n");

        NewClient(cl, 1);

        uint* rec = stackalloc uint[16];
        while (true)
        {
            ulong mask = 0;
            int live = 0;
            for (int ci = 0; ci < MaxClients; ci++)
                if (cl[ci].State == 1) { mask |= 1UL << cl[ci].Slot; live++; }
            if (live == 0) break;
            Sys.WaitAny(mask);

            for (int ci = 0; ci < MaxClients; ci++)
            {
                if (cl[ci].State != 1) continue;
                while (cl[ci].State == 1)
                {
                    int r = Sys.ChanRecv(cl[ci].Slot, rec);
                    if (r == 1) { Dispatch(ci, rec); continue; }
                    if (r == Abi.EClosed) cl[ci].State = 2;
                    break;
                }
                if (cl[ci].State == 2) Drop(ci);
            }
        }
        if (rw) EndWrites();
        BlkClient.Unregister(b);
        Sys.Print("fatd: no clients left, exit\n");
        Sys.Exit(0);
    }
}