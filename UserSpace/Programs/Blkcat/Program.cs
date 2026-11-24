using System;

namespace UserSpace.Blkcat;

// Phase 4a acceptance client. init runs it with ONE slice channel in slot 0 ("blkcat <lba> <count>" makes the slice
// read-only). It reads the first blocks of its slice through a registered buffer, hex dumps the start of each,
// then checks what the server must refuse: a write, a read past the end of the slice, a read with a bad buffer id.

static unsafe class Program
{
    static int fails;

    static void Check(string name, bool ok)
    {
        if (!ok) fails++;
        Sys.Print(ok ? "  ok   " : "  FAIL ");
        Sys.Print(name);
        Sys.Print("\n");
    }

    static void Hex2(byte v)
    {
        byte* b = stackalloc byte[3];
        int hi = v >> 4, lo = v & 15;
        b[0] = (byte)(hi < 10 ? '0' + hi : 'a' + hi - 10);
        b[1] = (byte)(lo < 10 ? '0' + lo : 'a' + lo - 10);
        b[2] = 0;
        Sys.Print(b);
    }

    static void Main()
    {
        BlkConn c = default;
        int rc = BlkClient.Info(&c, 0);
        if (rc < 0) { Sys.Print("blkcat: Info failed "); Sys.PrintI(rc); Sys.Print("\n"); Sys.Exit(1); }
        Sys.Print("blkcat: slice of "); Sys.PrintI((long)c.Lbas); Sys.Print(" blocks of "); Sys.PrintI(c.LbaSize);
        Sys.Print(c.Rw != 0 ? ", read-write\n" : ", read-only\n");

        rc = BlkClient.Register(&c, 8, BlkClient.BufVa);
        Check("register an 8 page buffer", rc == 0);
        if (rc < 0) Sys.Exit(1);

        uint maxBlocks = 8 * 4096 / c.LbaSize;
        uint n = c.Lbas < maxBlocks ? (uint)c.Lbas : maxBlocks;
        for (uint i = 0; i < 8 * 4096; i++) c.Va[i] = 0xEE;                 // so "the data really arrived" means something
        rc = BlkClient.Read(&c, 0, n, 0);
        Check("read the first blocks", rc == 0);

        uint show = n < 4 ? n : 4;
        for (uint b = 0; b < show; b++)
        {
            Sys.Print("  block "); Sys.PrintI(b); Sys.Print(":");
            for (uint k = 0; k < 24; k++) { Sys.Print(" "); Hex2(c.Va[b * c.LbaSize + k]); }
            Sys.Print("\n");
        }
        Check("buffer was overwritten by the device", c.Va[0] != 0xEE || c.Va[1] != 0xEE || c.Va[2] != 0xEE || c.Va[510] != 0xEE);

        Check("read past the end of the slice refused", BlkClient.Read(&c, c.Lbas, 1, 0) == Abi.ERange);
        Check("read straddling the end refused", c.Lbas < 2 || BlkClient.Read(&c, c.Lbas - 1, 2, 0) == Abi.ERange);
        Check("misaligned buffer offset refused", BlkClient.Read(&c, 0, 1, 512) == Abi.EInval);
        Check("transfer larger than the buffer refused", BlkClient.Read(&c, 0, maxBlocks + 1, 0) == Abi.ERange);
        if (c.Rw == 0) Check("write on a read-only slice refused", BlkClient.Write(&c, 0, 1, 0) == Abi.ENoCap);

        int sub = -1;
        if (c.Lbas >= 2)
        {
            rc = BlkClient.Slice(0, 1, 1, true, &sub);                      // asks for a WRITABLE sub-slice of a read-only slice
            Check("sub-slice request answered", rc == 0);
            if (rc == 0)
            {
                BlkConn s = default;
                Check("sub-slice info", BlkClient.Info(&s, sub) == 0 && s.Lbas == 1);
                Check("rights only shrink (still read-only)", c.Rw != 0 || s.Rw == 0);
                Sys.Close(sub);
            }
        }

        BlkClient.Unregister(&c);
        Sys.Print(fails == 0 ? "blkcat PASS\n" : "blkcat FAIL\n");
        Sys.Exit(fails == 0 ? 0UL : 1UL);
    }
}