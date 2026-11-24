using System;

namespace UserSpace.WaitAny;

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

    static ulong Ticks() { Sys.Barrier(); return *(ulong*)(Abi.InfoVa + 8); }

    static void Peer()
    {
        Sys.Sleep(50);
        uint* m = stackalloc uint[1];
        m[0] = 1;
        Sys.ChanSend(1, m, 4, 77);
        Sys.Sleep(50);
        Sys.Exit(0);
    }

    static void Main()
    {
        Sys.InitArgs();
        if (Sys.Argc >= 2) Peer();

        uint* hi = stackalloc uint[4];
        if (Sys.HandleInfo(0, hi) < 0 || hi[0] != 2)
        {
            Sys.Print("waitany: run me from init (slot 0 must be the volume root)\n");
            Sys.Exit(1);
        }

        Sys.Print("waitany: 3a\n");
        int ca = Sys.ChanCreate(), cb = Sys.ChanCreate();
        Check("ChanCreate", ca >= 0 && cb >= 0);
        int a0 = ca & 0xFFFF, a1 = ca >> 16, b0 = cb & 0xFFFF, b1 = cb >> 16;

        Check("empty mask rejected", Sys.Call(Abi.OpWaitAny, 0) == Abi.EInval);
        Check("empty slot rejected", Sys.Call(Abi.OpWaitAny, 1UL << 63) == Abi.EBadObj);

        uint* msg = stackalloc uint[1];
        msg[0] = 5;
        Sys.ChanSend(a0, msg, 4, 11);
        ulong t0 = Ticks();
        int r = Sys.WaitAny((1UL << a1) | (1UL << b1));
        Check("ready now: returns the A end", r == a1 && Ticks() - t0 < 3);
        uint* rec = stackalloc uint[16];
        Check("recv the message", Sys.ChanRecv(a1, rec) == 1 && rec[0] == 11);

        byte* name = stackalloc byte[16];
        string nm = "waitany.elf";
        for (int i = 0; i < nm.Length; i++) name[i] = (byte)nm[i];
        name[nm.Length] = 0;
        int f = Sys.OpenAt(0, name, nm.Length);
        Check("open waitany.elf", f >= 0);

        byte* args = stackalloc byte[24];
        for (int i = 0; i < nm.Length; i++) args[i] = (byte)nm[i];
        args[nm.Length] = 0;
        args[nm.Length + 1] = (byte)'p'; args[nm.Length + 2] = (byte)'e'; args[nm.Length + 3] = (byte)'e';
        args[nm.Length + 4] = (byte)'r'; args[nm.Length + 5] = 0;

        byte* hb = stackalloc byte[16];
        SpawnH* hl = (SpawnH*)hb;
        hl[0].Slot = (uint)a0; hl[0].Mask = 0;
        hl[1].Slot = (uint)b0; hl[1].Mask = 0;
        int ph = Sys.Spawn(f, args, nm.Length + 6, hl, 2, 256);
        if (ph < 0) { Sys.Print("waitany: spawn failed\n"); Sys.Exit(1); }
        Sys.Close(f);
        Check("spawn peer", ph >= 0);

        t0 = Ticks();
        r = Sys.WaitAny((1UL << a1) | (1UL << b1) | (1UL << ph));
        ulong dt = Ticks() - t0;
        Sys.Print("  woke after "); Sys.PrintI((long)dt * 10); Sys.Print(" ms\n");
        Check("parked, then woken by B", r == b1 && dt >= 3);
        Check("recv from B", Sys.ChanRecv(b1, rec) == 1 && rec[0] == 77);

        r = Sys.WaitAny(1UL << ph);
        Check("woken by the process exit", r == ph);
        r = Sys.WaitAny(1UL << a1);
        Check("peer gone makes the channel ready", r == a1 && Sys.ChanRecv(a1, rec) == Abi.EClosed);

        Sys.Close(ph);
        Sys.Print(fails == 0 ? "waitany PASS\n" : "waitany FAIL\n");
        Sys.Exit(fails == 0 ? 0UL : 1UL);
    }
}