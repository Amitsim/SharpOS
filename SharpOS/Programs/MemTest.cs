// memtest: user-space heap, VA space and text builder smoke test. Run inside the OS.

using SharpKernel.Abi;

namespace SharpOS.Memtest;

internal static unsafe class Program
{
    private static int s_failures;

    private static void Check(string name, bool ok)
    {
        Syscall.Print(ok ? "  PASS  " : "  FAIL  ");
        Syscall.Print(name);
        Syscall.Print("\n");
        if (!ok) s_failures++;
    }

    private static void Main()
    {
        Syscall.InitializeArguments();

        // ---- malloc / free
        byte* a = (byte*)Heap.Allocate(100);
        byte* b = (byte*)Heap.Allocate(5000);
        Check("malloc returns memory", a != null && b != null);
        for (int i = 0; i < 100; i++) a[i] = (byte)i;
        for (int i = 0; i < 5000; i++) b[i] = (byte)(i * 7);
        bool intact = true;
        for (int i = 0; i < 100; i++) if (a[i] != (byte)i) intact = false;
        Check("allocations do not overlap", intact);

        byte* z = (byte*)Heap.AllocateZeroed(300, 4);
        bool zero = z != null;
        for (int i = 0; zero && i < 1200; i++) if (z[i] != 0) zero = false;
        Check("calloc zeroes", zero);

        b = (byte*)Heap.Reallocate(b, 20000);
        bool kept = b != null;
        for (int i = 0; kept && i < 5000; i++) if (b[i] != (byte)(i * 7)) kept = false;
        Check("realloc keeps contents", kept);

        Check("free ok", Heap.Free(a) && Heap.Free(b) && Heap.Free(z));
        Check("double free rejected", !Heap.Free(a) && Heap.InvalidFreeCount == 1);

        // ---- grow beyond the first region (1 MiB, then churn)
        byte* big = (byte*)Heap.Allocate(1024 * 1024);
        Check("1 MiB allocation grows the heap", big != null);
        if (big != null) { big[0] = 1; big[1024 * 1024 - 1] = 2; Heap.Free(big); }

        void** slots = (void**)Heap.AllocateZeroed(256, 8);
        uint seed = 12345;
        bool churnOk = slots != null;
        for (int round = 0; churnOk && round < 5000; round++)
        {
            seed = seed * 1664525u + 1013904223u;
            uint slot = (seed >> 8) & 255;
            if (slots[slot] != null) { Heap.Free(slots[slot]); slots[slot] = null; }
            else { slots[slot] = Heap.Allocate(1 + ((seed >> 16) & 1023)); churnOk = slots[slot] != null; }
        }
        for (int i = 0; slots != null && i < 256; i++) Heap.Free(slots[i]);
        Check("5000 random alloc/free cycles", churnOk);
        Check("heap fully free afterwards", slots != null && Heap.Free(slots) && Heap.UsedBytes == 0);

        // ---- VA space
        ulong v1 = VaSpace.Reserve(16);
        ulong v2 = VaSpace.Reserve(16);
        Check("VA reservations are distinct", v1 != 0 && v2 != 0 && v2 >= v1 + 17 * 4096);
        Check("VA release", VaSpace.Release(v2, 16) && VaSpace.Release(v1, 16));
        Check("VA double release rejected", !VaSpace.Release(v1, 16));

        int rc1 = VaSpace.CreateAndMap(4, true, out int h1, out ulong m1);
        int rc2 = VaSpace.CreateAndMap(4, true, out int h2, out ulong m2);
        Check("two memory objects map without colliding", rc1 == 0 && rc2 == 0 && m1 != m2);
        if (rc1 == 0) VaSpace.CloseAndRelease(h1, m1, 4, true);
        if (rc2 == 0) VaSpace.CloseAndRelease(h2, m2, 4, true);

        // ---- TextBuffer
        byte* storage = stackalloc byte[64];
        TextBuffer text = new TextBuffer(storage, 64);
        text.Append("heap "); text.AppendUInt(Heap.TotalBytes / 1024);
        text.Append(" KiB, va "); text.AppendHex(VaSpace.ReservedBytes);
        text.Append("\n");
        Syscall.Print(ref text);

        Syscall.Print(s_failures == 0 ? "memtest: ALL CHECKS PASSED\n" : "memtest: FAILURES\n");
        Syscall.Exit(s_failures == 0 ? 0UL : 1UL);
    }
}
