using System;

namespace UserSpace.Fatd;

// Phase 4c: the write path of fatd (second half of `partial class Program`, see Program.cs).
// Same on-disk rules and the same crash ordering as the kernel's Fat.Write.cs / Fat.Dir.cs:
//   create : LFN entries first, the 8.3 entry LAST (a crash never leaves a half-made name)
//   write  : data first, then the directory entry's size / first cluster
//   unlink : mark the directory entries deleted first, THEN free the cluster chain
//   trunc  : update the directory entry, terminate the chain, THEN free the tail
// Block I/O through blkd (buffer pages: 0..15 cluster, 16 one FAT sector, 17 staging for small read-modify-write):
//   file data       whole clusters through `cbuf`
//   FAT entries     one FAT sector from page 16 to EVERY FAT copy
//   small metadata  (a directory entry) read-modify-write of the blocks around it through page 17
// Write only works when the block slice is read-write (blkd -w AND a writable slice). Otherwise every op says ERoFs.
//
// Other clients' nodes: any change to a directory entry (create/unlink/truncate/size change) bumps `epoch`; a node
// whose epoch is old re-reads its directory entry before use (Fresh) and fails with EBadObj if the file is gone.

static unsafe partial class Program
{
    static bool rw, dirtyMarked, cleanAtStart, ioErr;
    static uint nFats, fatSecs, fsiSec, allocHint, epoch, locN;
    static uint* locClu;
    static uint* locIdx;
    static uint lastDirClu, lastDirIdx;
    static int wErr;
    static byte* stage;

    // ------------------------------------------------------------ block level

    // Writes len bytes at slice byte offset byteOff, read-modify-write through the staging page.
    static int WriteRange(ulong byteOff, byte* src, uint len)
    {
        while (len > 0)
        {
            ulong blk0 = byteOff / lbs;
            uint inOff = (uint)(byteOff % lbs);
            uint take = 4096 - inOff;
            if (take > len) take = len;
            uint nb = (inOff + take + lbs - 1) / lbs;               // <= 4096 / lbs
            int rc;
            if (inOff != 0 || take % lbs != 0)
            {
                rc = BlkClient.Read(b, blk0, nb, 17 * 4096);        // keep the bytes around ours
                if (rc != 0) return rc;
            }
            for (uint i = 0; i < take; i++) stage[inOff + i] = src[i];
            rc = BlkClient.Write(b, blk0, nb, 17 * 4096);
            if (rc != 0) return rc;
            byteOff += take; src += take; len -= take;
        }
        return 0;
    }

    // cbuf[off .. off+len) of cluster c back to disk.
    static int StoreRange(uint c, uint off, uint len)
    {
        if (cbufClu != c) return Abi.EIo;
        return WriteRange(dataOff + (ulong)(c - 2) * cb + off, cbuf + off, len);
    }

    static int ZeroCluster(uint c)
    {
        ulong* q = (ulong*)cbuf;
        for (uint i = 0; i < cb / 8; i++) q[i] = 0;
        cbufClu = 0;
        if (BlkClient.Write(b, (dataOff + (ulong)(c - 2) * cb) / lbs, cb / lbs, 0) != 0) return Abi.EIo;
        cbufClu = c;
        return 0;
    }

    static int LoadFat(ulong sec)
    {
        if (sec == fatSec) return 0;
        int rc = BlkClient.Read(b, (fatOff + sec * bps) / lbs, bps / lbs, 16 * 4096);
        if (rc != 0) { ioErr = true; fatSec = ~0UL; return rc; }
        fatSec = sec;
        return 0;
    }

    // Raw 28-bit entry, 0xFFFFFFFF on I/O error.
    static uint FatGet(uint c)
    {
        if (LoadFat((ulong)c * 4 / bps) != 0) return 0xFFFFFFFFu;
        return *(uint*)(fbuf + (c * 4) % bps) & 0x0FFFFFFFu;
    }

    static int FatSet(uint c, uint v)
    {
        ulong sec = (ulong)c * 4 / bps;
        int rc = LoadFat(sec);
        if (rc != 0) return rc;
        uint* p = (uint*)(fbuf + (c * 4) % bps);
        *p = (*p & 0xF0000000u) | (v & 0x0FFFFFFFu);
        for (uint i = 0; i < nFats; i++)
        {
            rc = BlkClient.Write(b, (fatOff + (sec + (ulong)i * fatSecs) * bps) / lbs, bps / lbs, 16 * 4096);
            if (rc != 0) { fatSec = ~0UL; return rc; }
        }
        return 0;
    }

    // 0 = full or error (wErr says which).
    static uint AllocCluster()
    {
        uint total = clusters + 2;
        uint c = (allocHint < 2 || allocHint >= total) ? 2u : allocHint;
        for (uint k = 0; k < clusters; k++)
        {
            uint v = FatGet(c);
            if (v == 0xFFFFFFFFu) { wErr = Abi.EIo; return 0; }
            if (v == 0)
            {
                if (FatSet(c, 0x0FFFFFFFu) != 0) { wErr = Abi.EIo; return 0; }
                allocHint = c + 1;
                return c;
            }
            c++;
            if (c >= total) c = 2;
        }
        wErr = Abi.ENoSpc;
        return 0;
    }

    static int FreeChain(uint c)
    {
        uint hops = 0;
        while (c >= 2 && c < clusters + 2 && hops++ < 0x1000000)
        {
            uint nx = FatGet(c);
            if (nx == 0xFFFFFFFFu) return Abi.EIo;
            if (FatSet(c, 0) != 0) return Abi.EIo;
            if (c < allocHint) allocHint = c;
            if (nx < 2 || nx >= clusters + 2) break;
            c = nx;
        }
        return 0;
    }

    // ------------------------------------------------------------ dirty bit

    static int BeginWrites()
    {
        if (fsiSec != 0 && fsiSec != 0xFFFF)                       // FSInfo hints become "unknown" while we write
        {
            ulong lba = (ulong)fsiSec * bps / lbs;
            if (BlkClient.Read(b, lba, bps / lbs, 17 * 4096) == 0)
            {
                byte* s = stage;
                if (*(uint*)s == 0x41615252u && *(uint*)(s + 484) == 0x61417272u)
                {
                    *(uint*)(s + 488) = 0xFFFFFFFFu;
                    *(uint*)(s + 492) = 0xFFFFFFFFu;
                    if (BlkClient.Write(b, lba, bps / lbs, 17 * 4096) != 0) return Abi.EIo;
                }
            }
        }
        uint f1 = FatGet(1);
        if (f1 == 0xFFFFFFFFu) return Abi.EIo;
        cleanAtStart = (f1 & 0x08000000u) != 0;
        if (cleanAtStart && FatSet(1, f1 & ~0x08000000u) != 0) return Abi.EIo;
        dirtyMarked = true;
        return 0;
    }

    // Clean shutdown: only sets the bit if the volume was clean when we started. A crash leaves it clear (= "dirty").
    static void EndWrites()
    {
        if (dirtyMarked && cleanAtStart)
        {
            uint f1 = FatGet(1);
            if (f1 != 0xFFFFFFFFu) FatSet(1, f1 | 0x08000000u);
        }
        BlkClient.Flush(b);
        dirtyMarked = false;
    }

    // ------------------------------------------------------------ names

    static bool ValidName(byte* s, int n)
    {
        if (n < 1 || n > 255) return false;
        if (s[n - 1] == (byte)'.' || s[n - 1] == (byte)' ') return false;
        for (int i = 0; i < n; i++)
        {
            byte c = s[i];
            if (c < 32 || c >= 127) return false;
            if (c == (byte)'"' || c == (byte)'*' || c == (byte)'/' || c == (byte)':' || c == (byte)'<' ||
                c == (byte)'>' || c == (byte)'?' || c == (byte)'\\' || c == (byte)'|') return false;
        }
        return true;
    }

    static byte ShortChar(byte c)
    {
        if (c >= (byte)'a' && c <= (byte)'z') return (byte)(c - 32);
        if ((c >= (byte)'A' && c <= (byte)'Z') || (c >= (byte)'0' && c <= (byte)'9')) return c;
        if (c == (byte)'$' || c == (byte)'%' || c == (byte)'\'' || c == (byte)'-' || c == (byte)'_' || c == (byte)'@' ||
            c == (byte)'~' || c == (byte)'!' || c == (byte)'(' || c == (byte)')' || c == (byte)'{' || c == (byte)'}' ||
            c == (byte)'^' || c == (byte)'#' || c == (byte)'&') return c;
        return (byte)'_';
    }

    // The name fits 8.3 exactly (so no LFN entries are needed). *nt = NT case flags.
    static bool Make83(byte* name, int n, byte* n11, byte* nt)
    {
        int dot = -1;
        for (int i = n - 1; i >= 0; i--) if (name[i] == (byte)'.') { dot = i; break; }
        int bl = dot < 0 ? n : dot;
        int el = dot < 0 ? 0 : n - dot - 1;
        if (bl < 1 || bl > 8 || el > 3) return false;

        for (int i = 0; i < 11; i++) n11[i] = (byte)' ';
        bool lowB = false, upB = false, lowE = false, upE = false;
        for (int i = 0; i < n; i++)
        {
            if (i == dot) continue;
            byte c = name[i];
            bool inExt = dot >= 0 && i > dot;
            if (c == (byte)'.' || c == (byte)' ') return false;
            if (c >= (byte)'a' && c <= (byte)'z') { if (inExt) lowE = true; else lowB = true; c = (byte)(c - 32); }
            else if (c >= (byte)'A' && c <= (byte)'Z') { if (inExt) upE = true; else upB = true; }
            if (ShortChar(c) != c) return false;
            int pos = inExt ? 8 + (i - dot - 1) : i;
            n11[pos] = c;
        }
        if ((lowB && upB) || (lowE && upE)) return false;
        *nt = (byte)((lowB ? 0x08 : 0) | (lowE ? 0x10 : 0));
        return true;
    }

    // 1 = taken, 0 = free, -1 = I/O error.
    static int ShortTaken(uint dir, byte* n11)
    {
        uint per = cb / 32, c = dir, hops = 0;
        while (c >= 2 && hops++ < 0x100000)
        {
            if (!ReadCluster(c)) return -1;
            for (uint i = 0; i < per; i++)
            {
                byte* e = cbuf + i * 32;
                if (e[0] == 0) return 0;
                if (e[0] == 0xE5 || e[11] == 0x0F || (e[11] & 0x08) != 0) continue;
                bool same = true;
                for (int k = 0; k < 11; k++) if (e[k] != n11[k]) { same = false; break; }
                if (same) return 1;
            }
            ioErr = false;
            c = Next(c);
            if (c == 0 && ioErr) return -1;
        }
        return 0;
    }

    // "LONGFI~1.TXT" style alias that is not used in dir yet. 0 = ok, negative error.
    static int MakeShort(uint dir, byte* name, int n, byte* n11)
    {
        int start = 0;
        while (start < n && (name[start] == (byte)'.' || name[start] == (byte)' ')) start++;
        int dot = -1;
        for (int i = n - 1; i >= start; i--) if (name[i] == (byte)'.') { dot = i; break; }
        int baseEnd = dot < 0 ? n : dot;

        byte* base6 = stackalloc byte[8];
        byte* ext3 = stackalloc byte[4];
        byte* digits = stackalloc byte[8];
        int baseLen = 0, extLen = 0;
        for (int i = start; i < baseEnd && baseLen < 6; i++)
        {
            byte c = name[i];
            if (c == (byte)'.' || c == (byte)' ') continue;
            base6[baseLen++] = ShortChar(c);
        }
        if (baseLen == 0) base6[baseLen++] = (byte)'_';
        if (dot >= 0)
            for (int i = dot + 1; i < n && extLen < 3; i++)
            {
                if (name[i] == (byte)' ') continue;
                ext3[extLen++] = ShortChar(name[i]);
            }

        for (uint attempt = 1; attempt < 10000; attempt++)
        {
            int dc = 0;
            uint v = attempt;
            while (v != 0) { digits[dc++] = (byte)('0' + (int)(v % 10)); v /= 10; }
            int keep = 8 - 1 - dc;
            if (keep > baseLen) keep = baseLen;
            for (int i = 0; i < 11; i++) n11[i] = (byte)' ';
            for (int i = 0; i < keep; i++) n11[i] = base6[i];
            n11[keep] = (byte)'~';
            for (int i = 0; i < dc; i++) n11[keep + 1 + i] = digits[dc - 1 - i];
            for (int i = 0; i < extLen; i++) n11[8 + i] = ext3[i];

            int t = ShortTaken(dir, n11);
            if (t < 0) return Abi.EIo;
            if (t == 0) return 0;
        }
        return Abi.EExist;
    }

    static void Clear(byte* p, int n) { for (int i = 0; i < n; i++) p[i] = 0; }

    static void BuildLfn(byte* e, byte* name, int nlen, uint ord, bool last, byte sum)
    {
        Clear(e, 32);
        e[0] = (byte)(ord | (last ? 0x40u : 0u));
        e[11] = 0x0F;
        e[13] = sum;
        int baseIdx = (int)(ord - 1) * 13;
        for (int k = 0; k < 13; k++)
        {
            int off = k < 5 ? 1 + k * 2 : (k < 11 ? 14 + (k - 5) * 2 : 28 + (k - 11) * 2);
            int ci = baseIdx + k;
            uint ch = ci < nlen ? (uint)name[ci] : (ci == nlen ? 0u : 0xFFFFu);
            e[off] = (byte)ch;
            e[off + 1] = (byte)(ch >> 8);
        }
    }

    static void BuildShort(byte* e, byte* n11, byte nt, byte attr, uint clu, uint size)
    {
        Clear(e, 32);
        for (int i = 0; i < 11; i++) e[i] = n11[i];
        e[11] = attr;
        e[12] = nt;
        *(ushort*)(e + 16) = 0x21;                                  // 1980-01-01: there is no clock service yet
        *(ushort*)(e + 18) = 0x21;
        *(ushort*)(e + 24) = 0x21;
        *(ushort*)(e + 20) = (ushort)(clu >> 16);
        *(ushort*)(e + 26) = (ushort)clu;
        *(uint*)(e + 28) = size;
    }

    static int PutEntry(uint c, uint idx, byte* e)
    {
        if (!ReadCluster(c)) return Abi.EIo;
        for (int i = 0; i < 32; i++) cbuf[idx * 32 + (uint)i] = e[i];
        return StoreRange(c, idx * 32, 32);
    }

    // n consecutive free directory slots; grows the directory by a zeroed cluster when it has to.
    static int FindFree(uint dir, uint n, uint* sClu, uint* sIdx)
    {
        uint per = cb / 32, c = dir, run = 0, hops = 0;
        bool end = false;
        while (true)
        {
            if (c < 2 || hops++ > 0x100000) return Abi.ENoSpc;
            if (!ReadCluster(c)) return Abi.EIo;
            for (uint i = 0; i < per; i++)
            {
                byte f = cbuf[i * 32];
                if (f == 0) end = true;
                if (end || f == 0xE5)
                {
                    sClu[run] = c; sIdx[run] = i; run++;
                    if (run == n) return 0;
                }
                else run = 0;
            }
            ioErr = false;
            uint nx = Next(c);
            if (nx == 0)
            {
                if (ioErr) return Abi.EIo;
                nx = AllocCluster();
                if (nx == 0) return wErr;
                if (ZeroCluster(nx) != 0) return Abi.EIo;
                if (FatSet(c, nx) != 0) return Abi.EIo;
            }
            c = nx;
        }
    }

    // 1 = only "." and "..", 0 = has entries, negative = error.
    static int DirEmpty(uint dir)
    {
        uint per = cb / 32, c = dir, hops = 0;
        while (c >= 2 && hops++ < 0x100000)
        {
            if (!ReadCluster(c)) return Abi.EIo;
            for (uint i = 0; i < per; i++)
            {
                byte* e = cbuf + i * 32;
                if (e[0] == 0) return 1;
                if (e[0] == 0xE5 || e[11] == 0x0F || (e[11] & 0x08) != 0) continue;
                if (e[0] == (byte)'.' && (e[1] == (byte)' ' || (e[1] == (byte)'.' && e[2] == (byte)' '))) continue;
                return 0;
            }
            ioErr = false;
            c = Next(c);
            if (c == 0 && ioErr) return Abi.EIo;
        }
        return 1;
    }

    // ------------------------------------------------------------ operations

    static int CreateIn(uint dir, byte* name, int nlen, bool isDir, uint* oClu, uint* oAttr, uint* oDirClu, uint* oDirIdx)
    {
        if (!ValidName(name, nlen)) return Abi.EInval;
        uint a = 0, cl = 0, sz = 0;
        int r = Lookup(dir, name, nlen, &a, &cl, &sz);
        if (r == 0) return Abi.EExist;
        if (r != Abi.ENoEnt) return r;

        byte* n11 = stackalloc byte[12];
        byte nt = 0;
        uint lfnN = 0;
        if (Make83(name, nlen, n11, &nt))
        {
            int t = ShortTaken(dir, n11);
            if (t < 0) return Abi.EIo;
            if (t == 1) return Abi.EExist;
        }
        else
        {
            r = MakeShort(dir, name, nlen, n11);
            if (r != 0) return r;
            lfnN = (uint)((nlen + 12) / 13);
        }

        uint* sc = stackalloc uint[24];
        uint* si = stackalloc uint[24];
        r = FindFree(dir, lfnN + 1, sc, si);
        if (r != 0) return r;

        uint newClu = 0;
        if (isDir)
        {
            newClu = AllocCluster();
            if (newClu == 0) return wErr;
            if (ZeroCluster(newClu) != 0) return Abi.EIo;
            byte* dot = stackalloc byte[12];
            for (int i = 0; i < 11; i++) dot[i] = (byte)' ';
            dot[0] = (byte)'.';
            BuildShort(cbuf, dot, 0, 0x10, newClu, 0);
            dot[1] = (byte)'.';
            BuildShort(cbuf + 32, dot, 0, 0x10, dir == root ? 0u : dir, 0);
            if (StoreRange(newClu, 0, 64) != 0) return Abi.EIo;
        }

        byte* eb = stackalloc byte[32];
        byte sum = Sum(n11);
        for (uint k = 0; k < lfnN; k++)
        {
            BuildLfn(eb, name, nlen, lfnN - k, k == 0, sum);
            if (PutEntry(sc[k], si[k], eb) != 0) return Abi.EIo;
        }
        byte attr = isDir ? (byte)0x10 : (byte)0x20;
        BuildShort(eb, n11, nt, attr, newClu, 0);
        if (PutEntry(sc[lfnN], si[lfnN], eb) != 0) return Abi.EIo;   // the 8.3 entry last

        *oClu = newClu; *oAttr = attr; *oDirClu = sc[lfnN]; *oDirIdx = si[lfnN];
        epoch++;
        return 0;
    }

    static int Unlink(uint dir, byte* name, int nlen, bool wantDir)
    {
        uint a = 0, cl = 0, sz = 0;
        int r = Lookup(dir, name, nlen, &a, &cl, &sz);              // leaves the slots of this entry in locClu/locIdx
        if (r != 0) return r;
        bool isDir = (a & 0x10) != 0;
        if (isDir != wantDir) return Abi.EType;
        if (isDir)
        {
            int e = DirEmpty(cl < 2 ? root : cl);
            if (e < 0) return Abi.EIo;
            if (e == 0) return Abi.ENotEmpty;
        }
        for (uint i = 0; i < locN; i++)                             // names first ...
        {
            if (!ReadCluster(locClu[i])) return Abi.EIo;
            cbuf[locIdx[i] * 32] = 0xE5;
            if (StoreRange(locClu[i], locIdx[i] * 32, 1) != 0) return Abi.EIo;
        }
        if (cl >= 2 && FreeChain(cl) != 0) return Abi.EIo;         // ... then the clusters
        epoch++;
        return 0;
    }

    // ------------------------------------------------------------ directory entries of open nodes

    static bool EntryAt(uint dirClu, uint idx, uint* attr, uint* clu, uint* size)
    {
        if (idx >= cb / 32 || dirClu < 2 || dirClu >= clusters + 2) return false;
        if (!ReadCluster(dirClu)) return false;
        byte* e = cbuf + idx * 32;
        if (e[0] == 0 || e[0] == 0xE5 || e[11] == 0x0F || (e[11] & 0x08) != 0) return false;
        *attr = e[11];
        *clu = ((uint)(*(ushort*)(e + 20)) << 16) | *(ushort*)(e + 26);
        *size = *(uint*)(e + 28);
        return true;
    }

    static bool FileEntry(uint dirClu, uint idx, uint* start, uint* size)
    {
        uint a = 0;
        if (!EntryAt(dirClu, idx, &a, start, size)) return false;
        return (a & 0x10) == 0;
    }

    // The node's cached entry is current, or has been refreshed. False = the file is gone.
    static bool Fresh(FsCl* c, uint node)
    {
        if (node == 0 || c->NEpoch[node] == epoch) return true;
        uint a = 0, clu = 0, size = 0;
        if (!EntryAt(c->NDirClu[node], c->NDirIdx[node], &a, &clu, &size)) return false;
        bool isDir = (c->NAttr[node] & 0x10) != 0;
        if (((a & 0x10) != 0) != isDir) return false;
        if (c->NClu[node] >= 2 && clu != c->NClu[node]) return false;   // recreated: not our file any more
        c->NClu[node] = clu; c->NSize[node] = size;
        c->NCur[node] = 0; c->NCurIdx[node] = 0;
        c->NEpoch[node] = epoch;
        return true;
    }

    static bool NodeFresh(FsCl* c, uint n) => NodeOk(c, n) && Fresh(c, n);

    static int AllocNode(FsCl* c, uint clu, uint size, uint attr, uint dirClu, uint dirIdx)
    {
        for (int i = 1; i < MaxNodes; i++)
        {
            if (c->NUsed[i] != 0) continue;
            c->NUsed[i] = 1; c->NClu[i] = clu; c->NSize[i] = size; c->NAttr[i] = attr;
            c->NCur[i] = 0; c->NCurIdx[i] = 0;
            c->NDirClu[i] = dirClu; c->NDirIdx[i] = dirIdx; c->NEpoch[i] = epoch;
            return i;
        }
        return -1;
    }

    // ------------------------------------------------------------ write / truncate

    // n bytes from src at file offset off64. Bytes written (> 0), or a negative error.
    static int WriteFile(FsCl* c, uint node, ulong off64, byte* src, uint n)
    {
        if (n == 0) return 0;
        uint dirClu = c->NDirClu[node], dirIdx = c->NDirIdx[node];
        uint start = 0, size = 0;
        if (!FileEntry(dirClu, dirIdx, &start, &size)) return Abi.EBadObj;
        if (off64 > size) return Abi.ERange;                        // no sparse files
        if (off64 + n > 0xFFFFFFFFUL) return Abi.E2Big;
        uint off = (uint)off64;

        uint first = start;
        bool fresh = false;
        if (first < 2)
        {
            first = AllocCluster();
            if (first == 0) return wErr;
            if (ZeroCluster(first) != 0) return Abi.EIo;
            fresh = true;
        }

        uint firstIdx = off / cb;
        uint lastIdx = (uint)(((ulong)off + n + cb - 1) / cb) - 1;
        uint ci = 0, cl0 = first;
        if (!fresh && c->NCur[node] >= 2 && c->NCurIdx[node] <= firstIdx) { cl0 = c->NCur[node]; ci = c->NCurIdx[node]; }
        uint startWrite = ci == firstIdx ? cl0 : 0;

        while (ci < lastIdx)                                        // walk, and extend the chain where it ends
        {
            ioErr = false;
            uint nx = Next(cl0);
            if (nx == 0)
            {
                if (ioErr) return Abi.EIo;
                nx = AllocCluster();
                if (nx == 0) { if (wErr != Abi.ENoSpc) return wErr; break; }   // disk full: write what fits
                if (ZeroCluster(nx) != 0) return Abi.EIo;
                if (FatSet(cl0, nx) != 0) return Abi.EIo;
            }
            cl0 = nx; ci++;
            if (ci == firstIdx) startWrite = cl0;
        }
        if (startWrite == 0) return Abi.ENoSpc;
        if (ci < lastIdx) n = (uint)(((ulong)ci + 1) * cb - off);

        // data first ...
        uint done = 0, inOff = off % cb;
        cl0 = startWrite; ci = firstIdx;
        int dataErr = 0;
        while (done < n)
        {
            uint take = cb - inOff;
            if (take > n - done) take = n - done;
            if (take != cb) { if (!ReadCluster(cl0)) { dataErr = Abi.EIo; break; } }
            else cbufClu = 0;                                       // whole cluster overwritten: no read needed
            for (uint i = 0; i < take; i++) cbuf[inOff + i] = src[done + i];
            if (BlkClient.Write(b, (dataOff + (ulong)(cl0 - 2) * cb) / lbs, cb / lbs, 0) != 0) { cbufClu = 0; dataErr = Abi.EIo; break; }
            cbufClu = cl0;
            done += take; inOff = 0;
            c->NCur[node] = cl0; c->NCurIdx[node] = ci;
            if (done == n) break;
            ioErr = false;
            cl0 = Next(cl0);
            if (cl0 == 0) break;
            ci++;
        }

        // ... then the directory entry
        uint newSize = (off + done > size) ? off + done : size;
        if (newSize != size || fresh)
        {
            if (!ReadCluster(dirClu)) return done > 0 ? (int)done : Abi.EIo;
            byte* e = cbuf + dirIdx * 32;
            if (fresh) { *(ushort*)(e + 20) = (ushort)(first >> 16); *(ushort*)(e + 26) = (ushort)first; }
            e[11] |= 0x20;
            *(uint*)(e + 28) = newSize;
            if (StoreRange(dirClu, dirIdx * 32, 32) != 0) return done > 0 ? (int)done : Abi.EIo;
            epoch++;
        }
        c->NClu[node] = first; c->NSize[node] = newSize; c->NEpoch[node] = epoch;

        if (done == 0) return dataErr != 0 ? dataErr : Abi.ENoSpc;
        return (int)done;
    }

    static int Truncate(FsCl* c, uint node, uint newSize)
    {
        uint dirClu = c->NDirClu[node], idx = c->NDirIdx[node];
        uint start = 0, size = 0;
        if (!FileEntry(dirClu, idx, &start, &size)) return Abi.EBadObj;
        if (newSize > size) return Abi.EInval;
        if (newSize == size) return 0;

        uint keepStart = start, keepLast = 0, tail = 0;
        if (newSize == 0) { keepStart = 0; tail = start; }
        else
        {
            uint lastKeep = (newSize - 1) / cb;
            uint cl0 = start;
            for (uint i = 0; i < lastKeep && cl0 != 0; i++)
            {
                ioErr = false;
                cl0 = Next(cl0);
                if (cl0 == 0 && ioErr) return Abi.EIo;
            }
            keepLast = cl0;
            if (cl0 != 0)
            {
                ioErr = false;
                tail = Next(cl0);
                if (tail == 0 && ioErr) return Abi.EIo;
            }
        }

        if (!ReadCluster(dirClu)) return Abi.EIo;                   // 1. the entry ...
        byte* e = cbuf + idx * 32;
        *(ushort*)(e + 20) = (ushort)(keepStart >> 16);
        *(ushort*)(e + 26) = (ushort)keepStart;
        *(uint*)(e + 28) = newSize;
        if (StoreRange(dirClu, idx * 32, 32) != 0) return Abi.EIo;
        if (keepLast != 0 && FatSet(keepLast, 0x0FFFFFFFu) != 0) return Abi.EIo;   // 2. end of chain
        if (tail >= 2 && FreeChain(tail) != 0) return Abi.EIo;      // 3. free the orphaned tail

        epoch++;
        c->NClu[node] = keepStart; c->NSize[node] = newSize; c->NCur[node] = 0; c->NCurIdx[node] = 0; c->NEpoch[node] = epoch;
        return 0;
    }

    // ------------------------------------------------------------ requests

    // Name from the client buffer into dst (NUL terminated). Length, or a negative error.
    static int CopyName(FsCl* c, FsReq* q, byte* dst)
    {
        if (q->Len == 0 || q->Len > 255 || !InBuf(c, q->BufOff, q->Len)) return Abi.ERange;
        int n = (int)q->Len;
        for (int i = 0; i < n; i++)
        {
            byte ch = c->Buf[q->BufOff + (uint)i];
            if (ch == (byte)'/' || ch == (byte)'\\' || ch == 0) return Abi.EInval;
            dst[i] = ch;
        }
        dst[n] = 0;
        if ((n == 1 && dst[0] == (byte)'.') || (n == 2 && dst[0] == (byte)'.' && dst[1] == (byte)'.')) return Abi.EInval;
        return n;
    }

    static void OnCreate(FsCl* c, FsReq* q)
    {
        if (!rw) { Rep(c, Fs.OpCreate, q->Tag, Abi.ERoFs, 0, 0, -1); return; }
        if (!NodeFresh(c, q->Node)) { Rep(c, Fs.OpCreate, q->Tag, Abi.EBadObj, 0, 0, -1); return; }
        if ((c->NAttr[q->Node] & 0x10) == 0) { Rep(c, Fs.OpCreate, q->Tag, Abi.EType, 0, 0, -1); return; }
        byte* name = stackalloc byte[264];
        int n = CopyName(c, q, name);
        if (n < 0) { Rep(c, Fs.OpCreate, q->Tag, n, 0, 0, -1); return; }

        uint clu = 0, attr = 0, dc = 0, di = 0;
        int r = CreateIn(DirClu(c, q->Node), name, n, (q->Off & 1) != 0, &clu, &attr, &dc, &di);
        if (r != 0) { Rep(c, Fs.OpCreate, q->Tag, r, 0, 0, -1); return; }
        int id = AllocNode(c, clu, 0, attr, dc, di);
        if (id < 0) { Rep(c, Fs.OpCreate, q->Tag, Abi.EFull, 0, 0, -1); return; }   // it exists on disk, the client can Lookup it later
        Rep(c, Fs.OpCreate, q->Tag, id, 0, attr, -1);
    }

    static void OnWrite(FsCl* c, FsReq* q)
    {
        if (!rw) { Rep(c, Fs.OpWrite, q->Tag, Abi.ERoFs, 0, 0, -1); return; }
        if (!NodeFresh(c, q->Node)) { Rep(c, Fs.OpWrite, q->Tag, Abi.EBadObj, 0, 0, -1); return; }
        if ((c->NAttr[q->Node] & 0x10) != 0) { Rep(c, Fs.OpWrite, q->Tag, Abi.EType, 0, 0, -1); return; }
        if (!InBuf(c, q->BufOff, q->Len)) { Rep(c, Fs.OpWrite, q->Tag, Abi.ERange, 0, 0, -1); return; }
        Rep(c, Fs.OpWrite, q->Tag, WriteFile(c, q->Node, q->Off, c->Buf + q->BufOff, q->Len), 0, 0, -1);
    }

    static void OnTrunc(FsCl* c, FsReq* q)
    {
        if (!rw) { Rep(c, Fs.OpTrunc, q->Tag, Abi.ERoFs, 0, 0, -1); return; }
        if (!NodeFresh(c, q->Node)) { Rep(c, Fs.OpTrunc, q->Tag, Abi.EBadObj, 0, 0, -1); return; }
        if ((c->NAttr[q->Node] & 0x10) != 0) { Rep(c, Fs.OpTrunc, q->Tag, Abi.EType, 0, 0, -1); return; }
        if (q->Off > 0xFFFFFFFFUL) { Rep(c, Fs.OpTrunc, q->Tag, Abi.ERange, 0, 0, -1); return; }
        Rep(c, Fs.OpTrunc, q->Tag, Truncate(c, q->Node, (uint)q->Off), 0, 0, -1);
    }

    static void OnUnlink(FsCl* c, FsReq* q)
    {
        if (!rw) { Rep(c, Fs.OpUnlink, q->Tag, Abi.ERoFs, 0, 0, -1); return; }
        if (!NodeFresh(c, q->Node)) { Rep(c, Fs.OpUnlink, q->Tag, Abi.EBadObj, 0, 0, -1); return; }
        if ((c->NAttr[q->Node] & 0x10) == 0) { Rep(c, Fs.OpUnlink, q->Tag, Abi.EType, 0, 0, -1); return; }
        byte* name = stackalloc byte[264];
        int n = CopyName(c, q, name);
        if (n < 0) { Rep(c, Fs.OpUnlink, q->Tag, n, 0, 0, -1); return; }
        Rep(c, Fs.OpUnlink, q->Tag, Unlink(DirClu(c, q->Node), name, n, (q->Off & 1) != 0), 0, 0, -1);
    }

    static void OnSync(FsCl* c, FsReq* q)
    {
        Rep(c, Fs.OpSync, q->Tag, rw ? BlkClient.Flush(b) : 0, 0, 0, -1);
    }
}