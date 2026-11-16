// Fat.cs - read-only FAT32.
//
// Mount(n) reads the BPB of GPT partition n. Lookup() resolves a path from the root, List()
// prints a directory (long file names are decoded, ASCII only: other characters show as '?'),
// ReadFile() copies the start of a file into a buffer. No write path exists. FAT12/16, exFAT,
// NTFS and ext4 are not handled: Mount() reports "not FAT32".
//
// Phase 5: the ring worker and the shell now use this at the same time, so EVERY public entry
// point takes Locks.FatMutex() itself (not recursive: callers must not hold it). Lock order is
// RingMutex -> FatMutex -> NvmeMutex -> HeapMutex. The mutex is NOT held while waiting for a
// key (List releases it around the pause and re-validates afterwards).
//
// Handles keep their own position (cluster + chain index), so ReadAt()/DirNext() never re-walk
// the chain for sequential access. Gen is bumped on every Mount: a handle from an older mount
// is rejected instead of reading the wrong volume.
//
// One cluster buffer (with a "which cluster is in it" tag), one cached FAT sector.

unsafe struct FatEnt { public uint Cluster, Size, Attr; }       // Attr bit 4 = directory

static unsafe class Fat
{
    public static bool Mounted;
    public static uint Err, Part, Gen;
    public static uint Bps, Spc, ClusterBytes, Clusters, RootCluster;
    public static ulong PartOff;
    public static ulong ClusterReads, FatSectorReads;      // disk reads actually issued (tests use the deltas)

    static ulong fatOff, dataOff, fbufSec;
    static uint cbufClu;               // cluster currently in cbuf, 0 = none
    static byte* cbuf;                 // one cluster
    static byte* fbuf;                 // one FAT sector
    static byte* nm;                   // name of the entry being looked at (ASCII, NUL terminated)
    static byte* lfn;                  // long-name assembly buffer
    static byte lfnSum;
    static uint lfnCount;
    static bool lfnOk;

    public static string ErrText()
    {
        uint e = Err;
        if (e == 1) return "no NVMe/GPT (run 'nvme' and 'parts')";
        if (e == 2) return "no such partition";
        if (e == 3) return "disk read failed";
        if (e == 4) return "not a FAT volume (bad boot sector)";
        if (e == 5) return "not FAT32 (FAT12/16, exFAT, NTFS or encrypted)";
        if (e == 6) return "odd geometry (cluster > 64 KiB)";
        if (e == 7) return "out of memory";
        if (e == 8) return "path not found";
        if (e == 9) return "not a directory";
        if (e == 10) return "is a directory";
        if (e == 11) return "volume changed while listing";
        return "unknown error";
    }

    static bool Fail(uint e) { Err = e; return false; }

    // ------------------------------------------------------------ mount

    public static bool Mount(uint part)
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        bool r = MountLocked(part);
        Mutex.Release(m);
        return r;
    }

    static bool MountLocked(uint part)
    {
        Mounted = false; Err = 0;
        Gen++;                                               // every handle from before this call is now stale
        cbufClu = 0;
        if (!Nvme.Ready || !Gpt.Valid) return Fail(1);

        byte* e = Gpt.Entry(part - 1);
        if (e == null || !Gpt.IsUsed(e)) return Fail(2);
        PartOff = Gpt.First(e) * Nvme.LbaSize;

        byte* b = stackalloc byte[512];
        if (!Nvme.ReadBytes(PartOff, 512, b)) return Fail(3);
        if (b[510] != 0x55 || b[511] != 0xAA) return Fail(4);

        uint bps = *(ushort*)(b + 11);
        uint spc = b[13];
        uint rsv = *(ushort*)(b + 14);
        uint nf = b[16];
        uint rootEnt = *(ushort*)(b + 17);
        uint tot16 = *(ushort*)(b + 19);
        uint fsz16 = *(ushort*)(b + 22);
        uint tot32 = *(uint*)(b + 32);
        uint fsz32 = *(uint*)(b + 36);
        uint root = *(uint*)(b + 44);

        if (bps != 512 && bps != 1024 && bps != 2048 && bps != 4096) return Fail(4);
        if (spc == 0 || (spc & (spc - 1)) != 0 || spc > 128) return Fail(4);
        if (rsv == 0 || nf == 0 || nf > 4) return Fail(4);
        if (rootEnt != 0 || fsz16 != 0 || fsz32 == 0) return Fail(5);

        uint tot = tot16 != 0 ? tot16 : tot32;
        ulong meta = (ulong)rsv + (ulong)nf * fsz32;
        if (tot <= meta) return Fail(4);
        uint clusters = (uint)((tot - meta) / spc);
        if (clusters < 65525) return Fail(5);                // FAT32 by the spec's cluster-count rule
        if (root < 2) return Fail(4);
        uint cb = bps * spc;
        if (cb > 65536) return Fail(6);

        if (cbuf != null) { Heap.Free(cbuf); cbuf = null; }
        if (fbuf != null) { Heap.Free(fbuf); fbuf = null; }
        if (nm == null) { nm = (byte*)Heap.Alloc(272); lfn = (byte*)Heap.Alloc(272); }
        cbuf = (byte*)Heap.Alloc(cb);
        fbuf = (byte*)Heap.Alloc(bps);
        if (cbuf == null || fbuf == null || nm == null || lfn == null) return Fail(7);

        Bps = bps; Spc = spc; ClusterBytes = cb; Clusters = clusters; RootCluster = root;
        fatOff = PartOff + (ulong)rsv * bps;
        dataOff = PartOff + meta * bps;
        fbufSec = ~0UL;
        cbufClu = 0;
        lfnOk = false;
        Part = part;
        Mounted = true;
        return true;
    }

    public static void Dump()
    {
        Efi.Print("  FAT32 on partition "); Efi.PrintDec(Part); Efi.Print(": ");
        Efi.PrintDec(Bps); Efi.Print(" B/sector, "); Efi.PrintDec(Spc); Efi.Print(" sectors/cluster, ");
        Efi.PrintDec(Clusters); Efi.Print(" clusters, root cluster "); Efi.PrintDec(RootCluster); Efi.Print("\n");
    }

    // ------------------------------------------------------------ clusters (FatMutex held)

    // Loads cluster c into cbuf unless it is already there.
    static bool ReadCluster(uint c)
    {
        if (c < 2 || c >= Clusters + 2) return false;
        if (cbufClu == c) return true;
        cbufClu = 0;
        ClusterReads++;
        if (!Nvme.ReadBytes(dataOff + (ulong)(c - 2) * ClusterBytes, ClusterBytes, cbuf)) return false;
        cbufClu = c;
        return true;
    }

    // Next cluster in the chain, or 0 at the end (end-of-chain, free, bad or unreadable).
    static uint Next(uint c)
    {
        ulong sec = ((ulong)c * 4) / Bps;
        if (sec != fbufSec)
        {
            FatSectorReads++;
            if (!Nvme.ReadBytes(fatOff + sec * Bps, Bps, fbuf)) { Err = 3; return 0; }
            fbufSec = sec;
        }
        uint v = *(uint*)(fbuf + (c * 4) % Bps) & 0x0FFFFFFF;
        if (v < 2 || v >= Clusters + 2) return 0;
        return v;
    }

    // ------------------------------------------------------------ directory entries (FatMutex held)

    static byte Low(byte c) => (c >= (byte)'A' && c <= (byte)'Z') ? (byte)(c + 32) : c;

    static bool NameEq(byte* a, byte* b, int n)
    {
        for (int i = 0; i < n; i++)
            if (a[i] == 0 || Low(a[i]) != Low(b[i])) return false;
        return a[n] == 0;
    }

    static byte Sum(byte* e)
    {
        byte s = 0;
        for (int i = 0; i < 11; i++) s = (byte)((((s & 1) != 0) ? 0x80 : 0) + (s >> 1) + e[i]);
        return s;
    }

    // One long-file-name entry (attr 0x0F). They come last-piece-first, just before the 8.3 entry.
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

    // Fills nm from the long name (if it matches this entry's checksum) or from the 8.3 name.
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

        byte flags = e[12];                                   // NT: bit 3 lowercase base, bit 4 lowercase extension
        int p = 0;
        int bl = 8;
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

    // list = true: print every entry of the directory. list = false: find `want` and fill *res.
    // Returns true when the entry was found (find mode). FatMutex held on entry and on exit.
    static bool Scan(uint dir, byte* want, int wantLen, FatEnt* res, bool list)
    {
        lfnOk = false;
        uint gen0 = Gen;
        uint c = dir;
        uint hops = 0;
        uint per = ClusterBytes / 32;
        uint shown = 0;

        while (c >= 2 && hops++ < 0x100000)
        {
            if (!ReadCluster(c)) { Err = 3; return false; }

            for (uint i = 0; i < per; i++)
            {
                byte* e = cbuf + i * 32;
                byte first = e[0];
                if (first == 0) return false;                 // end of directory
                if (first == 0xE5) { lfnOk = false; continue; }

                byte attr = e[11];
                if (attr == 0x0F) { LfnPart(e); continue; }
                if ((attr & 0x08) != 0) { lfnOk = false; continue; }     // volume label

                BuildName(e);
                uint cl = ((uint)(*(ushort*)(e + 20)) << 16) | *(ushort*)(e + 26);
                uint size = *(uint*)(e + 28);

                if (list)
                {
                    if (nm[0] == (byte)'.' && (nm[1] == 0 || (nm[1] == (byte)'.' && nm[2] == 0))) continue;

                    if ((attr & 0x10) != 0) Efi.Print("  <DIR>         ");
                    else
                    {
                        Efi.Print("  ");
                        for (int k = Nvme.Digits(size); k < 12; k++) Efi.Print(" ");
                        Efi.PrintDec(size);
                        Efi.Print("  ");
                    }
                    Nvme.PrintAscii(nm);
                    Efi.Print("\n");

                    shown++;
                    if (shown % 22 == 0)
                    {
                        // Never sleep on the keyboard while holding FatMutex: the ring worker
                        // (holding RingMutex) would stall every process behind us.
                        Mutex* fm = Locks.FatMutex();
                        Mutex.Release(fm);
                        Efi.Print("  -- press a key --");
                        Efi.WaitKey();
                        Efi.Print("\r                  \r");
                        Mutex.Acquire(fm);
                        if (!Mounted || Gen != gen0) { Err = 11; return false; }
                        if (!ReadCluster(c)) { Err = 3; return false; }   // the worker may have used cbuf meanwhile
                    }
                }
                else if (NameEq(nm, want, wantLen))
                {
                    res->Cluster = cl; res->Size = size; res->Attr = attr;
                    return true;
                }
            }
            c = Next(c);
        }
        return false;
    }

    static bool LookupLocked(char* path, int len, FatEnt* res) => LookupFrom(RootCluster, path, len, res);

    static bool LookupFrom(uint start, char* path, int len, FatEnt* res)
    {
        Err = 0;
        if (!Mounted) return Fail(1);

        res->Cluster = start; res->Size = 0; res->Attr = 0x10;
        byte* comp = stackalloc byte[264];
        int i = 0;
        while (true)
        {
            while (i < len && (path[i] == '/' || path[i] == '\\')) i++;
            if (i >= len) return true;

            int n = 0;
            while (i < len && path[i] != '/' && path[i] != '\\' && n < 255) { comp[n++] = (byte)path[i]; i++; }
            comp[n] = 0;

            if ((res->Attr & 0x10) == 0) return Fail(9);
            uint dir = res->Cluster < 2 ? RootCluster : res->Cluster;

            FatEnt t = default;
            if (!Scan(dir, comp, n, &t, false))
            {
                if (Err == 0) Err = 8;
                return false;
            }
            res->Cluster = t.Cluster; res->Size = t.Size; res->Attr = t.Attr;
        }
    }

    // ------------------------------------------------------------ public API (each takes FatMutex)

    // Prints the directory that starts at `cluster` (use RootCluster for "/").
    public static void List(uint cluster)
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        if (Mounted) Scan(cluster < 2 ? RootCluster : cluster, null, 0, null, true);
        Mutex.Release(m);
    }

    // Resolves a path ('/' or '\' separated, empty = root, case-insensitive) to its entry.
    public static bool Lookup(char* path, int len, FatEnt* res)
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        bool r = LookupLocked(path, len, res);
        Mutex.Release(m);
        return r;
    }

    // Lookup for handles: returns 0 or a negative Rings.E* code, and the volume generation the
    // entry belongs to. A directory entry with cluster 0 (".." to the root) is normalised.
    public static int Open(char* path, int len, FatEnt* res, uint* gen)
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        int r;
        if (!Mounted) r = Rings.ENoVol;
        else if (!LookupLocked(path, len, res)) r = Err == 3 ? Rings.EIo : Rings.ENoEnt;
        else
        {
            if ((res->Attr & 0x10) != 0 && res->Cluster < 2) res->Cluster = RootCluster;
            *gen = Gen;
            r = 0;
        }
        Mutex.Release(m);
        return r;
    }

    // "." or ".." as any path component?
    static bool HasDot(char* path, int len)
    {
        int i = 0;
        while (i < len)
        {
            while (i < len && (path[i] == '/' || path[i] == '\\')) i++;
            int s = i;
            while (i < len && path[i] != '/' && path[i] != '\\') i++;
            int n = i - s;
            if (n == 1 && path[s] == '.') return true;
            if (n == 2 && path[s] == '.' && path[s + 1] == '.') return true;
        }
        return false;
    }

    // Confined lookup: relative to the directory (dirGen, dirStart). No "." / "..", so the directory
    // handle is a real boundary. Same return convention as Open.
    public static int OpenAt(uint dirGen, uint dirStart, char* path, int len, FatEnt* res, uint* gen)
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        int r;
        if (!Mounted) r = Rings.ENoVol;
        else if (dirGen != Gen) r = Rings.EBadObj;
        else if (HasDot(path, len)) r = Rings.EInval;
        else if (!LookupFrom(dirStart < 2 ? RootCluster : dirStart, path, len, res)) r = Err == 3 ? Rings.EIo : Rings.ENoEnt;
        else
        {
            if ((res->Attr & 0x10) != 0 && res->Cluster < 2) res->Cluster = RootCluster;
            *gen = Gen;
            r = 0;
        }
        Mutex.Release(m);
        return r;
    }

    // Copies up to `max` bytes from the start of the file into dst. *got = bytes copied.
    public static bool ReadFile(FatEnt* f, byte* dst, uint max, uint* got)
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        bool r = ReadFileLocked(f, dst, max, got);
        Mutex.Release(m);
        return r;
    }

    static bool ReadFileLocked(FatEnt* f, byte* dst, uint max, uint* got)
    {
        *got = 0; Err = 0;
        if (!Mounted) return Fail(1);
        if ((f->Attr & 0x10) != 0) return Fail(10);

        uint left = f->Size < max ? f->Size : max;
        uint c = f->Cluster;
        uint hops = 0;
        while (left > 0 && c >= 2 && hops++ < 0x1000000)
        {
            if (!ReadCluster(c)) return Fail(3);
            uint take = left < ClusterBytes ? left : ClusterBytes;
            Heap.Copy(dst + *got, cbuf, take);
            *got += take;
            left -= take;
            c = Next(c);
        }
        return true;
    }

    // Positioned read for a handle. Reads up to n bytes at byte offset `off` of a file whose chain
    // starts at `start` and whose size is `size`. (*cur, *curIdx) is the handle's cached position:
    // cluster number and its index in the chain. It is used when it is not past the target and is
    // updated on success, so a sequential reader never re-walks the chain. Returns bytes copied
    // (0 = EOF; a short count is normal) or a negative Rings.E* code.
    public static int ReadAt(uint gen, uint start, uint size, uint* cur, uint* curIdx, uint off, byte* dst, uint n)
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        int r = ReadAtLocked(gen, start, size, cur, curIdx, off, dst, n);
        Mutex.Release(m);
        return r;
    }

    static int ReadAtLocked(uint gen, uint start, uint size, uint* cur, uint* curIdx, uint off, byte* dst, uint n)
    {
        if (!Mounted || gen != Gen) return Rings.EBadObj;
        if (off >= size || n == 0) return 0;
        uint left = size - off;
        if (n > left) n = left;

        Err = 0;
        uint idx = off / ClusterBytes;
        uint c = start, i = 0;
        if (*cur >= 2 && *curIdx <= idx) { c = *cur; i = *curIdx; }     // else restart from the first cluster
        if (c < 2) return Rings.EIo;
        while (i < idx)
        {
            c = Next(c);
            if (c == 0) return Rings.EIo;
            i++;
        }

        uint inOff = off % ClusterBytes;
        uint done = 0;
        while (true)
        {
            if (!ReadCluster(c)) return Rings.EIo;
            *cur = c; *curIdx = i;
            uint take = ClusterBytes - inOff;
            if (take > n - done) take = n - done;
            Heap.Copy(dst + done, cbuf + inOff, take);
            done += take;
            inOff = 0;
            if (done == n) return (int)done;

            c = Next(c);
            if (c == 0) return (int)done;                   // chain ended early: short read
            i++;
        }
    }

    // Directory cursor for a handle. *pos = index of the next 32-byte entry. Fills rec (272 bytes):
    //   +0 size u32, +4 attr u32, +8 nameLen u32, +12 name (NUL terminated, <= 255 chars).
    // "." and ".." are skipped. Returns 1 = rec filled, 0 = end of directory, or a negative Rings.E* code.
    public static int DirNext(uint gen, uint start, uint* cur, uint* curIdx, uint* pos, byte* rec)
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        int r = DirNextLocked(gen, start, cur, curIdx, pos, rec);
        Mutex.Release(m);
        return r;
    }

    static int DirNextLocked(uint gen, uint start, uint* cur, uint* curIdx, uint* pos, byte* rec)
    {
        if (!Mounted || gen != Gen) return Rings.EBadObj;
        Err = 0;
        uint per = ClusterBytes / 32;
        lfnOk = false;                                       // long-name pieces are assembled within one call

        while (true)
        {
            uint p = *pos;
            uint idx = p / per;
            uint c = start, i = 0;
            if (*cur >= 2 && *curIdx <= idx) { c = *cur; i = *curIdx; }
            if (c < 2) return 0;
            while (i < idx)
            {
                c = Next(c);
                if (c == 0) return Err == 3 ? Rings.EIo : 0;     // chain ended: end of directory
                i++;
            }
            *cur = c; *curIdx = i;
            if (!ReadCluster(c)) return Rings.EIo;

            byte* e = cbuf + (p % per) * 32;
            byte first = e[0];
            if (first == 0) return 0;                        // end marker (pos stays, repeated calls keep returning 0)
            *pos = p + 1;
            if (first == 0xE5) { lfnOk = false; continue; }

            byte attr = e[11];
            if (attr == 0x0F) { LfnPart(e); continue; }
            if ((attr & 0x08) != 0) { lfnOk = false; continue; }

            BuildName(e);
            if (nm[0] == (byte)'.' && (nm[1] == 0 || (nm[1] == (byte)'.' && nm[2] == 0))) continue;

            uint k = 0;
            while (k < 255 && nm[k] != 0) { rec[12 + k] = nm[k]; k++; }
            rec[12 + k] = 0;
            *(uint*)rec = *(uint*)(e + 28);
            *(uint*)(rec + 4) = attr;
            *(uint*)(rec + 8) = k;
            return 1;
        }
    }
}
