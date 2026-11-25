using System;

namespace UserSpace;

// Phase 4c: GPT lookup in user space, so init can slice a partition by number instead of by hand-copied LBAs.
// ch = any channel that covers the whole disk (a read-only slice from blkd is enough).
// slot is the GPT entry index, 0-based. The kernel shell's 'parts' prints slot + 1.

public static unsafe class UserGpt
{
    // 0 = found: *first / *last = first and last LBA of the partition.
    // ENoEnt = the slot is empty or does not exist, EInval = no valid primary GPT header.
    public static int Entry(int ch, uint slot, ulong* first, ulong* last)
    {
        BlkConn c = default;
        int rc = BlkClient.Info(&c, ch);
        if (rc < 0) return rc;
        rc = BlkClient.Register(&c, 8, BlkClient.BufVa);
        if (rc < 0) return rc;

        int res = Lookup(&c, slot, first, last);
        BlkClient.Unregister(&c);
        return res;
    }

    static int Lookup(BlkConn* c, uint slot, ulong* first, ulong* last)
    {
        uint lbs = c->LbaSize;
        int rc = BlkClient.Read(c, 1, 1, 0);                              // primary header at LBA 1
        if (rc != 0) return rc;
        byte* h = c->Va;
        if (*(ulong*)h != 0x5452415020494645UL) return Abi.EInval;         // "EFI PART"

        ulong entLba = *(ulong*)(h + 72);
        uint num = *(uint*)(h + 80), esz = *(uint*)(h + 84);
        if (num == 0 || num > 1024 || esz < 128 || esz > 512 || (esz & 7) != 0) return Abi.EInval;
        if (slot >= num) return Abi.ENoEnt;

        ulong byteOff = entLba * lbs + (ulong)slot * esz;
        ulong blk = byteOff / lbs;
        uint inOff = (uint)(byteOff % lbs);
        uint count = (inOff + esz + lbs - 1) / lbs;
        if (blk >= c->Lbas) return Abi.EInval;
        rc = BlkClient.Read(c, blk, count, 0);
        if (rc != 0) return rc;

        byte* e = c->Va + inOff;
        bool used = false;
        for (int i = 0; i < 16; i++) if (e[i] != 0) { used = true; break; }   // type GUID all zero = unused
        if (!used) return Abi.ENoEnt;
        *first = *(ulong*)(e + 32);
        *last = *(ulong*)(e + 40);
        if (*last < *first || *last >= c->Lbas) return Abi.EInval;
        return 0;
    }
}