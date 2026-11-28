namespace SharpOS.TestKit;

/// <summary>Allocation failure injection. Called from KernelHeap.Allocate and the physical allocator under #if KTEST.</summary>
internal static unsafe class OomHooks
{
    private static uint s_armed, s_persistent, s_countdown, s_injected;
    private static ulong s_owner;

    public static uint Injected => s_injected;

    public static void Arm(uint step, bool persistent)
    {
        s_injected = 0; s_countdown = step; s_persistent = persistent ? 1u : 0u;
        s_owner = TestPlatform.ThreadToken();
        s_armed = 1;
    }

    public static void Disarm() { s_armed = 0; }

    public static bool ShouldFail()
    {
        if (s_armed == 0) return false;
        if (!TestPlatform.IsOwner(s_owner)) return false;          // never perturb other threads/CPUs
        if (s_injected == 0)
        {
            if (s_countdown != 0) { s_countdown--; return false; }
        }
        else if (s_persistent == 0) return false;
        s_injected++;
        return true;
    }
}

/// <summary>Test-facing view of the injection state, for [OomSweep] bodies.</summary>
internal static class Oom
{
    public static bool Injected => OomHooks.Injected != 0;
}
