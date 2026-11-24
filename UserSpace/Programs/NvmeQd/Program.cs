using System;

namespace UserSpace.NvmeQd;

// Phase 3b/3c acceptance. Spawned like devprobe: init claims the SECOND (non-kernel) NVMe controller and moves the
// Dev handle into slot 0. Queues N reads at once, waits for all of them (interrupt driven if the device has MSI-X),
// then reads the same blocks one at a time and compares.

static unsafe class Program
{
    const uint N = 16;

    static void Fail(string what, int rc)
    {
        Sys.Print("nvmeqd: "); Sys.Print(what); Sys.Print(" failed, rc ");
        Sys.PrintI(rc); Sys.Print("\n");
        Sys.Exit(1);
    }

    static void Main()
    {
        NvmeCtl ctl = default;
        NvmeCtl* c = &ctl;

        Err e = NvmeDrv.Init(c, 0);
        if (e != Err.Ok) Fail("NvmeDrv.Init", (int)e);

        Sys.Print("nvmeqd: "); Sys.Print(c->Model);
        Sys.Print(", completion "); Sys.Print(c->Irq >= 0 ? "MSI-X" : "polled");
        Sys.Print(", depth "); Sys.PrintI(c->Depth); Sys.Print("\n");

        uint bpp = 4096 / c->LbaSize;                       // blocks per page
        if (c->NsLbas < (ulong)N * bpp) Fail("namespace too small", -1);

        DmaBuf a = default, b = default;
        e = Dma.Alloc(0, N, &a); if (e != Err.Ok) Fail("Dma.Alloc a", (int)e);
        e = Dma.Alloc(0, N, &b); if (e != Err.Ok) Fail("Dma.Alloc b", (int)e);
        for (ulong i = 0; i < N * 4096UL; i++) { a.Va[i] = 0xA5; b.Va[i] = 0x5A; }

        // ---- N commands in flight at once ----
        int* tags = stackalloc int[(int)N];
        for (uint i = 0; i < N; i++)
        {
            tags[i] = NvmeDrv.Start(c, 0x02, (ulong)i * bpp, bpp, &a, i * 4096);
            if (tags[i] < 0) Fail("Start", tags[i]);
        }
        Sys.Print("  in flight after submit: "); Sys.PrintI(c->Inflight); Sys.Print("\n");
        for (uint i = 0; i < N; i++)
        {
            e = NvmeDrv.Wait(c, tags[i]);
            if (e != Err.Ok) Fail("Wait", (int)e);
        }

        // ---- the same blocks, one command at a time ----
        for (uint i = 0; i < N; i++)
        {
            e = NvmeDrv.Read(c, (ulong)i * bpp, bpp, &b, i * 4096);
            if (e != Err.Ok) Fail("Read", (int)e);
        }

        bool same = true;
        for (ulong i = 0; i < N * 4096UL; i++) if (a.Va[i] != b.Va[i]) { same = false; break; }

        Sys.Print("  peak in flight "); Sys.PrintI(c->Peak);
        Sys.Print(", interrupts slept for "); Sys.PrintI((long)c->Wakeups); Sys.Print("\n");

        NvmeDrv.Stop(c);
        Dma.Free(0, &a);
        Dma.Free(0, &b);

        if (!same) Fail("async data differs from sync data", -1);
        if (c->Peak < 2) Fail("queue depth never exceeded 1", -1);
        Sys.Print("nvmeqd PASS\n");
        Sys.Exit(0);
    }
}