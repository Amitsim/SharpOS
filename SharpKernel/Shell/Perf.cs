// Perf.cs - 'perf' shell command: CPU, memory, framebuffer and console micro-benchmarks.

static unsafe class Perf
{
    public static ulong Report;

    const string AsmRing = "0010000000010000";
    const string AsmStub = "0000000000010000";
    const uint DbIter = 1000;

    const string ProgDoorbell =
        "0F31 48C1E220 4809D0 4889C3 " +
        "48BF " + AsmRing + " 49BA " + AsmStub + " " +
        "41BCE8030000 " +
        "FF4704 8B470C 894708 B801010000 41FFD2 41FFCC 75EA " +
        "0F31 48C1E220 4809D0 4829D8 4889C2 " +
        "B803000000 0F05 31C0 0F05 EBFE";

    const ulong BufPages = 256;
    static byte* A, B;
    static Mutex* M;

    static ulong Khz() => Apic.TscKhz != 0 ? Apic.TscKhz : 2000000UL;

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

    static ulong BTsc()
    {
        ulong s = Cpu.Rdtsc();
        for (int i = 0; i < 10000; i++) Cpu.Rdtsc();
        return Cpu.Rdtsc() - s;
    }

    static ulong BYield()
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

    static ulong BSmall()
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

        if (Report == 0) { Efi.Print("  doorbell: no report\n"); return; }
        PerOp("doorbell + wait (nop)", Report, DbIter);
        Efi.Print("  per doorbell: "); Dec((Sched.Switches - sw0) / DbIter); Efi.Print(" switches, ");
        Dec((Cpu.ReschedIpis - ip0) / DbIter); Efi.Print(" resched IPIs\n");
    }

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

    public static bool Handle(char* cmd, int n)
    {
        int a = Stress.Arg(cmd, n, "perf");
        if (a < 0) return false;
        char* c = cmd + a;
        int m = n - a;

        if (m == 0) { CpuSet(); return true; }

        int b = Stress.Arg(c, m, "fb");
        if (b >= 0) { Fb(); return true; }
        b = Stress.Arg(c, m, "con");
        if (b >= 0) { Con(); return true; }
        b = Stress.Arg(c, m, "all");
        if (b >= 0) { CpuSet(); Fb(); Con(); return true; }

        Efi.Print("  usage: perf [fb | con | all]\n");
        return true;
    }
}