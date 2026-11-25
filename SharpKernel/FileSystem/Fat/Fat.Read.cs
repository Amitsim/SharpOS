#if !USERDISK
// Fat.Read.cs - file payload reads.

static unsafe partial class Fat
{
    // Copies up to `max` bytes from the start of the file into dst.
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
        *got = 0;
        Err = 0;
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

    // Positioned read for an open file handle. (*cur, *curIdx) caches the current cluster
    // position so sequential reads avoid re-walking the FAT chain from the start.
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
        uint c = start;
        uint i = 0;

        if (*cur >= 2 && *curIdx <= idx)
        {
            c = *cur;
            i = *curIdx;
        }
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
            *cur = c;
            *curIdx = i;

            uint take = ClusterBytes - inOff;
            if (take > n - done) take = n - done;
            Heap.Copy(dst + done, cbuf + inOff, take);
            done += take;
            inOff = 0;

            if (done == n) return (int)done;

            c = Next(c);
            if (c == 0) return (int)done;
            i++;
        }
    }
}
#endif
