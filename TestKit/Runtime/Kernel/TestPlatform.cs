using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Devices;
using SharpKernel.Memory;
using SharpKernel.Synchronization;

namespace SharpOS.TestKit;

internal static unsafe class TestPlatform
{
    private static char* s_line;
    private static int s_lineLength;

    public static bool SupportsOom => true;

    public static bool Init()
    {
        if (s_line != null) return true;
        s_line = (char*)KernelHeap.Allocate(257 * sizeof(char));
        return s_line != null;
    }

    public static void PutChar(char c)
    {
        Processor.WritePortByte(0xE9, (byte)c); // QEMU's debug console port
        s_line[s_lineLength++] = c;
        if (c == '\n' || s_lineLength == 256) Flush();
    }

    public static void Flush()
    {
        if (s_lineLength == 0) return;
        s_line[s_lineLength] = '\0';
        s_lineLength = 0;
        KernelConsole.WriteRaw(s_line);
    }

    /// <summary>QEMU: -device isa-debug-exit,iobase=0xf4,iosize=0x04. Process exit code is (v &lt;&lt; 1) | 1, so pass = 1, fail = 3.</summary>
    public static void Finish(bool pass)
    {
        Flush();
        Processor.WritePortByte(0xF4, pass ? (byte)0 : (byte)1); // QEMU's isa-debug-exit device to quit the VM
    }

    public static void Panic(string message) => Scheduler.Panic(message);

    public static void* Alloc(ulong size) => KernelHeap.AllocateZeroed(size);
    public static void Free(void* p) => KernelHeap.Free(p);
    public static ulong HeapUsed() => KernelHeap.UsedBytes;
    public static ulong FreeFrames() => PhysicalMemoryAllocator.FreeFrames;
    public static uint CpuCount() => Processor.Count;

    public static bool HasDevice(uint classCode)
    {
        foreach (PciAddress fn in PciBus.EnumerateFunctions())
        {
            if ((fn.ReadConfiguration32(PciConfigurationRegister.ClassRevision) >> 8) == classCode) return true;
        }
        return false;
    }

    public static ulong ThreadToken() => (ulong)Scheduler.Current;
    public static bool IsOwner(ulong token) => token != 0 && (ulong)Scheduler.Current == token;

    public static void SignalDone(TestContext* c) => Processor.Xchg(&c->Done, 1);

    public static void ExitContext(int code)
    {
        Scheduler.Exit();
        while (true) { }
    }

    private static void ThreadMain(ulong arg) => TestRunner.Execute((TestContext*)arg);

    public static bool RunInContext(TestContext* c, uint timeoutMs)
    {
        Thread* t = Scheduler.Create((void*)(delegate*<ulong, void>)&ThreadMain, (ulong)c);
        if (t == null)
        {
            c->Failures++;
            Out.Str("        # could not create the test thread\n");
            return true;
        }

        TscDeadline limit = TscDeadline.AfterMilliseconds(timeoutMs);
        while (true)
        {
            Mmio.CompilerBarrier();
            if (c->Done != 0) { while (Scheduler.Reap()) Scheduler.Sleep(1); return true; }
            if (limit.IsExpired)
            {
                WaitQueue unused = default;
                Scheduler.Kill(&unused, t);
                return false;
            }
            Scheduler.Sleep(1);
        }
    }
}
