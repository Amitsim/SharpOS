#if !USERDISK
// Fat.Write.cs - FAT32 write path: arming, file/dir creation, unlink, write, truncate, revalidation.

static unsafe partial class Fat
{
    // ------------------------------------------------------------ arming & dirty bit

    public static bool EnableWrites()
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        bool r = EnableLocked();
        Mutex.Release(m);
        return r;
    }

    static bool EnableLocked()
    {
        Err = 0;
        if (!Mounted) return Fail(1);
        if (Writable) return true;

        byte* e = Gpt.Entry(Part - 1);
        if (e == null || !Gpt.IsUsed(e)) return Fail(2);

        Nvme.EnableWrites(Gpt.First(e), Gpt.Last(e) + 1);
        Writable = true;
        if (!BeginWrites())
        {
            Writable = false;
            Nvme.DisableWrites();
            return false;
        }
        return true;
    }

    // Marks FSInfo hints unknown and clears FAT[1]'s clean-shutdown bit while armed.
    static bool BeginWrites()
    {
        if (fsiSec != 0 && fsiSec != 0xFFFF)
        {
            byte* s = stackalloc byte[512];
            ulong at = PartOff + (ulong)fsiSec * Bps;
            if (Nvme.ReadBytes(at, 512, s) && *(uint*)s == 0x41615252u && *(uint*)(s + 484) == 0x61417272u)
            {
                *(uint*)(s + 488) = 0xFFFFFFFFu;
                *(uint*)(s + 492) = 0xFFFFFFFFu;
                if (!Nvme.WriteBytes(at, 512, s)) { Err = 12; return false; }
            }
        }

        uint f1 = FatGet(1);
        if (f1 == 0xFFFFFFFFu) return false;
        cleanAtStart = (f1 & 0x08000000u) != 0;
        if (cleanAtStart && !FatSet(1, f1 & ~0x08000000u)) return false;
        dirtyMarked = true;
        return true;
    }

    public static bool DisableWrites()
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        bool r = DisableLocked();
        Mutex.Release(m);
        return r;
    }

    static bool DisableLocked()
    {
        if (!Writable) return true;
        bool ok = true;
        if (dirtyMarked && cleanAtStart)
        {
            uint f1 = FatGet(1);
            if (f1 == 0xFFFFFFFFu || !FatSet(1, f1 | 0x08000000u)) ok = false;
        }
        if (!Nvme.Flush()) ok = false;
        Writable = false;
        dirtyMarked = false;
        Nvme.DisableWrites();
        return ok;
    }

    public static bool Sync()
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        bool r = Writable && Nvme.Flush();
        Mutex.Release(m);
        return r;
    }

    // ------------------------------------------------------------ create

    /// <summary>
    /// Creates a new file or subdirectory inside parent directory cluster <paramref name="dir"/>.
    /// Writes LFN entries first and the 8.3 entry last so a crash never leaves a half-created entry.
    /// </summary>
    static int CreateIn(uint dir, byte* name, int nlen, bool isDir, FatEnt* res)
    {
        if (!ValidName(name, nlen))
            return Rings.EInval;

        FatEnt existing = default;
        Err = 0;
        if (Scan(dir, name, nlen, &existing, false))
            return Rings.EExist;
        if (Err == 3)
            return Rings.EIo;

        byte* shortName11 = stackalloc byte[12];
        byte ntCaseFlags = 0;
        uint lfnCount = 0;

        if (Make83(name, nlen, shortName11, &ntCaseFlags))
        {
            Err = 0;
            if (ShortTaken(dir, shortName11))
                return Rings.EExist;
            if (Err == 3)
                return Rings.EIo;
        }
        else
        {
            if (!MakeShort(dir, name, nlen, shortName11))
                return ErrToRings();
            lfnCount = (uint)((nlen + 12) / 13);
        }

        uint totalSlots = lfnCount + 1;
        uint* slotClu = stackalloc uint[24];
        uint* slotIdx = stackalloc uint[24];

        if (!FindFree(dir, totalSlots, slotClu, slotIdx))
            return ErrToRings();

        uint newClu = 0;
        if (isDir)
        {
            newClu = AllocCluster();
            if (newClu == 0)
                return ErrToRings();
            if (!ZeroCluster(newClu))
                return ErrToRings();

            byte* dot = stackalloc byte[12];
            for (int i = 0; i < 11; i++)
                dot[i] = (byte)' ';

            dot[0] = (byte)'.';
            BuildShort(cbuf, dot, 0, 0x10, newClu, 0);

            dot[1] = (byte)'.';
            uint parentClu = (dir == RootCluster) ? 0u : dir;
            BuildShort(cbuf + 32, dot, 0, 0x10, parentClu, 0);

            if (!StoreRange(newClu, 0, 64))
                return ErrToRings();
        }

        byte* entryBuf = stackalloc byte[32];
        byte checksum = Sum(shortName11);

        for (uint k = 0; k < lfnCount; k++)
        {
            uint ordinal = lfnCount - k;
            bool isLastPiece = (k == 0);
            BuildLfn(entryBuf, name, nlen, ordinal, isLastPiece, checksum);

            if (!PutEntry(slotClu[k], slotIdx[k], entryBuf))
                return ErrToRings();
        }

        byte attr = isDir ? (byte)0x10 : (byte)0x20;
        BuildShort(entryBuf, shortName11, ntCaseFlags, attr, newClu, 0);

        if (!PutEntry(slotClu[lfnCount], slotIdx[lfnCount], entryBuf))
            return ErrToRings();

        res->Cluster = newClu;
        res->Size = 0;
        res->Attr = attr;
        res->DirClu = slotClu[lfnCount];
        res->DirIdx = slotIdx[lfnCount];
        return 0;
    }

    public static int CreateAt(uint dirGen, uint dirStart, char* path, int len, bool isDir, FatEnt* res, uint* gen)
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        int r = CreateAtLocked(dirGen, dirStart, path, len, isDir, res, gen);
        Mutex.Release(m);
        return r;
    }

    static int CreateAtLocked(uint dirGen, uint dirStart, char* path, int len, bool isDir, FatEnt* res, uint* gen)
    {
        if (!Mounted) return Rings.ENoVol;
        if (dirGen != Gen) return Rings.EBadObj;
        if (!Writable) return Rings.ERoFs;
        if (HasDot(path, len)) return Rings.EInval;

        int k = 0, nlen = 0;
        if (!SplitLast(path, len, &k, &nlen)) return Rings.EInval;

        uint pd = 0;
        int pr = ParentOf(dirStart, path, k, &pd);
        if (pr != 0) return pr;

        byte* name = stackalloc byte[260];
        for (int i = 0; i < nlen; i++) name[i] = (byte)path[k + i];

        int r = CreateIn(pd, name, nlen, isDir, res);
        if (r == 0) *gen = Gen;
        return r;
    }

    // ------------------------------------------------------------ unlink / rmdir

    public static int UnlinkAt(uint dirGen, uint dirStart, char* path, int len, bool wantDir)
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        int r = UnlinkAtLocked(dirGen, dirStart, path, len, wantDir);
        Mutex.Release(m);
        return r;
    }

    static int UnlinkAtLocked(uint dirGen, uint dirStart, char* path, int len, bool wantDir)
    {
        if (!Mounted) return Rings.ENoVol;
        if (dirGen != Gen) return Rings.EBadObj;
        if (!Writable) return Rings.ERoFs;
        if (HasDot(path, len)) return Rings.EInval;

        int k = 0, nlen = 0;
        if (!SplitLast(path, len, &k, &nlen)) return Rings.EInval;

        uint pd = 0;
        int pr = ParentOf(dirStart, path, k, &pd);
        if (pr != 0) return pr;

        byte* name = stackalloc byte[260];
        for (int i = 0; i < nlen; i++) name[i] = (byte)path[k + i];

        FatEnt t = default;
        Err = 0;
        if (!Scan(pd, name, nlen, &t, false))
            return Err == 3 ? Rings.EIo : Rings.ENoEnt;

        bool isDir = (t.Attr & 0x10) != 0;
        if (isDir != wantDir) return Rings.EType;

        if (isDir)
        {
            int empty = DirEmpty(t.Cluster);
            if (empty < 0) return empty;
            if (empty == 0) return Rings.ENotEmpty;
        }

        // Crash safety: mark directory entries deleted first, then free the FAT chain.
        for (uint i = 0; i < locN; i++)
        {
            uint lc = locBuf[i];
            uint li = locBuf[22 + i];
            if (!ReadCluster(lc)) return Rings.EIo;
            cbuf[li * 32] = 0xE5; // <--- The name is un-linked
            if (!StoreRange(lc, li * 32, 1)) return Rings.EIo;
        }

        if (t.Cluster >= 2 && !FreeChain(t.Cluster))
            return Rings.EIo;

        Epoch++;
        return 0;
    }

    // ------------------------------------------------------------ write / truncate

    static bool FileEntry(uint dirClu, uint idx, uint* start, uint* size)
    {
        if (idx >= ClusterBytes / 32 || dirClu < 2 || dirClu >= Clusters + 2) return false;
        if (!ReadCluster(dirClu)) return false;
        byte* e = cbuf + idx * 32;
        if (e[0] == 0 || e[0] == 0xE5 || (e[11] & 0x18) != 0) return false;
        *start = ((uint)(*(ushort*)(e + 20)) << 16) | *(ushort*)(e + 26);
        *size = *(uint*)(e + 28);
        return true;
    }

    public static int WriteAt(uint gen, uint dirClu, uint idx, uint off, byte* src, uint n,
                              uint* hStart, uint* hSize, uint* cur, uint* curIdx)
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        int r = WriteAtLocked(gen, dirClu, idx, off, src, n, hStart, hSize, cur, curIdx);
        Mutex.Release(m);
        return r;
    }

    /// <summary>
    /// Writes <paramref name="n"/> bytes at file offset <paramref name="off"/> (FatMutex held).
    /// Grows the FAT cluster chain as needed, writes data first, then updates the directory entry.
    /// </summary>
    static int WriteAtLocked(
        uint gen, uint dirClu, uint idx,
        uint off, byte* src, uint n,
        uint* hStart, uint* hSize, uint* cur, uint* curIdx)
    {
        if (!Mounted || gen != Gen) return Rings.EBadObj;
        if (!Writable) return Rings.ERoFs;
        if (n == 0) return 0;

        uint start = 0, size = 0;
        if (!FileEntry(dirClu, idx, &start, &size)) return Rings.EBadObj;
        if (*hStart != 0 && *hStart != start) return Rings.EBadObj;
        if (off > size) return Rings.ERange;
        if ((ulong)off + n > 0xFFFFFFFFUL) return Rings.E2Big;

        uint end = off + n;
        uint firstClusterIdx = off / ClusterBytes;
        uint lastClusterIdx = (uint)(((ulong)end + ClusterBytes - 1) / ClusterBytes) - 1;

        uint first = start;
        bool fresh = false;
        if (first < 2)
        {
            first = AllocCluster();
            if (first == 0) return ErrToRings();
            if (!ZeroCluster(first)) return ErrToRings();
            fresh = true;
        }

        uint ci = 0;
        uint c = first;
        if (!fresh && *cur >= 2 && *curIdx <= firstClusterIdx)
        {
            c = *cur;
            ci = *curIdx;
        }

        uint startWriteClu = (ci == firstClusterIdx) ? c : 0;

        while (ci < lastClusterIdx)
        {
            Err = 0;
            uint nx = Next(c);
            if (nx == 0)
            {
                if (Err == 3) return Rings.EIo;

                nx = AllocCluster();
                if (nx == 0)
                {
                    if (Err != 14) return Rings.EIo;
                    break;               // disk full: write what already fits
                }
                if (!ZeroCluster(nx)) return Rings.EIo;
                if (!FatSet(c, nx)) return Rings.EIo;
            }

            c = nx;
            ci++;
            if (ci == firstClusterIdx)
                startWriteClu = c;
        }

        if (startWriteClu == 0)
            return Rings.ENoSpc;

        if (ci < lastClusterIdx)
        {
            ulong maxEnd = ((ulong)ci + 1) * ClusterBytes;
            n = (uint)(maxEnd - off);
            end = off + n;
        }

        // Write payload data first (before updating the directory entry's size/cluster).
        uint done = 0;
        uint inOff = off % ClusterBytes;
        c = startWriteClu;
        ci = firstClusterIdx;

        while (done < n)
        {
            uint take = ClusterBytes - inOff;
            if (take > n - done) take = n - done;

            ulong diskOffset = dataOff + (ulong)(c - 2) * ClusterBytes + inOff;
            if (!Nvme.WriteBytes(diskOffset, take, src + done))
            {
                Err = 12;
                break;
            }
            if (cbufClu == c)
                Heap.Copy(cbuf + inOff, src + done, take);

            done += take;
            inOff = 0;
            *cur = c;
            *curIdx = ci;

            if (done == n) break;
            c = Next(c);
            if (c == 0) break;
            ci++;
        }

        uint newSize = (off + done > size) ? (off + done) : size;
        if (newSize != size || fresh)
        {
            if (!ReadCluster(dirClu)) return (done > 0) ? (int)done : Rings.EIo;
            byte* e = cbuf + idx * 32;
            if (fresh)
            {
                *(ushort*)(e + 20) = (ushort)(first >> 16);
                *(ushort*)(e + 26) = (ushort)first;
            }
            e[11] |= 0x20;
            *(uint*)(e + 28) = newSize;
            if (!StoreRange(dirClu, idx * 32, 32)) return (done > 0) ? (int)done : Rings.EIo;
        }

        *hStart = first;
        *hSize = newSize;

        if (done == 0)
            return (Err == 12) ? Rings.EIo : Rings.ENoSpc;

        return (int)done;
    }

    public static int TruncateAt(uint gen, uint dirClu, uint idx, uint newSize,
                                 uint* hStart, uint* hSize, uint* cur, uint* curIdx)
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        int r = TruncateAtLocked(gen, dirClu, idx, newSize, hStart, hSize, cur, curIdx);
        Mutex.Release(m);
        return r;
    }

    /// <summary>
    /// Shrinks a file to <paramref name="newSize"/> bytes (FatMutex held).
    /// Updates the directory entry BEFORE freeing clusters so a crash never cross-links data.
    /// </summary>
    static int TruncateAtLocked(
        uint gen, uint dirClu, uint idx, uint newSize,
        uint* hStart, uint* hSize, uint* cur, uint* curIdx)
    {
        if (!Mounted || gen != Gen) return Rings.EBadObj;
        if (!Writable) return Rings.ERoFs;

        uint start = 0, size = 0;
        if (!FileEntry(dirClu, idx, &start, &size)) return Rings.EBadObj;
        if (*hStart != 0 && *hStart != start) return Rings.EBadObj;
        if (newSize > size) return Rings.EInval;

        if (newSize == size)
        {
            *hStart = start;
            *hSize = size;
            return 0;
        }

        uint keepStart = start;
        uint keepLast = 0;
        uint tail = 0;

        if (newSize == 0)
        {
            keepStart = 0;
            tail = start;
        }
        else
        {
            uint lastKeepIdx = (newSize - 1) / ClusterBytes;
            uint c = start;
            for (uint i = 0; i < lastKeepIdx && c != 0; i++)
            {
                Err = 0;
                c = Next(c);
                if (c == 0 && Err == 3) return Rings.EIo;
            }
            keepLast = c;
            if (c != 0)
            {
                Err = 0;
                tail = Next(c);
                if (tail == 0 && Err == 3) return Rings.EIo;
            }
        }

        // 1. Update directory entry, 2. terminate chain, 3. free orphaned tail clusters.
        if (!ReadCluster(dirClu)) return Rings.EIo;
        byte* e = cbuf + idx * 32;
        *(ushort*)(e + 20) = (ushort)(keepStart >> 16);
        *(ushort*)(e + 26) = (ushort)keepStart;
        *(uint*)(e + 28) = newSize;
        if (!StoreRange(dirClu, idx * 32, 32)) return Rings.EIo;

        if (keepLast != 0 && !FatSet(keepLast, 0x0FFFFFFFu)) return Rings.EIo;
        if (tail >= 2 && !FreeChain(tail)) return Rings.EIo;

        Epoch++;
        *hStart = keepStart;
        *hSize = newSize;
        *cur = keepStart;
        *curIdx = 0;
        return 0;
    }

    // ------------------------------------------------------------ stale handle revalidation

    public static bool Revalidate(uint gen, uint dirClu, uint idx, uint start, bool isDir, uint* size, uint* newStart)
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        bool r = RevalidateLocked(gen, dirClu, idx, start, isDir, size, newStart);
        Mutex.Release(m);
        return r;
    }

    static bool RevalidateLocked(uint gen, uint dirClu, uint idx, uint start, bool isDir, uint* size, uint* newStart)
    {
        *size = 0;
        *newStart = start;

        if (!Mounted || gen != Gen) return false;
        if (idx == 0xFFFF) return isDir && start == RootCluster;
        if (idx >= ClusterBytes / 32 || dirClu < 2 || dirClu >= Clusters + 2) return false;
        if (!ReadCluster(dirClu)) return false;

        byte* e = cbuf + idx * 32;
        if (e[0] == 0 || e[0] == 0xE5 || (e[11] & 0x08) != 0) return false;
        if (((e[11] & 0x10) != 0) != isDir) return false;

        uint cl = ((uint)(*(ushort*)(e + 20)) << 16) | *(ushort*)(e + 26);
        if (isDir && cl < 2) cl = RootCluster;
        if (start != 0 && cl != start) return false;

        *newStart = cl;
        *size = *(uint*)(e + 28);
        return true;
    }
}
#endif
