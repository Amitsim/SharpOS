using System;

namespace UserSpace.Blkbench;

// 4c condition 3: sequential read throughput through blkd, to compare with the kernel's `perf nvme`.
//   blkbench.elf   slot 0 = a read-only slice (init: `blkbench <lba> <count>`; the slice should be >= 128 MiB)
// Four configurations: 4 KiB x QD1, 4 KiB x QD8, 32 KiB x QD1, 32 KiB x QD8, each 128 MiB, sequential from the start of the
// slice (wrapping). The clock is the kernel's 10 ms tick, so run it on a slice big enough that each run takes >= 100 ms.
// Out-of-order completions may reuse a buffer region that is still in flight: the data is never looked at.

static unsafe class Program
{
    const ulong TotalBytes = 128UL << 20;

    static ulong Ticks() { Sys.Barrier(); return *(ulong*)(Abi.InfoVa + 8); }

    static int Run(BlkConn* c, uint reqPages, uint qd, ulong* ticksOut)
    {
        uint blocks = reqPages * 4096 / c->LbaSize;
        ulong total = TotalBytes / (reqPages * 4096UL);
        if (c->Lbas < blocks) return Abi.ERange;

        uint* rec = stackalloc uint[16];
        ulong pos = 0, sent = 0, done = 0;
        uint inflight = 0, tag = 0;
        ulong t0 = Ticks();
        while (done < total)
        {
            while (inflight < qd && sent < total)
            {
                BlkReq q = default;
                q.Tag = ++tag; q.Buf = (uint)c->BufId; q.Lba = pos; q.Count = blocks;
                q.Off = (uint)(sent % qd) * reqPages * 4096;
                int rc = Sys.ChanSendH(c->Ch, &q, sizeof(BlkReq), Blk.OpRead, -1, 0);
                if (rc < 0) return rc;
                pos += blocks;
                if (pos + blocks > c->Lbas) pos = 0;
                sent++; inflight++;
            }
            int r = Sys.ChanRecv(c->Ch, rec);
            if (r == 1)
            {
                BlkRep* p = (BlkRep*)(rec + 4);
                if (rec[0] != (Blk.OpRead | Blk.Reply) || p->Status != 0) return p->Status < 0 ? p->Status : Abi.EIo;
                inflight--; done++;
            }
            else if (r == 0) Sys.ChanWait(c->Ch);
            else return r;
        }
        *ticksOut = Ticks() - t0;
        return 0;
    }

    static void Report(string name, ulong ticks)
    {
        Sys.Print("  "); Sys.Print(name); Sys.Print(": ");
        if (ticks == 0) { Sys.Print("too fast to measure, use a bigger run\n"); return; }
        ulong mib = TotalBytes >> 20;
        ulong ms = ticks * 10;
        Sys.PrintI((long)(mib * 1000 / ms)); Sys.Print(" MiB/s  (");
        Sys.PrintI((long)ms); Sys.Print(" ms)\n");
    }

    static void Main()
    {
        BlkConn c = default;
        int rc = BlkClient.Info(&c, 0);
        if (rc < 0) { Sys.Print("blkbench: Info failed "); Sys.PrintI(rc); Sys.Print("\n"); Sys.Exit(1); }
        rc = BlkClient.Register(&c, 64, BlkClient.BufVa);
        if (rc < 0) { Sys.Print("blkbench: Register failed "); Sys.PrintI(rc); Sys.Print("\n"); Sys.Exit(1); }

        Sys.Print("blkbench: "); Sys.PrintI((long)(c.Lbas * c.LbaSize >> 20)); Sys.Print(" MiB slice, 128 MiB per run\n");
        ulong t = 0;
        uint* rp = stackalloc uint[4]; rp[0] = 1; rp[1] = 1; rp[2] = 8; rp[3] = 8;     // request pages
        uint* qd = stackalloc uint[4]; qd[0] = 1; qd[1] = 8; qd[2] = 1; qd[3] = 8;
        for (int i = 0; i < 4; i++)
        {
            rc = Run(&c, rp[i], qd[i], &t);
            if (rc < 0) { Sys.Print("blkbench: run failed "); Sys.PrintI(rc); Sys.Print("\n"); Sys.Exit(1); }
            Sys.Print(rp[i] == 1 ? "4 KiB" : "32 KiB"); Sys.Print(" QD"); Sys.PrintI(qd[i]);
            Report("", t);
        }
        BlkClient.Unregister(&c);
        Sys.Print("blkbench done\n");
        Sys.Exit(0);
    }
}