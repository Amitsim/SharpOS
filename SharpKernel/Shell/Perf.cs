// Perf.cs - 'perf' shell command: micro-benchmarks for the numbers that decide how fast the kernel feels.
//
//   perf            cpu-side set: rdtsc, int 0x30 round trip, mutex, heap, small/large memcpy, memset, page zero,
//                   and the ring doorbell round trip (runs a tiny ring-3 process)
//   perf fb         full-screen blit vs RAM->RAM copy (scribbles on the screen, then clears it)
//   perf con        console output speed: 200 lines of ~90 chars (forces scrolling), then clears
//   perf nvme       raw NVMe reads at 4 / 16 / 64 KiB, one command at a time (needs 'nvme' first)
//   perf file <p>   read a file through the Files/Fat path twice, cold then warm (needs 'mount <part#>')
//   perf run <cmd>  load + run an ELF, report load time and total time (same syntax as 'run', no @:input)
//   perf all        everything except file and run
//
// Hooks needed elsewhere (see the reply):
//   - Stress.Spawn must be public
//   - Shell.Execute: else if (Perf.Handle(cmd, n)) { }
//   - Cpu.Syscall, branch "f->Rax == 3": add  Perf.Report = f->Rdx;
//
// Method: every number is the best of 5 runs (the shell thread can be preempted, the minimum is the clean one).
// rdtsc is not serialising, so only trust results of a few thousand cycles or more; the loops are sized for that.
// Run it from the kernel shell with init exited, so nothing else is competing.

static unsafe class Perf
{
    public static ulong Report;                    // written by the doorbell test program through syscall 3

    const string AsmRing = "0010000000010000";     // RingVa, little-endian imm64
    const string AsmStub = "0000000000010000";     // StubVa
    const uint DbIter = 1000;                      // must match the imm32 below (0x3E8)

    // r12 = 1000 ; L: SqTail++ ; CqHead = CqTail ; doorbell + wait ; dec r12 ; jnz L ; report TSC delta (syscall 3) ; exit
    const string ProgDoorbell =
        "0F31 48C1E220 4809D0 4889C3 " +
        "48BF " + AsmRing + " 49BA " + AsmStub + " " +
        "41BCE8030000 " +
        "FF4704 8B470C 894708 B801010000 41FFD2 41FFCC 75EA " +
        "0F31 48C1E220 4809D0 4829D8 4889C2 " +
        "B803000000 0F05 31C0 0F05 EBFE";

    const ulong BufPages = 256;                    // 1 MiB scratch buffers
    static byte* A, B;
    static Mutex* M;

    // ------------------------------------------------------------ output helpers

    static ulong Khz() => Apic.TscKhz != 0 ? Apic.TscKhz : 2000000UL;      // TSC cycles per ms

    static void Dec(ulong v) { Efi.PrintDec((uint)v); }

    static void Pad(string s, int w)
    {
        Efi.Print(s);
        for (int i = s.Length; i < w; i++) Efi.Print(" ");
    }

    static void PerOp(string name, ulong cycles, ulong ops)
    {
        ulong c = cycles / ops;
        Efi.Print("  "); Pad(name, 30);
        Dec(c); Efi.Print(" cycles  "); Dec(c * 1000000UL / Khz()); Efi.Print(" ns\n");
    }

    static void Rate(string name, ulong bytes, ulong cycles)
    {
        Efi.Print("  "); Pad(name, 30);
        Dec(bytes * Khz() / cycles / 1000); Efi.Print(" MB/s\n");
    }

    static ulong Best(delegate*<ulong> f)
    {
        ulong best = ~0UL;
        for (int i = 0; i < 5; i++) { ulong c = f(); if (c < best) best = c; }
        return best;
    }

    // ------------------------------------------------------------ cpu-side benchmarks

    static ulong BTsc()
    {
        ulong s = Cpu.Rdtsc();
        for (int i = 0; i < 10000; i++) Cpu.Rdtsc();
        return Cpu.Rdtsc() - s;
    }

    static ulong BYield()                          // int 0x30 -> ISR entry (FXSAVE) -> Schedule -> back
    {
        ulong s = Cpu.Rdtsc();
        for (int i = 0; i < 1000; i++) Sched.Yield();
        return Cpu.Rdtsc() - s;
    }

    static ulong BMutex()
    {
        ulong s = Cpu.Rdtsc();
        for (int i = 0; i < 100000; i++) { Mutex.Acquire(M); Mutex.Release(M); }
        return Cpu.Rdtsc() - s;
    }

    static ulong BHeap()
    {
        ulong s = Cpu.Rdtsc();
        for (int i = 0; i < 10000; i++) { void* p = Heap.Alloc(4096); Heap.Free(p); }
        return Cpu.Rdtsc() - s;
    }

    static ulong BSmall()                          // one channel message
    {
        ulong s = Cpu.Rdtsc();
        for (int i = 0; i < 100000; i++) Heap.Copy(B, A, 112);
        return Cpu.Rdtsc() - s;
    }

    static ulong BCopy()
    {
        ulong s = Cpu.Rdtsc();
        for (int i = 0; i < 8; i++) Heap.Copy(B, A, 1 << 20);
        return Cpu.Rdtsc() - s;
    }

    static ulong BFill()
    {
        ulong s = Cpu.Rdtsc();
        for (int i = 0; i < 8; i++) Heap.Fill(B, 0x5A, 1 << 20);
        return Cpu.Rdtsc() - s;
    }

    static ulong BZero()
    {
        ulong s = Cpu.Rdtsc();
        for (int i = 0; i < 8; i++) Pmm.Zero((ulong)B, BufPages);
        return Cpu.Rdtsc() - s;
    }

    static void CpuSet()
    {
        A = (byte*)Pmm.AllocPages(BufPages);
        B = (byte*)Pmm.AllocPages(BufPages);
        M = (Mutex*)Heap.AllocZero((ulong)sizeof(Mutex));
        if (A == null || B == null || M == null) Efi.Print("  out of memory\n");
        else
        {
            Efi.Print("  TSC "); Dec(Khz() / 1000); Efi.Print(" MHz, cpus "); Dec(Cpu.Count); Efi.Print("\n");
            Heap.Fill(A, 1, BufPages * 4096);

            PerOp("rdtsc call", Best(&BTsc), 10000);
            PerOp("yield (int 0x30 round trip)", Best(&BYield), 1000);
            PerOp("mutex acquire+release", Best(&BMutex), 100000);
            PerOp("heap alloc+free 4 KiB", Best(&BHeap), 10000);
            PerOp("Heap.Copy 112 bytes", Best(&BSmall), 100000);
            Rate("Heap.Copy 1 MiB", 8UL << 20, Best(&BCopy));
            Rate("Heap.Fill 1 MiB", 8UL << 20, Best(&BFill));
            Rate("Pmm.Zero 1 MiB", 8UL << 20, Best(&BZero));
            Doorbell();
        }
        if (A != null) Pmm.Free((ulong)A, BufPages);
        if (B != null) Pmm.Free((ulong)B, BufPages);
        if (M != null) Heap.Free(M);
        A = null; B = null; M = null;
    }

    // ------------------------------------------------------------ doorbell round trip (ring 3)

    static void Doorbell()
    {
        Report = 0;
        ulong ip0 = Cpu.ReschedIpis, sw0 = Sched.Switches, db0 = Rings.Doorbells;
        ulong id = Stress.Spawn(ProgDoorbell);
        if (id == 0) { Efi.Print("  doorbell: could not start the test process\n"); return; }

        for (int w = 0; w < 500 && Report == 0; w++) Sched.Sleep(10);
        Rings.KillId(id);
        Sched.Sleep(50);
        Sched.Reap();

        if (Report == 0) { Efi.Print("  doorbell: no report (did Cpu.Syscall get the Perf.Report line?)\n"); return; }
        PerOp("doorbell + wait (nop)", Report, DbIter);
        Efi.Print("  per doorbell: "); Dec((Sched.Switches - sw0) / DbIter); Efi.Print(" switches, ");
        Dec((Cpu.ReschedIpis - ip0) / DbIter); Efi.Print(" resched IPIs (rounded down; ");
        Dec(Rings.Doorbells - db0); Efi.Print(" doorbells)\n");
    }

    // ------------------------------------------------------------ framebuffer

    static void Fb()
    {
        ulong w = Gfx.ScreenWidth(), h = Gfx.ScreenHeight();
        ulong bytes = w * h * 4, pages = (bytes + 4095) / 4096;
        uint* src = (uint*)Pmm.AllocPages(pages);
        byte* dst = (byte*)Pmm.AllocPages(pages);
        if (src == null || dst == null) Efi.Print("  out of memory\n");
        else
        {
            for (ulong i = 0; i < w * h; i++) src[i] = (uint)(i * 2654435761UL);

            ulong bRam = ~0UL, bFb = ~0UL;
            for (int r = 0; r < 5; r++)
            {
                ulong s = Cpu.Rdtsc();
                Heap.Copy(dst, src, bytes);
                ulong c = Cpu.Rdtsc() - s;
                if (c < bRam) bRam = c;

                s = Cpu.Rdtsc();
                Gfx.Blit(0, 0, (int)w, (int)h, src, (uint)w);
                c = Cpu.Rdtsc() - s;
                if (c < bFb) bFb = c;
            }
            Efi.Clear();
            Efi.Print("  screen "); Dec(w); Efi.Print("x"); Dec(h); Efi.Print("\n");
            Rate("copy RAM -> RAM", bytes, bRam);
            Rate("blit RAM -> framebuffer", bytes, bFb);
            Efi.Print("  full-screen present: "); Dec(bFb / Khz()); Efi.Print(" ms (60 fps needs 16)\n");
        }
        if (src != null) Pmm.Free((ulong)src, pages);
        if (dst != null) Pmm.Free((ulong)dst, pages);
    }

    static void Con()
    {
        Efi.Clear();
        ulong s = Cpu.Rdtsc();
        for (int i = 0; i < 200; i++)
            Efi.Print("0123456789 ABCDEFGHIJKLMNOPQRSTUVWXYZ abcdefghijklmnopqrstuvwxyz 0123456789 ABCDEFGHIJKLMNOP\n");
        ulong c = Cpu.Rdtsc() - s;
        Efi.Clear();
        PerOp("console line (~90 chars)", c, 200);
    }

    // ------------------------------------------------------------ storage

    static void NvmeBench()
    {
        if (!Nvme.Ready) { Efi.Print("  run 'nvme' first\n"); return; }
        byte* buf = (byte*)Heap.Alloc(65536);
        if (buf == null) { Efi.Print("  out of memory\n"); return; }

        ulong off0 = 64UL << 20;                                   // read-only, well past any partition table
        for (uint size = 4096; size <= 65536; size *= 4)
        {
            uint n = (8u << 20) / size;                            // 8 MiB per size
            bool ok = true;
            ulong s = Cpu.Rdtsc();
            for (uint i = 0; i < n; i++)
                if (!Nvme.ReadBytes(off0 + (ulong)i * size, size, buf)) { ok = false; break; }
            ulong c = Cpu.Rdtsc() - s;

            Efi.Print("  "); Dec(size / 1024); Efi.Print(" KiB reads: ");
            if (!ok) { Efi.Print("failed ("); Efi.Print(Nvme.ErrText()); Efi.Print(")\n"); break; }
            Dec(c / n * 1000 / Khz()); Efi.Print(" us each, ");
            Dec((ulong)n * size * Khz() / c / 1000); Efi.Print(" MB/s (one command at a time)\n");
            off0 += 16UL << 20;
        }
        Heap.Free(buf);
    }

    static void FileBench(char* c, int n)
    {
        if (!Fat.Mounted) { Efi.Print("  'mount <part#>' first\n"); return; }
        int len = 0;
        while (len < n && c[len] != ' ') len++;

        byte* buf = (byte*)Heap.Alloc(65536);
        if (buf == null) { Efi.Print("  out of memory\n"); return; }
        for (int pass = 0; pass < 2; pass++)
        {
            Handle h = default;
            int r = Files.OpenPath(c, len, &h);
            if (r != 0) { Efi.Print("  open failed: "); Efi.Print(Rings.ErrName(r)); Efi.Print("\n"); break; }

            ulong total = 0;
            ulong s = Cpu.Rdtsc();
            while (true)
            {
                int got = Files.ReadKernel(&h, buf, 65536);
                if (got <= 0) break;
                total += (ulong)got;
            }
            ulong cyc = Cpu.Rdtsc() - s;
            Efi.Print(pass == 0 ? "  first read:  " : "  second read: ");
            Dec(total); Efi.Print(" bytes, "); Dec(cyc * 1000 / Khz()); Efi.Print(" us, ");
            if (cyc != 0) { Dec(total * Khz() / cyc / 1000); Efi.Print(" MB/s"); }
            Efi.Print("\n");
        }
        Heap.Free(buf);
    }

    static void RunBench(char* c, int n)
    {
        ulong t0 = Cpu.Rdtsc();
        ulong id = Elf.Start(c, n, false);
        ulong t1 = Cpu.Rdtsc();
        if (id == 0) { Efi.Print("  start failed: "); Efi.Print(Elf.ErrText()); Efi.Print("\n"); return; }

        ulong code = 0;
        ulong limit = Cpu.Ticks + 3000;                            // 30 s
        bool done = true;
        while (Procs.TakeExit(id, &code) == 0)
        {
            Sched.Reap();
            if (Cpu.Ticks > limit) { done = false; break; }
            Sched.Yield();
        }
        ulong t2 = Cpu.Rdtsc();
        Input.ClearFocus();

        Efi.Print("  load (disk read + map): "); Dec((t1 - t0) * 1000 / Khz()); Efi.Print(" us\n");
        if (done) { Efi.Print("  start to exit:          "); Dec((t2 - t0) * 1000 / Khz()); Efi.Print(" us\n"); }
        else Efi.Print("  still running after 30 s\n");
    }

    // ------------------------------------------------------------ dispatch

    public static bool Handle(char* cmd, int n)
    {
        int a = NvmeShell.Arg(cmd, n, "perf");
        if (a < 0) return false;
        char* c = cmd + a;
        int m = n - a;

        if (m == 0) { CpuSet(); return true; }

        int b = NvmeShell.Arg(c, m, "fb");
        if (b >= 0) { Fb(); return true; }
        b = NvmeShell.Arg(c, m, "con");
        if (b >= 0) { Con(); return true; }
        b = NvmeShell.Arg(c, m, "nvme");
        if (b >= 0) { NvmeBench(); return true; }
        b = NvmeShell.Arg(c, m, "all");
        if (b >= 0) { CpuSet(); Fb(); Con(); NvmeBench(); return true; }

        b = NvmeShell.Arg(c, m, "file");
        if (b >= 0)
        {
            if (m - b <= 0) Efi.Print("  usage: perf file <path>\n"); else FileBench(c + b, m - b);
            return true;
        }
        b = NvmeShell.Arg(c, m, "run");
        if (b >= 0)
        {
            if (m - b <= 0) Efi.Print("  usage: perf run <path> [args]\n"); else RunBench(c + b, m - b);
            return true;
        }

        Efi.Print("  usage: perf [fb | con | nvme | file <path> | run <path> [args] | all]\n");
        return true;
    }
}