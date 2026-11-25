#if !USERDISK
// Fat.cs - FAT32 volume state, geometry, mounting, and diagnostics.
//
// Every public entry point across Fat.*.cs takes Locks.FatMutex() itself (not recursive:
// callers must not hold it). Lock order is RingMutex -> FatMutex -> NvmeMutex -> HeapMutex.
// Gen is bumped on every Mount; Epoch is bumped on unlink / rmdir / truncate.

unsafe struct FatEnt
{
    public uint Cluster;
    public uint Size;
    public uint Attr;     // bit 4 (0x10) = directory
    public uint DirClu;   // cluster holding this entry in its parent directory
    public uint DirIdx;   // 32-byte entry index inside DirClu (0xFFFF = volume root)
}

static unsafe partial class Fat
{
    public static bool Mounted;
    public static bool Writable;
    public static uint Err, Part, Gen, Epoch;
    public static uint Bps, Spc, ClusterBytes, Clusters, RootCluster;
    public static ulong PartOff;
    public static ulong ClusterReads, FatSectorReads;
    public static ulong Allocs, Frees;

    static ulong fatOff, dataOff, fbufSec;
    static uint cbufClu;                 // cluster currently cached in cbuf (0 = none)
    static byte* cbuf;                   // one-cluster bounce/cache buffer
    static byte* fbuf;                   // one-sector FAT cache buffer
    static byte* nm;                     // decoded entry name buffer (ASCII, NUL-terminated)
    static byte* lfn;                    // long-file-name assembly buffer
    static byte lfnSum;
    static uint lfnCount;
    static bool lfnOk;

    static uint nFats, fatSecs, fsiSec, allocHint;
    static bool dirtyMarked, cleanAtStart;
    static uint* locBuf;                 // [0..21] cluster, [22..43] slot index for Scan -> Unlink
    static uint locN;

    public static string ErrText()
    {
        uint e = Err;
        if (e == 1)  return "no NVMe/GPT (run 'nvme' and 'parts')";
        if (e == 2)  return "no such partition";
        if (e == 3)  return "disk read failed";
        if (e == 4)  return "not a FAT volume (bad boot sector)";
        if (e == 5)  return "not FAT32 (FAT12/16, exFAT, NTFS or encrypted)";
        if (e == 6)  return "odd geometry (cluster > 64 KiB)";
        if (e == 7)  return "out of memory";
        if (e == 8)  return "path not found";
        if (e == 9)  return "not a directory";
        if (e == 10) return "is a directory";
        if (e == 11) return "volume changed while listing";
        if (e == 12) return "disk write failed";
        if (e == 13) return "volume is not writable (run 'writeon')";
        if (e == 14) return "no free clusters";
        if (e == 15) return "already exists";
        if (e == 16) return "directory not empty";
        if (e == 17) return "invalid file name";
        if (e == 18) return "directory full";
        return "unknown error";
    }

    static bool Fail(uint e)
    {
        Err = e;
        return false;
    }

    static int ErrToRings()
    {
        uint e = Err;
        if (e == 3 || e == 12) return Rings.EIo;
        if (e == 13) return Rings.ERoFs;
        if (e == 14 || e == 18) return Rings.ENoSpc;
        if (e == 15) return Rings.EExist;
        if (e == 16) return Rings.ENotEmpty;
        if (e == 17) return Rings.EInval;
        if (e == 8) return Rings.ENoEnt;
        return Rings.EIo;
    }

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
        if (Writable)
            DisableLocked();

        Mounted = false;
        Err = 0;
        Gen++;                           // invalidate all handles opened before this mount
        cbufClu = 0;

        if (!Nvme.Ready || !Gpt.Valid)
            return Fail(1);

        byte* e = Gpt.Entry(part - 1);
        if (e == null || !Gpt.IsUsed(e))
            return Fail(2);

        PartOff = Gpt.First(e) * Nvme.LbaSize;

        byte* b = stackalloc byte[512];
        if (!Nvme.ReadBytes(PartOff, 512, b))
            return Fail(3);
        if (b[510] != 0x55 || b[511] != 0xAA)
            return Fail(4);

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

        if (bps != 512 && bps != 1024 && bps != 2048 && bps != 4096)
            return Fail(4);
        if (spc == 0 || (spc & (spc - 1)) != 0 || spc > 128)
            return Fail(4);
        if (rsv == 0 || nf == 0 || nf > 4)
            return Fail(4);
        if (rootEnt != 0 || fsz16 != 0 || fsz32 == 0)
            return Fail(5);

        uint tot = tot16 != 0 ? tot16 : tot32;
        ulong meta = (ulong)rsv + (ulong)nf * fsz32;
        if (tot <= meta)
            return Fail(4);

        uint clusters = (uint)((tot - meta) / spc);
        if (clusters < 65525)            // FAT32 by the spec's cluster-count rule
            return Fail(5);
        if (root < 2)
            return Fail(4);

        uint cb = bps * spc;
        if (cb > 65536)
            return Fail(6);

        if (cbuf != null) { Heap.Free(cbuf); cbuf = null; }
        if (fbuf != null) { Heap.Free(fbuf); fbuf = null; }
        if (nm == null) { nm = Heap.Alloc<byte>(272); lfn = Heap.Alloc<byte>(272); }
        if (locBuf == null) locBuf = Heap.Alloc<uint>(44);

        cbuf = Heap.Alloc<byte>(cb);
        fbuf = Heap.Alloc<byte>(bps);
        if (cbuf == null || fbuf == null || nm == null || lfn == null || locBuf == null)
            return Fail(7);

        Bps = bps;
        Spc = spc;
        ClusterBytes = cb;
        Clusters = clusters;
        RootCluster = root;

        fatOff = PartOff + (ulong)rsv * bps;
        dataOff = PartOff + meta * bps;
        fbufSec = ~0UL;
        cbufClu = 0;
        lfnOk = false;

        Part = part;
        Mounted = true;
        nFats = nf;
        fatSecs = fsz32;
        fsiSec = *(ushort*)(b + 48);
        allocHint = 2;
        dirtyMarked = false;
        return true;
    }

    public static void Dump()
    {
        Efi.Print("  FAT32 on partition "); Efi.PrintDec(Part); Efi.Print(": ");
        Efi.PrintDec(Bps); Efi.Print(" B/sector, ");
        Efi.PrintDec(Spc); Efi.Print(" sectors/cluster, ");
        Efi.PrintDec(Clusters); Efi.Print(" clusters, root cluster ");
        Efi.PrintDec(RootCluster); Efi.Print("\n");
    }
}
#endif
