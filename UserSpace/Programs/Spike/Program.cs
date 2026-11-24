using System;

namespace UserSpace.Spike;

// Phase 0: which C# does bflat --stdlib:zero accept, and does the 64-slot handle table work?
// If a feature does not COMPILE, comment out its block and the matching Check, and note it: the driver kit
// must then avoid that feature. Runtime results are printed as "ok" / "FAIL".

interface IOp { static abstract int Apply(int a); }
struct Doubler : IOp { public static int Apply(int a) => a * 2; }

enum Mode : uint { A = 1, B = 2, C = 4 }

readonly struct Wrapped
{
    readonly uint v;
    public Wrapped(uint v) { this.v = v; }
    public bool Ready => (v & 1) != 0;
    public uint Value => v;
}

unsafe struct Tags
{
    public fixed uint V[8];
    public void Set(int i, uint x) { V[i] = x; }
    public uint Get(int i) => V[i];
}

unsafe ref struct Scope
{
    readonly int* p;
    public Scope(int* p) { this.p = p; }
    public void Dispose() { *p = 1; }
}

static unsafe class Program
{
    static int fails;

    static void Check(string name, bool ok)
    {
        if (!ok) fails++;
        Sys.Print(ok ? "  ok   " : "  FAIL ");
        Sys.Print(name);
        Sys.Print("\n");
    }

    static int Twice(int x) => x * 2;
    static int Run<T>(int x) where T : IOp => T.Apply(x);
    static int Kind(int x) => x switch { 0 => 10, 1 => 20, _ => 30 };
    static bool Give(out int v) { v = 5; return true; }
    static int Read(in Wrapped w) => (int)w.Value;

    static void Main()
    {
        Sys.Print("spike: dialect\n");

        Sys.Barrier();
        Check("Sys.Barrier (pause; ret stub)", true);

        Check("static abstract interface member", Run<Doubler>(21) == 42);

        Wrapped w = new Wrapped(3);
        Check("readonly struct + properties + in param", w.Ready && Read(in w) == 3);

        Tags t = default;
        t.Set(2, 7);
        Check("fixed buffer in struct, instance methods", t.Get(2) == 7 && t.Get(3) == 0);

        int* f = stackalloc int[1];
        f[0] = 0;
        using (var s = new Scope(f)) { }
        Check("ref struct + using + pattern Dispose", f[0] == 1);

        delegate*<int, int> fp = &Twice;
        Check("delegate* to a static method", fp(4) == 8);

        Check("switch expression", Kind(1) == 20 && Kind(9) == 30);

        Mode m = Mode.A | Mode.C;
        Check("enum | without [Flags]", m == (Mode)5 && (m & Mode.B) == 0);

        Check("out parameter", Give(out int ov) && ov == 5);

        Deadline d = Deadline.After(30);
        Check("Deadline not expired at once", !d.Expired);
        Sys.Sleep(60);
        Check("Deadline expired after 60 ms", d.Expired);

        // 64-slot handle table: the old limit was 16. This process already holds slot 0 (volume root)
        // and slot 1 (keyboard channel) when started from init, so 62 more fit.
        int* slots = stackalloc int[70];
        int n = 0;
        while (n < 70)
        {
            int s = Sys.MemCreate(1);
            if (s < 0) break;
            slots[n++] = s;
        }
        Sys.Print("  handles created: "); Sys.PrintI(n); Sys.Print("\n");
        Check("more than 16 handles (expect 62 from init)", n >= 40);
        for (int i = 0; i < n; i++) Sys.Close(slots[i]);

        Sys.Print(fails == 0 ? "spike PASS\n" : "spike FAIL\n");
        Sys.Exit(fails == 0 ? 0UL : 1UL);
    }
}