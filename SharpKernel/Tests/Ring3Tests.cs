// Ring3Tests.cs - Phase 4b: info page reads and memory protection test.
// Hooked into Shell.Execute:
//     else if (Ring3Tests.Handle(cmd, n)) { }

static unsafe class Ring3Tests
{
    public const ulong TCode = 0x0000008000000000UL, TStack = TCode + 0x10000;

    const string AsmInfo = "0030000000010000";     // Rings.InfoVa 0x10000003000

    // ------------------------------------------------------------ 4b programs

    // rbp = info page. Snapshot ticks (seqlock), then loop snapshotting ticks/width/height until ticks advanced 50.
    // Only syscall: the final report (rax=4: rdx = ticks advanced, rsi = width, rdi = height), then exit.
    const string ProgInfoRead =
        "48BD" + AsmInfo + " " +
        "8B4500 A801 75F9 488B5D08 3B4500 75F0 " +                             // 10: first snapshot -> rbx
        "8B4500 A801 75F9 488B5508 488B7518 488B7D20 3B4500 75E8 " +           // 26: snapshot rdx, rsi, rdi
        "4829DA 4883FA32 72DF " +                                              // 50: rdx -= rbx; < 50 ? repeat
        "B804000000 0F05 31C0 0F05 EBFE";

    // Store to the read-only info page -> #PF (err 7) -> only this process dies
    const string ProgInfoWrite = "48BD" + AsmInfo + " 48C7450800000000 EBFE";

    // ------------------------------------------------------------ dispatch

    static bool Is(char* c, int n, string s)
    {
        if (n != s.Length) return false;
        for (int i = 0; i < n; i++)
            if (c[i] != s[i]) return false;
        return true;
    }

    public static bool Handle(char* cmd, int n)
    {
        if (Is(cmd, n, "ring3info"))
        {
            RunInfo();
            return true;
        }

        return false;
    }

    // ------------------------------------------------------------ helpers (used by tests)

    // Process with rings + info page, code at TCode, stack. The thread is NOT started.
    public static Proc* Spawn(string prog, ulong* codePhys)
    {
        Proc* p = Procs.Create();
        if (p == null)
        {
            Efi.Print("  out of memory\n");
            return null;
        }

        ulong code = Procs.MapNew(p, TCode, false);
        ulong stack = Procs.MapNew(p, TStack, true);
        if (code == 0 || stack == 0)
        {
            Procs.Destroy(p);
            Efi.Print("  out of pages\n");
            return null;
        }

        Cpu.Put((byte*)code, prog);
        *codePhys = code;
        return p;
    }

    public static bool Go(Proc* p)
    {
        Thread* t = Sched.CreateUserIn(p, TCode, TStack + 4096 - 8, 0);
        if (t == null)
        {
            Procs.Destroy(p);
            Efi.Print("  thread create failed\n");
            return false;
        }

        Efi.Print("  process ");
        Efi.PrintDec((uint)p->Id);
        Efi.Print(" thread ");
        Efi.PrintDec((uint)t->Id);
        Efi.Print("\n");
        return true;
    }

    // Free frames + page-table pages stays constant when nothing leaks (a table allocation lowers
    // FreeFrames by one and raises Tables by one).
    public static ulong Frames() => Pmm.FreeFrames + Paging.Tables;

    public static void Settle(ulong procs0, ulong frames0, ulong heap0)
    {
        for (int i = 0; i < 100 && Procs.Count != procs0; i++)
        {
            Sched.Sleep(100);
            Sched.Reap();
        }
        Sched.Sleep(50);
        Sched.Reap();

        ulong f1 = Frames();
        ulong h1 = Heap.Used;

        Efi.Print("  processes    : ");
        Efi.PrintDec((uint)Procs.Count);
        Efi.Print(Procs.Count == procs0 ? "  (all gone)\n" : "  (STILL ALIVE)\n");

        Efi.Print("  frames+tables: ");
        Efi.PrintDec((uint)frames0);
        Efi.Print(" -> ");
        Efi.PrintDec((uint)f1);
        Efi.Print(f1 == frames0 ? "  (no leak)\n" : "  (LEAK!)\n");

        Efi.Print("  heap used    : ");
        Efi.PrintDec((uint)heap0);
        Efi.Print(" -> ");
        Efi.PrintDec((uint)h1);
        Efi.Print(h1 == heap0 ? "  (no leak)\n" : "  (LEAK!)\n");
    }

    // ------------------------------------------------------------ ring3info

    static void RunInfo()
    {
        ulong procs0 = Procs.Count;
        ulong f0 = Frames();
        ulong h0 = Heap.Used;
        ulong c = 0;

        Proc* r = Spawn(ProgInfoRead, &c);
        if (r == null) return;

        Proc* w = Spawn(ProgInfoWrite, &c);
        if (w == null)
        {
            Procs.Destroy(r);
            return;
        }

        Efi.Print("  reader: waits 50 ticks and reads the screen size, zero syscalls until its report\n");
        if (!Go(r)) return;

        Efi.Print("  writer: stores to the read-only info page, expect #PF err 0x7 and nothing else dying\n");
        if (!Go(w)) return;

        Settle(procs0, f0, h0);
    }
}