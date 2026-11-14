// Fat.cs - step 8: read-only FAT32 on a GPT partition (ESP, USB-style data partitions).
//
// Mount(n) reads the BPB of GPT partition n. Lookup() resolves a path from the root, List()
// prints a directory (long file names are decoded, ASCII only: other characters show as '?'),
// ReadFile() copies the start of a file into a buffer. No write path exists. FAT12/16, exFAT,
// NTFS and ext4 are not handled: Mount() reports "not FAT32".
//
// One cluster buffer, one cached FAT sector, no locking of its own: the data comes through
// Nvme.ReadBytes (mutexed) but Fat state itself is for a single caller (the shell thread).

unsafe struct FatEnt { public uint Cluster, Size, Attr; }       // Attr bit 4 = directory

static unsafe class Fat
{
    public static bool Mounted;
    public static uint Err, Part;
    public static uint Bps, Spc, ClusterBytes, Clusters, RootCluster;
    public static ulong PartOff;

    static ulong fatOff, dataOff, fbufSec;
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
        return "unknown error";
    }

    static bool Fail(uint e) { Err = e; return false; }

    // ------------------------------------------------------------ mount

    public static bool Mount(uint part)
    {
        Mounted = false; Err = 0;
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

    // ------------------------------------------------------------ clusters

    static bool ReadCluster(uint c)
    {
        if (c < 2 || c >= Clusters + 2) return false;
        return Nvme.ReadBytes(dataOff + (ulong)(c - 2) * ClusterBytes, ClusterBytes, cbuf);
    }

    // Next cluster in the chain, or 0 at the end (end-of-chain, free, bad or unreadable).
    static uint Next(uint c)
    {
        ulong sec = ((ulong)c * 4) / Bps;
        if (sec != fbufSec)
        {
            if (!Nvme.ReadBytes(fatOff + sec * Bps, Bps, fbuf)) { Err = 3; return 0; }
            fbufSec = sec;
        }
        uint v = *(uint*)(fbuf + (c * 4) % Bps) & 0x0FFFFFFF;
        if (v < 2 || v >= Clusters + 2) return 0;
        return v;
    }

    // ------------------------------------------------------------ directory entries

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
    // Returns true when the entry was found (find mode).
    static bool Scan(uint dir, byte* want, int wantLen, FatEnt* res, bool list)
    {
        lfnOk = false;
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
                        Efi.Print("  -- press a key --");
                        Efi.WaitKey();
                        Efi.Print("\r                  \r");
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

    // ------------------------------------------------------------ public API

    // Prints the directory that starts at `cluster` (use RootCluster for "/").
    public static void List(uint cluster)
    {
        Scan(cluster < 2 ? RootCluster : cluster, null, 0, null, true);
    }

    // Resolves a path ('/' or '\' separated, empty = root, case-insensitive) to its entry.
    public static bool Lookup(char* path, int len, FatEnt* res)
    {
        Err = 0;
        if (!Mounted) return Fail(1);

        res->Cluster = RootCluster; res->Size = 0; res->Attr = 0x10;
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

    // Copies up to `max` bytes from the start of the file into dst. *got = bytes copied.
    public static bool ReadFile(FatEnt* f, byte* dst, uint max, uint* got)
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
}
