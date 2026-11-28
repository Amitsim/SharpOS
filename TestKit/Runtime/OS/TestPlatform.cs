using SharpOS;
using SharpKernel.Abi;

namespace SharpOS.TestKit;

internal static unsafe class TestPlatform
{
    private const ulong HeapVa = MemoryLayout.MapRangeStart + (1UL << 34);
    private const uint HeapPages = 64;

    private struct LineBuffer { public fixed byte Data[256]; public int Length; }
    private static LineBuffer s_line;
    private static ulong s_cursor, s_end;

    public static bool SupportsOom => false;

    public static bool Init()
    {
        int h = Syscall.CreateMemory(HeapPages);
        if (h < 0 || Syscall.MapMemory(h, HeapVa, writable: true) < 0) return false;
        s_cursor = HeapVa; s_end = HeapVa + HeapPages * 4096UL;
        return true;
    }

    public static void* Alloc(ulong size)
    {
        size = (size + 15) & ~15UL;
        if (s_cursor + size > s_end) return null;
        void* p = (void*)s_cursor; s_cursor += size; return p;
    }
    public static void Free(void* p) { }
    public static ulong HeapUsed() => 0;
    public static ulong FreeFrames() => 0;
    public static uint CpuCount() => 1;
    public static bool HasDevice(uint classCode) => false;
    public static ulong ThreadToken() => 1;
    public static bool IsOwner(ulong token) => token == 1;
    public static void SignalDone(TestContext* c) { c->Done = 1; }
    public static void ExitContext(int code) => Syscall.Exit((ulong)code);
    public static void Panic(string message) { Out.Str(message); Out.Chr('\n'); Flush(); Syscall.Exit(3); }

    public static void PutChar(char c)
    {
        fixed (byte* d = s_line.Data)
        {
            d[s_line.Length++] = (byte)c;
            if (c == '\n' || s_line.Length == 256) { Syscall.Write(d, s_line.Length); s_line.Length = 0; }
        }
    }
    public static void Flush()
    {
        fixed (byte* d = s_line.Data) { if (s_line.Length != 0) { Syscall.Write(d, s_line.Length); s_line.Length = 0; } }
    }

    public static bool RunInContext(TestContext* c, uint timeoutMs)
    {
        byte* self = Syscall.Argv[0];
        int selfLength = 0;
        while (self[selfLength] != 0) selfLength++;
        if (selfLength > 28) { c->Failures++; Out.Str("        # executable name too long\n"); return true; }

        byte* args = stackalloc byte[64];
        int n = 0;
        for (int i = 0; i <= selfLength; i++) args[n++] = self[i];
        n += Ascii.Copy("--case", args + n, 8); args[n++] = 0;
        byte* digits = stackalloc byte[12];
        byte* d = Ascii.FormatInt64(c->Index, digits, 12);
        for (; *d != 0; d++) args[n++] = *d;
        args[n++] = 0;

        byte* raw = stackalloc byte[8];
        var handles = (SpawnHandleEntry*)raw;
        handles[0].Slot = 0;
        handles[0].RightsMask = (uint)(HandleRights.Read | HandleRights.Lookup);

        int exe = Syscall.OpenAt(0, self, selfLength);
        if (exe < 0) { c->Failures++; Out.Str("        # cannot reopen test executable\n"); return true; }
        int pid = Syscall.SpawnProcess(exe, args, n, handles, 1);
        Syscall.Close(exe);
        if (pid < 0) { c->Failures++; Out.Str("        # spawn failed\n"); return true; }

        HandleInfoRecord info = default;
        uint waited = 0;
        bool timedOut = false;
        while (true)
        {
            Syscall.HandleInfo(pid, &info);
            if (info.Data0 != (uint)ProcessExitKind.Running) break;
            if (waited >= timeoutMs)
            {
                Syscall.KillProcess(pid); Syscall.WaitForProcess(pid); Syscall.HandleInfo(pid, &info);
                timedOut = true; break;
            }
            Syscall.Sleep(5); waited += 5;
        }
        Syscall.Close(pid);

        bool expectKill = (c->Case->Flags & CaseFlags.ExpectKill) != 0;
        bool killed = info.Data0 == (uint)ProcessExitKind.Killed;
        if (killed && !timedOut)
        {
            if (!expectKill) { c->Failures++; Out.Str("        # test process was killed (fault)\n"); }
        }
        else if (!timedOut)
        {
            if (expectKill) { c->Failures++; Out.Str("        # expected the test process to be killed\n"); }
            else if (info.Data1 == 2) c->Skipped = 1;
            else if (info.Data1 != 0) c->Failures++;
        }
        return !timedOut;
    }
}
