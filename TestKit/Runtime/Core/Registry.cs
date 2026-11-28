namespace SharpOS.TestKit;

internal enum CaseFlags : uint { None = 0, OomSweep = 1, OomPersistent = 2, NoLeakCheck = 4, ExpectKill = 8 }

internal unsafe struct SuiteInfo
{
    public ulong FixtureSize;                         // 0 for static containers
    public delegate*<void*, void> Construct;          // null => none
    public delegate*<void*, void> Dispose;            // null => none
    public delegate*<uint, string> Str;               // 0 = suite name, odd = case name, even = skip reason
    public uint FirstCase, CaseCount;
}

internal unsafe struct CaseInfo
{
    public uint Suite;
    public delegate*<void*, void> Run;
    public uint NameId, SkipId;                       // SkipId 0 => not skipped
    public CaseFlags Flags;
    public uint TimeoutMs, MinCpus, RequiredClass;
}

internal unsafe struct TestRegistry
{
    public SuiteInfo* Suites;
    public CaseInfo* Cases;
    public uint SuiteCount, CaseCount, SuiteCapacity, CaseCapacity;

    public static TestRegistry* Create(uint suites, uint cases)
    {
        var r = (TestRegistry*)TestPlatform.Alloc((ulong)sizeof(TestRegistry));
        if (r == null) return null;
        r->Suites = (SuiteInfo*)TestPlatform.Alloc((ulong)sizeof(SuiteInfo) * (suites == 0 ? 1u : suites));
        r->Cases = (CaseInfo*)TestPlatform.Alloc((ulong)sizeof(CaseInfo) * (cases == 0 ? 1u : cases));
        if (r->Suites == null || r->Cases == null) return null;
        r->SuiteCapacity = suites;
        r->CaseCapacity = cases;
        return r;
    }

    public uint AddSuite(ulong fixtureSize, delegate*<void*, void> construct, delegate*<void*, void> dispose, delegate*<uint, string> str)
    {
        SuiteInfo* s = Suites + SuiteCount;
        s->FixtureSize = fixtureSize; s->Construct = construct; s->Dispose = dispose; s->Str = str;
        s->FirstCase = CaseCount; s->CaseCount = 0;
        return SuiteCount++;
    }

    public void AddCase(uint suite, delegate*<void*, void> run, uint nameId, uint skipId, CaseFlags flags,
                        uint timeoutMs, uint minCpus, uint requiredClass)
    {
        CaseInfo* k = Cases + CaseCount++;
        k->Suite = suite; k->Run = run; k->NameId = nameId; k->SkipId = skipId; k->Flags = flags;
        k->TimeoutMs = timeoutMs; k->MinCpus = minCpus; k->RequiredClass = requiredClass;
        Suites[suite].CaseCount++;
    }
}
