// Single read-only SharedSystemInfo page mapped into every process at KernelMemoryLayout.InfoVa.
// Updated only from timer interrupt context; seqlock ensures tear-free multi-word reads in user mode.

using SharpKernel.Abi;
using SharpKernel.Cpu;
using SharpKernel.Graphics;
using SharpKernel.Memory;
using SharpKernel.Processes;

namespace SharpKernel.Ipc;

public static unsafe class SystemInfoPage
{
    private static SharedSystemInfo* s_kernelView;

    public static PhysicalAddress PhysicalFrame { get; private set; }

    public static bool Initialize()
    {
        PhysicalAddress page = PhysicalMemoryAllocator.AllocatePage();
        if (page.IsZero) return false;
        PhysicalMemoryAllocator.ZeroPages(page, 1);

        SharedSystemInfo* info = page.ToPointer<SharedSystemInfo>();
        info->ScreenWidth = FramebufferConsole.Width;
        info->ScreenHeight = FramebufferConsole.Height;
        info->PixelFormat = FramebufferConsole.PixelFormat;

        PhysicalFrame = page;
        s_kernelView = info;
        Update();
        return true;
    }

    public static void Update()
    {
        SharedSystemInfo* info = s_kernelView;
        if (info == null) return;
        if (Processor.Xchg(&info->WriterLock, 1) != 0) return;

        info->Sequence++;
        Mmio.CompilerBarrier();

        info->Ticks = Processor.Ticks;
        info->TscFrequencyKilohertz = SystemClock.TscFrequencyKilohertz;
        info->LiveProcessCount = Process.LiveCount;
        info->ContextSwitches = Scheduler.Switches;
        info->Doorbells = RingDispatcher.TotalDoorbells;
        info->RingOperations = RingDispatcher.TotalOperations;

        Mmio.CompilerBarrier();
        info->Sequence++;
        info->WriterLock = 0;
    }
}
