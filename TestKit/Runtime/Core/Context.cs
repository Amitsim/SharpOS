namespace SharpOS.TestKit;

internal unsafe struct DeferEntry { public delegate*<void*, void> Fn; public void* Arg; }

internal unsafe struct TestContext
{
    public const uint MaxDefers = 16;

    public SuiteInfo* Suite;
    public CaseInfo* Case;
    public void* Fixture;
    public DeferEntry* Defers;
    public uint Index, Failures, Checks, Done, Aborted, Skipped, Cleaned, Constructed;
    public uint DeferCount, InOom, OomStep, Injected;
    public ulong HeapBefore, FramesBefore;

    public static TestContext* Create(SuiteInfo* s, CaseInfo* k, uint index)
    {
        var c = (TestContext*)TestPlatform.Alloc((ulong)sizeof(TestContext));
        if (c == null) return null;
        c->Defers = (DeferEntry*)TestPlatform.Alloc((ulong)sizeof(DeferEntry) * MaxDefers);
        c->Fixture = s->FixtureSize != 0 ? TestPlatform.Alloc(s->FixtureSize) : null;
        if (c->Defers == null || (s->FixtureSize != 0 && c->Fixture == null)) { Destroy(c); return null; }
        c->Suite = s; c->Case = k; c->Index = index;
        return c;
    }

    public static void Destroy(TestContext* c)
    {
        TestPlatform.Free(c->Fixture);
        TestPlatform.Free(c->Defers);
        TestPlatform.Free(c);
    }
}

/// <summary>Tracks which test is running and which thread owns it.</summary>
internal static unsafe class TestHost
{
    private static TestContext* s_current;
    private static ulong s_owner;

    /// <summary>The running test, or null when called from a thread the test didn't run on.</summary>
    public static TestContext* Current =>
        s_current != null && TestPlatform.IsOwner(s_owner) ? s_current : null;

    public static void Begin(TestContext* c) { s_current = c; s_owner = TestPlatform.ThreadToken(); }
    public static void End() { s_current = null; s_owner = 0; }

    /// <summary>Cleans up on the test thread, signals the runner and terminates the context. Never returns.</summary>
    public static void Abort()
    {
        TestContext* c = s_current;
        c->Aborted = 1;
        TestRunner.Cleanup(c);
        int code = c->Skipped != 0 ? 2 : 1;       // read before SignalDone: the runner may free c right after
        End();
        TestPlatform.SignalDone(c);
        TestPlatform.ExitContext(code);
    }
}

/// <summary>Cleanup registration for the running test. Runs LIFO on pass, failure and abort.</summary>
internal static unsafe class Scope
{
    public static void Defer(delegate*<void*, void> fn, void* arg)
    {
        TestContext* c = TestHost.Current;
        if (c == null || c->DeferCount >= TestContext.MaxDefers)
        {
            Assert.Fail("Scope.Defer: no active test or too many deferred actions");
            return;
        }
        DeferEntry* d = c->Defers + c->DeferCount++;
        d->Fn = fn; d->Arg = arg;
    }

    public static T* Allocate<T>() where T : unmanaged => (T*)Allocate((ulong)sizeof(T));

    /// <summary>Zeroed allocation that is freed automatically at the end of the test.</summary>
    public static void* Allocate(ulong size)
    {
        void* p = TestPlatform.Alloc(size);
        if (p != null) Defer(&FreeThunk, p);
        return p;
    }

    private static void FreeThunk(void* p) => TestPlatform.Free(p);
}
