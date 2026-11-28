namespace SharpOS.TestKit;

internal static unsafe class TestRunner
{
    private const uint DefaultTimeoutMs = 30000, SweepTimeoutMs = 120000, MaxOomSteps = 4096;

    public static int RunAll(TestRegistry* reg, TestFilter filter)
    {
        uint suites = 0;
        for (uint si = 0; si < reg->SuiteCount; si++)
            if (CountSelected(reg, si, filter) != 0) suites++;

        Out.Str("KTAP version 1\n1.."); Out.UDec(suites); Out.Chr('\n');

        uint number = 0, pass = 0, fail = 0, skip = 0;
        for (uint si = 0; si < reg->SuiteCount; si++)
        {
            uint selected = CountSelected(reg, si, filter);
            if (selected == 0) continue;

            SuiteInfo* s = reg->Suites + si;
            Out.Str("    KTAP version 1\n    # Subtest: "); Out.Str(s->Str(0));
            Out.Str("\n    1.."); Out.UDec(selected); Out.Chr('\n');

            uint caseNo = 0, suiteFail = 0;
            for (uint ci = s->FirstCase; ci < s->FirstCase + s->CaseCount; ci++)
            {
                CaseInfo* k = reg->Cases + ci;
                if (!filter.Matches(s->Str(0), s->Str(k->NameId), ci)) continue;
                caseNo++;
                int r = RunCase(s, k, ci, caseNo);
                if (r == 0) pass++; else if (r == 2) skip++; else { fail++; suiteFail++; }
            }

            number++;
            Out.Str(suiteFail == 0 ? "ok " : "not ok "); Out.UDec(number); Out.Chr(' '); Out.Str(s->Str(0)); Out.Chr('\n');
        }

        Out.Str("# Totals: pass:"); Out.UDec(pass);
        Out.Str(" fail:"); Out.UDec(fail);
        Out.Str(" skip:"); Out.UDec(skip); Out.Chr('\n');
        TestPlatform.Flush();
        return fail == 0 ? 0 : 1;
    }

    private static uint CountSelected(TestRegistry* reg, uint si, TestFilter filter)
    {
        SuiteInfo* s = reg->Suites + si;
        uint n = 0;
        for (uint ci = s->FirstCase; ci < s->FirstCase + s->CaseCount; ci++)
            if (filter.Matches(s->Str(0), s->Str(reg->Cases[ci].NameId), ci)) n++;
        return n;
    }

    private static string? SkipReason(SuiteInfo* s, CaseInfo* k)
    {
        if (k->SkipId != 0) return s->Str(k->SkipId);
        if (k->MinCpus > TestPlatform.CpuCount()) return "needs more CPUs";
        if (k->RequiredClass != 0 && !TestPlatform.HasDevice(k->RequiredClass)) return "required device not present";
        if ((k->Flags & CaseFlags.OomSweep) != 0 && !TestPlatform.SupportsOom) return "oom injection not supported on this target";
        return null;
    }

    private static void Result(uint number, bool ok, string name, string? skip)
    {
        Out.Str(ok ? "    ok " : "    not ok "); Out.UDec(number); Out.Chr(' '); Out.Str(name);
        if (skip != null) { Out.Str(" # SKIP "); Out.Str(skip); }
        Out.Chr('\n');
    }

    private static int RunCase(SuiteInfo* s, CaseInfo* k, uint index, uint number)
    {
        string name = s->Str(k->NameId);
        string? skip = SkipReason(s, k);
        if (skip != null) { Result(number, true, name, skip); return 2; }

        TestContext* c = TestContext.Create(s, k, index);
        if (c == null)
        {
            Out.Str("        # out of memory creating the test context\n");
            Result(number, false, name, null);
            return 1;
        }

        uint timeout = k->TimeoutMs != 0 ? k->TimeoutMs
                     : ((k->Flags & CaseFlags.OomSweep) != 0 ? SweepTimeoutMs : DefaultTimeoutMs);

        bool finished = TestPlatform.RunInContext(c, timeout);
        if (!finished)
        {
            c->Failures++;
            Out.Str("        # TIMEOUT after "); Out.UDec(timeout); Out.Str(" ms (test killed, its resources leak)\n");
        }

        int rc;
        if (c->Skipped != 0) { Result(number, true, name, "skipped at runtime"); rc = 2; }
        else { bool ok = c->Failures == 0; Result(number, ok, name, null); rc = ok ? 0 : 1; }

        if (finished) TestContext.Destroy(c);
        return rc;
    }

    public static ulong RunChild(TestRegistry* reg, uint index)
    {
        if (index >= reg->CaseCount) return 3;
        CaseInfo* k = reg->Cases + index;
        TestContext* c = TestContext.Create(reg->Suites + k->Suite, k, index);
        if (c == null) return 3;
        Execute(c);
        return c->Skipped != 0 ? 2UL : (c->Failures != 0 ? 1UL : 0UL);
    }

    public static void Execute(TestContext* c)
    {
        CaseInfo* k = c->Case;
        bool sweep = (k->Flags & CaseFlags.OomSweep) != 0;
        bool leak = (k->Flags & CaseFlags.NoLeakCheck) == 0;

        TestHost.Begin(c);
        c->HeapBefore = TestPlatform.HeapUsed();
        c->FramesBefore = TestPlatform.FreeFrames();

        if (!sweep)
        {
            RunBody(c, false, 0);
            if (leak) CheckLeak(c);
        }
        else
        {
            bool converged = false;
            for (uint step = 0; step < MaxOomSteps; step++)
            {
                c->InOom = 1; c->OomStep = step;
                RunBody(c, true, step);
                if (leak) CheckLeak(c);
                if (c->Injected == 0) { converged = true; break; }
            }
            c->InOom = 0;
            if (!converged) { c->Failures++; Out.Str("        # oom-sweep did not converge\n"); }
        }

        TestHost.End();
        TestPlatform.SignalDone(c);
    }

    private static void RunBody(TestContext* c, bool oom, uint step)
    {
        SuiteInfo* s = c->Suite;
        CaseInfo* k = c->Case;

        c->Cleaned = 0; c->DeferCount = 0; c->Constructed = 0; c->Injected = 0;
        if (c->Fixture != null)
        {
            byte* f = (byte*)c->Fixture;
            for (ulong i = 0; i < s->FixtureSize; i++) f[i] = 0;
        }

        if (s->Construct != null) s->Construct(c->Fixture);
        c->Constructed = 1;

        if (oom) OomHooks.Arm(step, (k->Flags & CaseFlags.OomPersistent) != 0);
        k->Run(c->Fixture);
        if (oom) { c->Injected = OomHooks.Injected; OomHooks.Disarm(); }

        Cleanup(c);
    }

    public static void Cleanup(TestContext* c)
    {
        if (c->Cleaned != 0) return;
        c->Cleaned = 1;
        OomHooks.Disarm();

        while (c->DeferCount != 0)
        {
            DeferEntry* d = c->Defers + --c->DeferCount;
            d->Fn(d->Arg);
        }
        if (c->Constructed != 0 && c->Suite->Dispose != null) c->Suite->Dispose(c->Fixture);
        c->Constructed = 0;
    }

    private static void CheckLeak(TestContext* c)
    {
        ulong heap = TestPlatform.HeapUsed(), frames = TestPlatform.FreeFrames();
        if (heap == c->HeapBefore && frames == c->FramesBefore) return;

        c->Failures++;
        Out.Str("        # leak:");
        if (c->InOom != 0) { Out.Str(" [oom-sweep step="); Out.UDec(c->OomStep); Out.Chr(']'); }
        Out.Str(" heap "); Out.Dec((long)(heap - c->HeapBefore)); Out.Str(" bytes, frames ");
        Out.Dec((long)(c->FramesBefore - frames)); Out.Chr('\n');
    }
}
