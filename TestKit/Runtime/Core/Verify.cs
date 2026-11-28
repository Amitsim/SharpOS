using SharpKernel.Abi;
namespace SharpOS.TestKit;

internal static unsafe class Verify
{
    public static void Pass() { TestContext* c = TestHost.Current; if (c != null) c->Checks++; }

    private static void Open(string what, string file, int line)
    {
        TestContext* c = TestHost.Current;
        if (c == null)
        {
            Out.Str("# TestKit: assertion outside the test thread: "); Out.Str(what); Out.Chr('\n');
            TestPlatform.Panic("TestKit assertion outside test context");
            return;
        }
        c->Failures++; c->Checks++;
        Out.Str("        # "); PrintFileName(file); Out.Chr(':'); Out.Dec(line); Out.Str(": "); Out.Str(what);
        if (c->InOom != 0) { Out.Str("  [oom-sweep step="); Out.UDec(c->OomStep); Out.Chr(']'); }
        Out.Chr('\n');
    }

    private static void Finish(bool abort) { if (abort) TestHost.Abort(); }

    private static void PrintFileName(string path)
    {
        int cut = 0;
        for (int i = 0; i < path.Length; i++) if (path[i] == '\\' || path[i] == '/') cut = i + 1;
        for (int i = cut; i < path.Length; i++) Out.Chr(path[i]);
    }

    private static void Label(string label, string expr)
    {
        Out.Str("        #   "); Out.Str(label); Out.Str(": ");
        if (expr.Length != 0) Out.Str(expr);
    }

    private static void Num(string label, ulong v, bool signed, string expr)
    {
        Out.Str("        #   "); Out.Str(label); Out.Str(": ");
        if (signed) Out.Dec((long)v); else Out.UDec(v);
        Out.Str(" ("); Out.Hex(v); Out.Chr(')');
        if (expr.Length != 0) { Out.Str("   ["); Out.Str(expr); Out.Chr(']'); }
        Out.Chr('\n');
    }

    public static void Bool(bool abort, string what, string expr, string file, int line)
    {
        Open(what, file, line);
        Label("expression", expr); Out.Chr('\n');
        Finish(abort);
    }

    public static void Eq(bool abort, ulong expected, ulong actual, bool signed, string ee, string ae, string file, int line)
    {
        if (expected == actual) { Pass(); return; }
        Open("Assert.Equal() failure", file, line);
        Num("expected", expected, signed, ee);
        Num("actual  ", actual, signed, ae);
        Finish(abort);
    }

    public static void Same(bool abort, bool equal, void* e, void* a, uint size, string ee, string ae, string file, int line, bool wantEqual)
    {
        if (equal == wantEqual) { Pass(); return; }
        Open(wantEqual ? "Assert.Equal() failure" : "Assert.NotEqual() failure", file, line);
        Num("expected", Widen(e, size), false, ee);
        Num("actual  ", Widen(a, size), false, ae);
        if (size > 8) { Out.Str("        #   (struct larger than 8 bytes: only the first 8 shown)\n"); }
        Finish(abort);
    }

    public static void Status(bool abort, KernelResult expected, int actual, string ae, string file, int line)
    {
        if ((int)expected == actual) { Pass(); return; }
        Open("Assert.Status() failure", file, line);
        StatusLine("expected", (int)expected, "");
        StatusLine("actual  ", actual, ae);
        Finish(abort);
    }

    private static void StatusLine(string label, int v, string expr)
    {
        Out.Str("        #   "); Out.Str(label); Out.Str(": "); Out.Dec(v);
        Out.Str(" ("); Out.Str(((KernelResult)v).GetDescription()); Out.Chr(')');
        if (expr.Length != 0) { Out.Str("   ["); Out.Str(expr); Out.Chr(']'); }
        Out.Chr('\n');
    }

    public static void Range(bool abort, ulong v, ulong lo, ulong hi, string ae, string file, int line)
    {
        if (v >= lo && v <= hi) { Pass(); return; }
        Open("Assert.InRange() failure", file, line);
        Num("actual", v, false, ae);
        Out.Str("        #   range : "); Out.UDec(lo); Out.Str(" .. "); Out.UDec(hi); Out.Chr('\n');
        Finish(abort);
    }

    public static void Message(bool abort, string what, string msg, string file, int line)
    {
        Open(what, file, line);
        Out.Str("        #   "); Out.Str(msg); Out.Chr('\n');
        Finish(abort);
    }

    public static ulong Widen(void* p, uint size)
    {
        ulong v = 0; byte* b = (byte*)p;
        for (uint i = 0; i < size && i < 8; i++) v |= (ulong)b[i] << (int)(8 * i);
        return v;
    }

    public static bool BytesEqual(void* a, void* b, uint size)
    {
        byte* x = (byte*)a; byte* y = (byte*)b;
        for (uint i = 0; i < size; i++) if (x[i] != y[i]) return false;
        return true;
    }
}
