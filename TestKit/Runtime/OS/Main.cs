using SharpOS;
#if !TESTKIT_NO_MAIN
namespace SharpOS.TestKit;

internal static unsafe class TestKitProgram
{
    private static void Main()
    {
        Syscall.InitializeArguments();
        if (!TestPlatform.Init()) Syscall.Exit(3);
        TestRegistry* reg = TestKitEntry.Build();
        if (reg == null) Syscall.Exit(3);

        if (Syscall.Argc >= 3 && Ascii.Equals(Syscall.Argv[1], "--case"))
            Syscall.Exit(TestRunner.RunChild(reg, Ascii.ParseUInt32(Syscall.Argv[2])));

        int rc = TestRunner.RunAll(reg, ParseFilter());
        Syscall.Exit(rc == 0 ? 0UL : 1UL);
    }

    private static TestFilter ParseFilter()
    {
        TestFilter f = default;
        for (int i = 1; i + 1 < Syscall.Argc; i++)
        {
            if (!Ascii.Equals(Syscall.Argv[i], "--filter")) continue;
            byte* v = Syscall.Argv[i + 1];
            int n = 0; while (v[n] != 0) n++;
            char* t = (char*)TestPlatform.Alloc((ulong)(n + 1) * sizeof(char));
            for (int k = 0; k < n; k++) t[k] = (char)v[k];
            f.Text = t; f.Length = n;
        }
        return f;
    }
}
#endif
