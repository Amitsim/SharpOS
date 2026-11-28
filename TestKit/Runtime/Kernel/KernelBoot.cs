using SharpKernel.Cpu;
using SharpKernel.FileSystem;
using SharpKernel.Memory;
using SharpKernel.Processes;

namespace SharpOS.TestKit;

internal static unsafe class KernelBoot
{
    private static TestRegistry* s_registry;

    /// <summary>Runs the selected tests, KTAP to debugcon and the console, then signals QEMU. Returns if not under QEMU.</summary>
    public static void Run()
    {
        if (!TestPlatform.Init()) Scheduler.Panic("testkit: init failed");
        if (s_registry == null) s_registry = TestKitEntry.Build();
        if (s_registry == null) Scheduler.Panic("testkit: registry allocation failed");

        int rc = TestRunner.RunAll(s_registry, LoadFilter());
        TestPlatform.Finish(rc == 0);
    }

    private static TestFilter LoadFilter()
    {
        TestFilter f = default;
        if (!Initrd.TryOpenByName("testkit.filter", out Handle h) || h.Size == 0 || h.Size > 512) return f;

        byte* raw = stackalloc byte[512];
        int n = Initrd.ReadBytes(h.Start, h.Size, 0, raw, h.Size);
        char* text = (char*)KernelHeap.Allocate((ulong)(n + 1) * sizeof(char));
        if (text == null) return f;

        int len = 0;
        for (int i = 0; i < n; i++)
        {
            char ch = (char)raw[i];
            if (ch == '\r' || ch == '\n') break;
            text[len++] = ch;
        }
        f.Text = text; f.Length = len;
        return f;
    }
}
