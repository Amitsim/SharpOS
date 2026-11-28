using SharpKernel.Abi;
using Ex = System.Runtime.CompilerServices.CallerArgumentExpressionAttribute;
using Ln = System.Runtime.CompilerServices.CallerLineNumberAttribute;
using Fp = System.Runtime.CompilerServices.CallerFilePathAttribute;

namespace SharpOS.TestKit;

/// <summary>Failing an Assert aborts the test (after running cleanup). Do not call while holding a lock scope (TK005).</summary>
internal static unsafe class Assert
{
    public static void True(bool condition, [Ex("condition")] string expr = "", [Ln] int line = 0, [Fp] string file = "")
    { if (condition) Verify.Pass(); else Verify.Bool(true, "Assert.True() failure", expr, file, line); }

    public static void False(bool condition, [Ex("condition")] string expr = "", [Ln] int line = 0, [Fp] string file = "")
    { if (!condition) Verify.Pass(); else Verify.Bool(true, "Assert.False() failure", expr, file, line); }

    public static void Equal(int expected, int actual, [Ex("expected")] string e = "", [Ex("actual")] string a = "", [Ln] int line = 0, [Fp] string file = "")
        => Verify.Eq(true, (ulong)(long)expected, (ulong)(long)actual, true, e, a, file, line);
    public static void Equal(uint expected, uint actual, [Ex("expected")] string e = "", [Ex("actual")] string a = "", [Ln] int line = 0, [Fp] string file = "")
        => Verify.Eq(true, expected, actual, false, e, a, file, line);
    public static void Equal(long expected, long actual, [Ex("expected")] string e = "", [Ex("actual")] string a = "", [Ln] int line = 0, [Fp] string file = "")
        => Verify.Eq(true, (ulong)expected, (ulong)actual, true, e, a, file, line);
    public static void Equal(ulong expected, ulong actual, [Ex("expected")] string e = "", [Ex("actual")] string a = "", [Ln] int line = 0, [Fp] string file = "")
        => Verify.Eq(true, expected, actual, false, e, a, file, line);

    /// <summary>Bytewise comparison: fine for enums, pointers and padding-free structs. Not for floats.</summary>
    public static void Equal<T>(T expected, T actual, [Ex("expected")] string e = "", [Ex("actual")] string a = "", [Ln] int line = 0, [Fp] string file = "")
        where T : unmanaged
        => Verify.Same(true, Verify.BytesEqual(&expected, &actual, (uint)sizeof(T)), &expected, &actual, (uint)sizeof(T), e, a, file, line, true);

    public static void NotEqual<T>(T expected, T actual, [Ex("expected")] string e = "", [Ex("actual")] string a = "", [Ln] int line = 0, [Fp] string file = "")
        where T : unmanaged
        => Verify.Same(true, Verify.BytesEqual(&expected, &actual, (uint)sizeof(T)), &expected, &actual, (uint)sizeof(T), e, a, file, line, false);

    public static void Status(KernelResult expected, int actual, [Ex("actual")] string a = "", [Ln] int line = 0, [Fp] string file = "")
        => Verify.Status(true, expected, actual, a, file, line);
    public static void Status(KernelResult expected, KernelResult actual, [Ex("actual")] string a = "", [Ln] int line = 0, [Fp] string file = "")
        => Verify.Status(true, expected, (int)actual, a, file, line);

    public static void Null(void* p, [Ex("p")] string expr = "", [Ln] int line = 0, [Fp] string file = "")
    { if (p == null) Verify.Pass(); else Verify.Bool(true, "Assert.Null() failure", expr, file, line); }
    public static void NotNull(void* p, [Ex("p")] string expr = "", [Ln] int line = 0, [Fp] string file = "")
    { if (p != null) Verify.Pass(); else Verify.Bool(true, "Assert.NotNull() failure", expr, file, line); }

    public static void InRange(ulong actual, ulong min, ulong max, [Ex("actual")] string a = "", [Ln] int line = 0, [Fp] string file = "")
        => Verify.Range(true, actual, min, max, a, file, line);

    public static void Fail(string message, [Ln] int line = 0, [Fp] string file = "")
        => Verify.Message(true, "Assert.Fail()", message, file, line);

    public static void Skip(string reason)
    {
        TestContext* c = TestHost.Current;
        if (c == null) { TestPlatform.Panic("Assert.Skip outside test context"); return; }
        c->Skipped = 1;
        Out.Str("        # skipped: "); Out.Str(reason); Out.Chr('\n');
        TestHost.Abort();
    }
}

/// <summary>Records the failure and keeps going.</summary>
internal static unsafe class Expect
{
    public static void True(bool condition, [Ex("condition")] string expr = "", [Ln] int line = 0, [Fp] string file = "")
    { if (condition) Verify.Pass(); else Verify.Bool(false, "Expect.True() failure", expr, file, line); }

    public static void Equal<T>(T expected, T actual, [Ex("expected")] string e = "", [Ex("actual")] string a = "", [Ln] int line = 0, [Fp] string file = "")
        where T : unmanaged
        => Verify.Same(false, Verify.BytesEqual(&expected, &actual, (uint)sizeof(T)), &expected, &actual, (uint)sizeof(T), e, a, file, line, true);

    public static void Status(KernelResult expected, int actual, [Ex("actual")] string a = "", [Ln] int line = 0, [Fp] string file = "")
        => Verify.Status(false, expected, actual, a, file, line);

    public static void NotNull(void* p, [Ex("p")] string expr = "", [Ln] int line = 0, [Fp] string file = "")
    { if (p != null) Verify.Pass(); else Verify.Bool(false, "Expect.NotNull() failure", expr, file, line); }
}
