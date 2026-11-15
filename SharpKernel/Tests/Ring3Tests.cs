// Ring3Tests.cs - shell commands that prove phases 4b, 4c, 4d. Hooked into Shell.Execute with one line:
//     else if (Ring3Tests.Handle(cmd, n)) { }
//
//   ring3info       4b: reader polls the info page with zero syscalls, writer faults on it
//   ring3chan       4c: 40 messages through a 16-slot channel between two processes
//   ring3chanwait   4c: receiver sleeps in OpChanWait, sender wakes it only because NeedsWakeup is set
//   ring3chanbad    4c: hostile sender writes tail = 0xFFFFFFF0, receiver must notice and survive
//   ring3draw       4d: process fills a surface and presents it (bad rect rejected, off-screen clamped)
//   ring3drawkill   4d: process faults while holding a surface
//
// Every test ends with a leak check: frames + page-table pages and heap bytes must be back to what they were.
// The programs are hand-assembled; every jump distance is commented in the byte layout notes of the reply.

static unsafe class Ring3Tests
{
    public const ulong TCode = 0x0000008000000000UL, TStack = TCode + 0x10000;

    // little-endian imm64 of the shared addresses
    const string AsmRing = "0010000000010000";     // Rings.RingVa  0x10000001000
    const string AsmStub = "0000000000010000";     // Rings.StubVa  0x10000000000
    const string AsmInfo = "0030000000010000";     // Rings.InfoVa  0x10000003000
    const string AsmChan0 = "0000010000010000";    // Channels.Va(0) 0x10000010000
    const string AsmSurf0 = "0000000100010000";    // Surfaces.Va(0) 0x10001000000

    // ------------------------------------------------------------ 4b programs

    // rbp = info page. Snapshot ticks (seqlock), then loop snapshotting ticks/width/height until ticks advanced 50.
    // Only syscall: the final report (rax=4: rdx = ticks advanced, rsi = width, rdi = height), then exit.
    const string ProgInfoRead =
        "48BD" + AsmInfo + " " +
        "8B4500 A801 75F9 488B5D08 3B4500 75F0 " +                             // 10: first snapshot -> rbx
        "8B4500 A801 75F9 488B5508 488B7518 488B7D20 3B4500 75E8 " +           // 26: snapshot rdx, rsi, rdi
        "4829DA 4883FA32 72DF " +                                              // 50: rdx -= rbx; < 50 ? repeat
        "B804000000 0F05 31C0 0F05 EBFE";

    // store to the read-only info page -> #PF (err 7) -> only this process dies
    const string ProgInfoWrite = "48BD" + AsmInfo + " 48C7450800000000 EBFE";

    // ------------------------------------------------------------ 4c programs (side 0 sends, side 1 receives)

    // rbp = channel, r8d = i, r9d = private tail. 40 messages {type 0x100+i, len 8, payload i}; spins while 16 are in flight.
    const string ProgSend =
        "48BD" + AsmChan0 + " 4531C0 4531C9 " +
        "4489C8 2B4500 83F810 73F5 " +                                         // 16: full? (tail - head >= 16) spin
        "4489C8 83E00F C1E006 " +                                              // eax = (tail & 15) * 64
        "418D9000010000 " +                                                    // edx = 0x100 + i
        "89940580000000 " +                                                    // [rbp+rax+0x80] = type
        "C7840584000000 08000000 " +                                           // [..+0x84] = len 8
        "4C89840588000000 " +                                                  // [..+0x88] = payload i
        "41FFC1 44894D04 " +                                                   // tail++, publish
        "41FFC0 4183F828 72BB " +                                              // i++ ; i < 40 ?
        "31C0 0F05 EBFE";

    // rbp = channel, r8d = i, r9d = private head. avail = tail - head: 0 = empty (or closed = fail), > 16 = hostile.
    // Reports rax=1 PASS (rdx = 40), rax=2 FAIL (rdx = i), rax=5 hostile index caught (rdx = avail).
    const string ProgRecv =
        "48BD" + AsmChan0 + " 4531C0 4531C9 " +
        "8B4504 4429C8 7508 837D0C00 74F2 EB5B " +                             // 16: avail; empty -> closed? fail : spin
        "83F810 7766 " +                                                       // 32: avail > 16 -> corrupt
        "4489C8 83E00F C1E006 " +                                              // 37: slot offset from the PRIVATE head
        "8B940580000000 " +                                                    // edx = type
        "4489C6 81C600010000 39F2 7539 " +                                     // type == 0x100 + i ?
        "83BC058400000008 752F " +                                             // len == 8 ?
        "488B940588000000 4C39C2 7522 " +                                      // payload == i ?
        "41FFC1 44894D00 41FFC0 4183F828 72A7 " +                              // head++, publish; i++ ; i < 40 ?
        "BA28000000 B801000000 0F05 31C0 0F05 EBFE " +                         // 105 PASS
        "4489C2 B802000000 0F05 31C0 0F05 EBFE " +                             // 123 FAIL
        "89C2 B805000000 0F05 31C0 0F05 EBFE";                                 // 139 corrupt

    // hostile sender: garbage tail, then exit
    const string ProgBadSend = "48BD" + AsmChan0 + " C74504F0FFFFFF 31C0 0F05 EBFE";

    // receiver for the wake test: set NeedsWakeup (xchg), re-check tail, else SqTail=1 + blocking doorbell
    // (SQE 0 = OpChanWait prefilled by the kernel). After waking: check type 0x777 and payload 0xABCDEF.
    const string ProgWaitRecv =
        "48BD" + AsmChan0 + " 48BF" + AsmRing + " 49BA" + AsmStub + " " +
        "B801000000 874508 " +
        "8B4504 3B4500 750F " +
        "C7470401000000 B801010000 41FFD2 " +
        "8B4504 3B4500 742B " +
        "8B9580000000 81FA77070000 751D " +
        "488B9588000000 4881FAEFCDAB00 750D " +
        "B801000000 0F05 31C0 0F05 EBFE " +
        "B802000000 0F05 31C0 0F05 EBFE";

    // sender for the wake test: spin ~0.1 s (receiver is asleep by then), publish one message, and only if
    // NeedsWakeup is set submit OpChanWake (SQE 0 prefilled) with an async doorbell.
    const string ProgWakeSend =
        "48BD" + AsmChan0 + " 48BF" + AsmRing + " 49BA" + AsmStub + " " +
        "B900000010 FFC9 75FC " +
        "C785 80000000 77070000 " +
        "C785 84000000 08000000 " +
        "48C785 88000000 EFCDAB00 " +
        "C7450401000000 " +
        "837D0800 740F " +
        "C7470401000000 B800010000 41FFD2 " +
        "31C0 0F05 EBFE";

    // ------------------------------------------------------------ 4d programs

    // rbx = surface (240 x 120, pitch 960). Fill blue, green (20,20 200x80), red (60,40 120x40), then SqTail = 3 and
    // a blocking doorbell (SQEs 0-2 are OpPresent, prefilled), then exit. The three colours are patched in by the kernel.
    const string ProgDraw =
        "48BB" + AsmSurf0 + " " +
        "4889DF B800000000 41B8F0000000 BA78000000 E8DE000000 " +              // 10: blue background   (imm at 14)
        "488DBB504B0000 B800000000 41B8C8000000 BA50000000 E8C2000000 " +      // 34: green rect        (imm at 42)
        "488DBBF0960000 B800000000 41B878000000 BA28000000 E8A6000000 " +      // 62: red rect          (imm at 70)
        "48BF" + AsmRing + " 49BA" + AsmStub + " " +                           // 90
        "C7470403000000 B801010000 41FFD2 " +
        "31C0 0F05 EBFE";

    // at code + 0x100: rdi = dest, eax = colour, r8d = width px, edx = rows. Pitch 960.
    const string FillSub = "57 4489C1 F3AB 5F 4881C7C0030000 FFCA 75EE C3";

    // ------------------------------------------------------------ dispatch

    static bool Is(char* c, int n, string s)
    {
        if (n != s.Length) return false;
        for (int i = 0; i < n; i++) if (c[i] != s[i]) return false;
        return true;
    }

    public static bool Handle(char* cmd, int n)
    {
        if (Is(cmd, n, "ring3info")) { RunInfo(); return true; }
        if (Is(cmd, n, "ring3chan")) { RunChan(0); return true; }
        if (Is(cmd, n, "ring3chanwait")) { RunChan(1); return true; }
        if (Is(cmd, n, "ring3chanbad")) { RunChan(2); return true; }
        if (Is(cmd, n, "ring3draw")) { RunDraw(false); return true; }
        if (Is(cmd, n, "ring3drawkill")) { RunDraw(true); return true; }
        return false;
    }

    // ------------------------------------------------------------ helpers

    // Process with rings + info page, code at TCode, stack. The thread is NOT started.
    public static Proc* Spawn(string prog, ulong* codePhys)
    {
        Proc* p = Procs.Create();
        if (p == null) { Efi.Print("  out of memory\n"); return null; }
        ulong code = Procs.MapNew(p, TCode, false);
        ulong stack = Procs.MapNew(p, TStack, true);
        if (code == 0 || stack == 0) { Procs.Destroy(p); Efi.Print("  out of pages\n"); return null; }
        Cpu.Put((byte*)code, prog);
        *codePhys = code;
        return p;
    }

    public static bool Go(Proc* p)
    {
        Thread* t = Sched.CreateUserIn(p, TCode, TStack + 4096 - 8, 0);
        if (t == null) { Procs.Destroy(p); Efi.Print("  thread create failed\n"); return false; }
        Efi.Print("  process "); Efi.PrintDec((uint)p->Id); Efi.Print(" thread "); Efi.PrintDec((uint)t->Id); Efi.Print("\n");
        return true;
    }

    // Free frames + page-table pages stays constant when nothing leaks (a table allocation lowers
    // FreeFrames by one and raises Tables by one).
    public static ulong Frames() => Pmm.FreeFrames + Paging.Tables;

    public static void Settle(ulong procs0, ulong frames0, ulong heap0)
    {
        for (int i = 0; i < 100 && Procs.Count != procs0; i++) { Sched.Sleep(100); Sched.Reap(); }
        Sched.Sleep(50);
        Sched.Reap();

        ulong f1 = Frames(), h1 = Heap.Used;
        Efi.Print("  processes    : "); Efi.PrintDec((uint)Procs.Count);
        Efi.Print(Procs.Count == procs0 ? "  (all gone)\n" : "  (STILL ALIVE)\n");
        Efi.Print("  frames+tables: "); Efi.PrintDec((uint)frames0); Efi.Print(" -> "); Efi.PrintDec((uint)f1);
        Efi.Print(f1 == frames0 ? "  (no leak)\n" : "  (LEAK!)\n");
        Efi.Print("  heap used    : "); Efi.PrintDec((uint)heap0); Efi.Print(" -> "); Efi.PrintDec((uint)h1);
        Efi.Print(h1 == heap0 ? "  (no leak)\n" : "  (LEAK!)\n");
    }

    // ------------------------------------------------------------ ring3info

    static void RunInfo()
    {
        ulong procs0 = Procs.Count, f0 = Frames(), h0 = Heap.Used;
        ulong c = 0;
        Proc* r = Spawn(ProgInfoRead, &c);
        if (r == null) return;
        Proc* w = Spawn(ProgInfoWrite, &c);
        if (w == null) { Procs.Destroy(r); return; }

        Efi.Print("  reader: waits 50 ticks and reads the screen size, zero syscalls until its report\n");
        if (!Go(r)) return;
        Efi.Print("  writer: stores to the read-only info page, expect #PF err 0x7 and nothing else dying\n");
        if (!Go(w)) return;
        Settle(procs0, f0, h0);
    }

    // ------------------------------------------------------------ ring3chan*

    static void RunChan(int mode)
    {
        ulong procs0 = Procs.Count, f0 = Frames(), h0 = Heap.Used;

        if (mode == 0) Efi.Print("  40 messages through 16 slots; expect receiver PASS, read back 0x28\n");
        else if (mode == 1) Efi.Print("  receiver sleeps in OpChanWait; expect PASS, read back 0xABCDEF\n");
        else Efi.Print("  hostile tail 0xFFFFFFF0; expect 'bad channel index caught' and nobody crashing\n");

        string sp = mode == 0 ? ProgSend : (mode == 1 ? ProgWakeSend : ProgBadSend);
        string rp = mode == 1 ? ProgWaitRecv : ProgRecv;

        ulong cs = 0, cr = 0;
        Proc* s = Spawn(sp, &cs);
        if (s == null) return;
        Proc* r = Spawn(rp, &cr);
        if (r == null) { Procs.Destroy(s); return; }

        uint sa = 0, sb = 0;
        if (!Channels.Connect(s, r, &sa, &sb))
        {
            Procs.Destroy(s); Procs.Destroy(r);
            Efi.Print("  channel connect failed\n");
            return;
        }

        if (mode == 1)
        {
            Rings.Prefill(r, 0, Rings.OpChanWait, 0, 1, sb, 0);
            Rings.Prefill(s, 0, Rings.OpChanWake, 0, 2, sa, 0);
        }

        Efi.Print("  receiver:"); if (!Go(r)) return;      // receiver first, so it is asleep before the sender publishes
        Efi.Print("  sender  :"); if (!Go(s)) return;
        Settle(procs0, f0, h0);
    }

    // ------------------------------------------------------------ ring3draw*

    static void RunDraw(bool kill)
    {
        ulong procs0 = Procs.Count, f0 = Frames(), h0 = Heap.Used;
        ulong code = 0;
        Proc* p = Spawn(ProgDraw, &code);
        if (p == null) return;

        int slot = Surfaces.Create(p, 240, 120);
        if (slot != 0) { Procs.Destroy(p); Efi.Print("  surface create failed\n"); return; }

        byte* c = (byte*)code;
        Cpu.Put(c + 0x100, FillSub);
        *(uint*)(c + 14) = Gfx.Color(0, 0, 255);           // colours in the framebuffer's own pixel format
        *(uint*)(c + 42) = Gfx.Color(0, 255, 0);
        *(uint*)(c + 70) = Gfx.Color(255, 0, 0);

        if (kill)
        {
            Cpu.Put(c + 90, "F4 EBFE");                    // hlt instead of presenting: #GP while the surface is live
            Efi.Print("  draws, then faults holding a 240x120 surface; expect #GP and no leak\n");
        }
        else
        {
            ulong sw = Gfx.ScreenWidth(), sh = Gfx.ScreenHeight();
            ulong dx = sw > 260 ? sw - 260 : 0;
            ulong whole = (120UL << 32) | 240UL;
            Rings.Prefill4(p, 0, Rings.OpPresent, 200, 0, 0, whole, dx | (20UL << 32));                         // normal
            Rings.Prefill4(p, 1, Rings.OpPresent, 201, 0, 200, whole, 0);                                       // source outside the surface
            Rings.Prefill4(p, 2, Rings.OpPresent, 202, 0, 0, whole, (sw - 100) | ((sh - 60) << 32));            // runs off the screen: clamped
            Efi.Print("  draws 3 rects; expect a blue/green/red picture top-right, ud 201 rejected, ud 202 clamped\n");
        }

        if (!Go(p)) return;
        Settle(procs0, f0, h0);
    }
}
