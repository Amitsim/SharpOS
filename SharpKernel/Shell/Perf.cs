using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Console;
using SharpKernel.Processes;
using SharpKernel.Memory;
using SharpKernel.Synchronization;

public static unsafe class Perf
{
    public static ulong Report;

    private const string AsmRing = "0010000000010000";
    private const string AsmStub = "0000000000010000";
    private const uint DoorbellIterations = 1000;
    private const ulong BufferPages = 256;

    private const string ProgDoorbell =
        "0F31 48C1E220 4809D0 4889C3 " +
        "48BF " + AsmRing + " 49BA " + AsmStub + " " +
        "41BCE8030000 " +
        "FF4704 8B470C 894708 B801010000 41FFD2 41FFCC 75EA " +
        "0F31 48C1E220 4809D0 4829D8 4889C2 " +
        "B803000000 0F05 31C0 0F05 EBFE";

    private static byte* s_bufferA;
    private static byte* s_bufferB;
    private static Mutex* s_mutex;

    private static void WritePadded(string text, int width)
    {
        KernelConsole.Write(text);
        for (int i = text.Length; i < width; i++)
        {
            KernelConsole.Write(" ");
        }
    }

    private static void ReportPerOp(string name, ulong cycles, ulong ops)
    {
        ulong khz = SystemClock.TscFrequencyKilohertz;
        ulong cyclesPerOp = cycles / ops;

        KernelConsole.Write("  ");
        WritePadded(name, 30);
        KernelConsole.WriteDecimal((uint)cyclesPerOp);
        KernelConsole.Write(" cycles  ");
        KernelConsole.WriteDecimal((uint)(cyclesPerOp * 1_000_000UL / khz));
        KernelConsole.Write(" ns\n");
    }

    private static void ReportRate(string name, ulong bytes, ulong cycles)
    {
        ulong khz = SystemClock.TscFrequencyKilohertz;
        KernelConsole.Write("  ");
        WritePadded(name, 30);
        KernelConsole.WriteDecimal((uint)(bytes * khz / cycles / 1000));
        KernelConsole.Write(" MB/s\n");
    }

    private static ulong MeasureBest(delegate*<ulong> benchmark)
    {
        ulong best = 0xFFFFFFFFFFFFFFFFUL;
        for (int i = 0; i < 5; i++)
        {
            ulong cycles = benchmark();
            if (cycles < best) best = cycles;
        }
        return best;
    }

    private static ulong BenchRdtsc()
    {
        ulong start = Processor.Rdtsc();
        for (int i = 0; i < 10000; i++) Processor.Rdtsc();
        return Processor.Rdtsc() - start;
    }

    private static ulong BenchYield()
    {
        ulong start = Processor.Rdtsc();
        for (int i = 0; i < 1000; i++) Scheduler.Yield();
        return Processor.Rdtsc() - start;
    }

    private static ulong BenchMutex()
    {
        ulong start = Processor.Rdtsc();
        for (int i = 0; i < 100000; i++)
        {
            using (Mutex.Enter(s_mutex)) { }
        }
        return Processor.Rdtsc() - start;
    }

    private static ulong BenchHeap()
    {
        ulong start = Processor.Rdtsc();
        for (int i = 0; i < 10000; i++)
        {
            void* p = KernelHeap.Allocate(4096);
            KernelHeap.Free(p);
        }
        return Processor.Rdtsc() - start;
    }

    private static ulong BenchSmallCopy()
    {
        ulong start = Processor.Rdtsc();
        for (int i = 0; i < 100000; i++) MemoryOperations.Copy(s_bufferB, s_bufferA, 112);
        return Processor.Rdtsc() - start;
    }

    private static ulong BenchLargeCopy()
    {
        ulong start = Processor.Rdtsc();
        for (int i = 0; i < 8; i++) MemoryOperations.Copy(s_bufferB, s_bufferA, 1UL << 20);
        return Processor.Rdtsc() - start;
    }

    private static ulong BenchFill()
    {
        ulong start = Processor.Rdtsc();
        for (int i = 0; i < 8; i++) MemoryOperations.Fill(s_bufferB, 0x5A, 1UL << 20);
        return Processor.Rdtsc() - start;
    }

    private static ulong BenchZeroPages()
    {
        var addr = new PhysicalAddress((ulong)s_bufferB);
        ulong start = Processor.Rdtsc();
        for (int i = 0; i < 8; i++) PhysicalMemoryAllocator.ZeroPages(addr, BufferPages);
        return Processor.Rdtsc() - start;
    }

    private static void RunCpuBenchmarks()
    {
        PhysicalAddress physA = PhysicalMemoryAllocator.AllocateContiguousPages(BufferPages);
        PhysicalAddress physB = PhysicalMemoryAllocator.AllocateContiguousPages(BufferPages);
        s_bufferA = physA.ToPointer<byte>();
        s_bufferB = physB.ToPointer<byte>();
        s_mutex = KernelHeap.AllocateZeroed<Mutex>();

        if (physA.IsZero || physB.IsZero || s_mutex == null)
        {
            KernelConsole.Write("  out of memory\n");
        }
        else
        {
            KernelConsole.Write("  TSC ");
            KernelConsole.WriteDecimal((uint)(SystemClock.TscFrequencyKilohertz / 1000));
            KernelConsole.Write(" MHz, cpus ");
            KernelConsole.WriteDecimal(Processor.Count);
            KernelConsole.Write("\n");

            MemoryOperations.Fill(s_bufferA, 1, BufferPages * PhysicalMemoryAllocator.PageSize);

            ReportPerOp("rdtsc call", MeasureBest(&BenchRdtsc), 10000);
            ReportPerOp("yield (int 0x30 round trip)", MeasureBest(&BenchYield), 1000);
            ReportPerOp("mutex acquire+release", MeasureBest(&BenchMutex), 100000);
            ReportPerOp("heap alloc+free 4 KiB", MeasureBest(&BenchHeap), 10000);
            ReportPerOp("MemoryOperations.Copy 112 B", MeasureBest(&BenchSmallCopy), 100000);
            ReportRate("MemoryOperations.Copy 1 MiB", 8UL << 20, MeasureBest(&BenchLargeCopy));
            ReportRate("MemoryOperations.Fill 1 MiB", 8UL << 20, MeasureBest(&BenchFill));
            ReportRate("ZeroPages 1 MiB", 8UL << 20, MeasureBest(&BenchZeroPages));
            RunDoorbellBenchmark();
        }

        if (!physA.IsZero) PhysicalMemoryAllocator.Free(physA, BufferPages);
        if (!physB.IsZero) PhysicalMemoryAllocator.Free(physB, BufferPages);
        if (s_mutex != null) KernelHeap.Free(s_mutex);
        s_bufferA = null;
        s_bufferB = null;
        s_mutex = null;
    }

    private static void RunDoorbellBenchmark()
    {
        Report = 0;
        ulong ipi0 = Processor.RescheduleIpis;
        ulong sw0 = Scheduler.Switches;
        ulong processId = Stress.Spawn(ProgDoorbell);

        if (processId == 0)
        {
            KernelConsole.Write("  doorbell: could not start the test process\n");
            return;
        }

        for (int wait = 0; wait < 500 && Report == 0; wait++)
        {
            Scheduler.Sleep(10);
        }

        Stress.KillProcess(processId);
        Scheduler.Sleep(50);
        Scheduler.Reap();

        if (Report == 0)
        {
            KernelConsole.Write("  doorbell: no report\n");
            return;
        }

        ReportPerOp("doorbell + wait (nop)", Report, DoorbellIterations);
        KernelConsole.Write("  per doorbell: ");
        KernelConsole.WriteDecimal((uint)((Scheduler.Switches - sw0) / DoorbellIterations));
        KernelConsole.Write(" switches, ");
        KernelConsole.WriteDecimal((uint)((Processor.RescheduleIpis - ipi0) / DoorbellIterations));
        KernelConsole.Write(" resched IPIs\n");
    }

    private static void RunFramebufferBenchmark()
    {
        ulong w = FramebufferConsole.Width;
        ulong h = FramebufferConsole.Height;
        ulong bytes = w * h * 4;
        ulong pages = (bytes + 4095) / 4096;

        PhysicalAddress srcPhys = PhysicalMemoryAllocator.AllocateContiguousPages(pages);
        PhysicalAddress dstPhys = PhysicalMemoryAllocator.AllocateContiguousPages(pages);

        if (srcPhys.IsZero || dstPhys.IsZero)
        {
            KernelConsole.Write("  out of memory\n");
        }
        else
        {
            uint* src = srcPhys.ToPointer<uint>();
            byte* dst = dstPhys.ToPointer<byte>();
            for (ulong i = 0; i < w * h; i++)
            {
                src[i] = (uint)(i * 2654435761UL);
            }

            ulong bestRam = 0xFFFFFFFFFFFFFFFFUL;
            ulong bestFb = 0xFFFFFFFFFFFFFFFFUL;

            for (int r = 0; r < 5; r++)
            {
                ulong start = Processor.Rdtsc();
                MemoryOperations.Copy(dst, src, bytes);
                ulong elapsed = Processor.Rdtsc() - start;
                if (elapsed < bestRam) bestRam = elapsed;

                start = Processor.Rdtsc();
                FramebufferConsole.Blit(0, 0, (int)w, (int)h, src, (uint)w);
                elapsed = Processor.Rdtsc() - start;
                if (elapsed < bestFb) bestFb = elapsed;
            }

            KernelConsole.Clear();
            KernelConsole.Write("  screen ");
            KernelConsole.WriteDecimal((uint)w);
            KernelConsole.Write("x");
            KernelConsole.WriteDecimal((uint)h);
            KernelConsole.Write("\n");

            ReportRate("copy RAM -> RAM", bytes, bestRam);
            ReportRate("blit RAM -> framebuffer", bytes, bestFb);

            KernelConsole.Write("  full-screen present: ");
            KernelConsole.WriteDecimal((uint)(bestFb / SystemClock.TscFrequencyKilohertz));
            KernelConsole.Write(" ms (60 fps needs 16)\n");
        }

        if (!srcPhys.IsZero) PhysicalMemoryAllocator.Free(srcPhys, pages);
        if (!dstPhys.IsZero) PhysicalMemoryAllocator.Free(dstPhys, pages);
    }

    private static void RunConsoleBenchmark()
    {
        KernelConsole.Clear();
        ulong start = Processor.Rdtsc();
        for (int i = 0; i < 200; i++)
        {
            KernelConsole.Write("0123456789 ABCDEFGHIJKLMNOPQRSTUVWXYZ abcdefghijklmnopqrstuvwxyz 0123456789 ABCDEFGHIJKLMNOP\n");
        }
        ulong cycles = Processor.Rdtsc() - start;
        KernelConsole.Clear();
        ReportPerOp("console line (~90 chars)", cycles, 200);
    }

    public static bool Handle(char* cmd, int n)
    {
        int argOffset = Stress.MatchArg(cmd, n, "perf");
        if (argOffset < 0) return false;

        char* rest = cmd + argOffset;
        int rem = n - argOffset;
        if (rem == 0)
        {
            RunCpuBenchmarks();
            return true;
        }

        if (Stress.MatchArg(rest, rem, "fb") >= 0) { RunFramebufferBenchmark(); return true; }
        if (Stress.MatchArg(rest, rem, "con") >= 0) { RunConsoleBenchmark(); return true; }
        if (Stress.MatchArg(rest, rem, "all") >= 0)
        {
            RunCpuBenchmarks();
            RunFramebufferBenchmark();
            RunConsoleBenchmark();
            return true;
        }

        KernelConsole.Write("  usage: perf [fb | con | all]\n");
        return true;
    }
}