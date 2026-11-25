#if !USERDISK
// Fat.Table.cs - FAT table lookups/updates and single-cluster disk I/O (FatMutex held).

static unsafe partial class Fat
{
    // Loads cluster c into cbuf unless it is already cached.
    static bool ReadCluster(uint c)
    {
        if (c < 2 || c >= Clusters + 2)
            return false;
        if (cbufClu == c)
            return true;

        cbufClu = 0;
        ClusterReads++;
        if (!Nvme.ReadBytes(dataOff + (ulong)(c - 2) * ClusterBytes, ClusterBytes, cbuf))
            return false;

        cbufClu = c;
        return true;
    }

    // Zeroes cluster c on disk and leaves it cached in cbuf.
    static bool ZeroCluster(uint c)
    {
        Heap.Fill(cbuf, 0, ClusterBytes);
        cbufClu = 0;
        if (!Nvme.WriteBytes(dataOff + (ulong)(c - 2) * ClusterBytes, ClusterBytes, cbuf))
        {
            Err = 12;
            return false;
        }
        cbufClu = c;
        return true;
    }

    // Flushes cbuf[off .. off + len) to cluster c on disk.
    static bool StoreRange(uint c, uint off, uint len)
    {
        if (cbufClu != c)
        {
            Err = 12;
            return false;
        }
        if (!Nvme.WriteBytes(dataOff + (ulong)(c - 2) * ClusterBytes + off, len, cbuf + off))
        {
            Err = 12;
            return false;
        }
        return true;
    }

    // Next cluster in the chain, or 0 at end-of-chain / bad / unreadable.
    static uint Next(uint c)
    {
        ulong sec = ((ulong)c * 4) / Bps;
        if (sec != fbufSec)
        {
            FatSectorReads++;
            if (!Nvme.ReadBytes(fatOff + sec * Bps, Bps, fbuf))
            {
                Err = 3;
                return 0;
            }
            fbufSec = sec;
        }

        uint v = *(uint*)(fbuf + (c * 4) % Bps) & 0x0FFFFFFFu;
        if (v < 2 || v >= Clusters + 2)
            return 0;

        return v;
    }

    // Raw 28-bit FAT entry for cluster c, or 0xFFFFFFFF on disk read failure.
    static uint FatGet(uint c)
    {
        ulong sec = ((ulong)c * 4) / Bps;
        if (sec != fbufSec)
        {
            FatSectorReads++;
            if (!Nvme.ReadBytes(fatOff + sec * Bps, Bps, fbuf))
            {
                Err = 3;
                return 0xFFFFFFFFu;
            }
            fbufSec = sec;
        }
        return *(uint*)(fbuf + (c * 4) % Bps) & 0x0FFFFFFFu;
    }

    // Writes entry c in every FAT copy, preserving the reserved upper 4 bits.
    static bool FatSet(uint c, uint v)
    {
        if (FatGet(c) == 0xFFFFFFFFu)
            return false;

        uint* p = (uint*)(fbuf + (c * 4) % Bps);
        *p = (*p & 0xF0000000u) | (v & 0x0FFFFFFFu);

        ulong sec = fbufSec;
        for (uint i = 0; i < nFats; i++)
        {
            ulong off = fatOff + (sec + (ulong)i * fatSecs) * Bps;
            if (!Nvme.WriteBytes(off, Bps, fbuf))
            {
                Err = 12;
                return false;
            }
        }
        return true;
    }

    // Allocates one free cluster, marks it end-of-chain, and returns it (0 = full or I/O error).
    static uint AllocCluster()
    {
        uint total = Clusters + 2;
        uint c = (allocHint < 2 || allocHint >= total) ? 2u : allocHint;

        for (uint k = 0; k < Clusters; k++)
        {
            uint v = FatGet(c);
            if (v == 0xFFFFFFFFu)
                return 0;

            if (v == 0)
            {
                if (!FatSet(c, 0x0FFFFFFFu))
                    return 0;

                allocHint = c + 1;
                Allocs++;
                return c;
            }

            c++;
            if (c >= total)
                c = 2;
        }

        Err = 14;
        return 0;
    }

    // Frees an entire FAT cluster chain starting at c.
    static bool FreeChain(uint c)
    {
        uint hops = 0;
        while (c >= 2 && c < Clusters + 2 && hops++ < 0x1000000)
        {
            uint nx = FatGet(c);
            if (nx == 0xFFFFFFFFu)
                return false;
            if (!FatSet(c, 0))
                return false;

            Frees++;
            if (c < allocHint)
                allocHint = c;

            if (nx < 2 || nx >= Clusters + 2)
                break;
            c = nx;
        }
        return true;
    }
}
#endif
