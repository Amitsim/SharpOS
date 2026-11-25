using System;

namespace UserSpace.Init;

static unsafe class Program
{
    const int ROOT = 0;
    static int blkMaster = -1, fsMaster = -1, blkdPh = -1, fatdPh = -1;
    static uint inSlot;
    static bool haveIn;
    static int fails;

    static bool StrEq(byte* a, string s)
    {
        unchecked
        {
            int i = 0;
            for (; i < s.Length; i++)
                if (a[i] != (byte)s[i]) return false;
            return a[i] == 0;
        }
    }

    static bool StartsWith(byte* a, string s)
    {
        unchecked
        {
            for (int i = 0; i < s.Length; i++)
                if (a[i] != (byte)s[i]) return false;
            return true;
        }
    }

    static uint GetKey()
    {
        unchecked
        {
            uint* rec = stackalloc uint[16];
            while (true)
            {
                if (!haveIn)
                {
                    int s = Sys.InputOpen();
                    if (s < 0) { Sys.Sleep(100); continue; }
                    inSlot = (uint)s;
                    haveIn = true;
                }
                if (stWatch)
                {
                    ulong mask = 1UL << (int)inSlot;
                    if (blkdPh >= 0) mask |= 1UL << blkdPh;
                    if (fatdPh >= 0) mask |= 1UL << fatdPh;
                    int w = Sys.WaitAny(mask);
                    if (w == blkdPh || w == fatdPh) { Supervise(); continue; }
                }
                else Sys.ChanWait((int)inSlot);
                int r = Sys.ChanRecv((int)inSlot, rec);
                if (r == 1 && rec[0] == 1) return rec[4];  // EvKeyDown: payload word 0 = key
                if (r == Abi.EClosed) { Sys.Close((int)inSlot); haveIn = false; }
            }
        }
    }

    static void ReadLine(byte* line, int max)
    {
        unchecked
        {
            int n = 0;
            byte c;
            while (true)
            {
                uint k = GetKey();
                if (k == '\n') { c = (byte)'\n'; Sys.Write(&c, 1); line[n] = 0; return; }
                if (k == '\b') { if (n > 0) { n--; Sys.Print("\b \b"); } continue; }
                if (k >= ' ' && k < 0x7F && n < max - 1)
                {
                    line[n++] = (byte)k; c = (byte)k; Sys.Write(&c, 1);
                }
            }
        }
    }

    static int Split(byte* s)
    {
        unchecked
        {
            byte* start = s, d = s;
            bool inWord = false;
            for (; *s != 0; s++)
            {
                if (*s == (byte)' ')
                {
                    if (inWord) { *d++ = 0; inWord = false; }
                }
                else
                {
                    inWord = true;
                    *d++ = *s;
                }
            }
            if (inWord) *d++ = 0;
            return (int)(d - start);
        }
    }

    static int SpawnLine(byte* line, bool kb, ulong quota)
    {
        unchecked
        {
            byte* blk = stackalloc byte[256];
            int n = 0;
            while (line[n] != 0 && n < 250) n++;
            if (line[n] != 0) return Abi.E2Big;
            for (int i = 0; i <= n; i++) blk[i] = line[i];
            n = Split(blk);
            if (n == 0) return Abi.EInval;

            int nameLen = 0;
            while (blk[nameLen] != 0) nameLen++;
            int f = Sys.OpenAt(ROOT, blk, nameLen);
            if (f < 0) return f;

            byte* hb = stackalloc byte[16];
            SpawnH* hl = (SpawnH*)hb;
            hl[0].Slot = ROOT;
            hl[0].Mask = (uint)(Right.Read | Right.Lookup);
            int hn = 1;

            int ci = -1;
            if (kb)
            {
                int s = Sys.InputOpen();
                if (s >= 0)
                {
                    ci = s;
                    hl[1].Slot = (uint)ci;
                    hl[1].Mask = 0;
                    hn = 2;
                }
            }

            int ph = Sys.Spawn(f, blk, n, hl, hn, quota);
            Sys.Close(f);
            if (kb && ci >= 0)
            {
                if (haveIn) Sys.Close((int)inSlot);
                if (ph < 0) { inSlot = (uint)ci; haveIn = true; }
                else haveIn = false;
            }
            return ph;
        }
    }

    static int SpawnLit(string s, bool kb, ulong quota)
    {
        unchecked
        {
            byte* b = stackalloc byte[128];
            int n = 0;
            while (n < s.Length && n < 127) { b[n] = (byte)s[n]; n++; }
            b[n] = 0;
            return SpawnLine(b, kb, quota);
        }
    }

    static void CmdRun(byte* line)
    {
        unchecked
        {
            int ph = SpawnLine(line, true, 0);
            if (ph < 0) { Sys.Print("spawn failed: "); Sys.PrintI(ph); Sys.Print("\n"); return; }
            Sys.Wait(ph);
            uint* info = stackalloc uint[4];
            Sys.HandleInfo(ph, info);
            Sys.Print(info[2] == 1 ? "exited, code " : "killed, code ");
            Sys.PrintI((long)info[3]);
            Sys.Print("\n");
            Sys.Close(ph);
        }
    }

    static void CmdLs(byte* path)
    {
        unchecked
        {
            int n = 0;
            while (path[n] != 0) n++;
            int d = Sys.OpenAt(ROOT, path, n);
            if (d < 0) { Sys.Print("cannot open\n"); return; }
            uint* rec = stackalloc uint[68]; // 272 bytes
            while (Sys.ReadDir(d, rec) == 1)
            {
                Sys.Print((rec[1] & 0x10) != 0 ? "  <DIR>  " : "         ");
                Sys.Print((byte*)rec + 12);
                Sys.Print("\n");
            }
            Sys.Close(d);
        }
    }

    static void CmdCat(byte* path)
    {
        unchecked
        {
            int n = 0;
            while (path[n] != 0) n++;
            int f = Sys.OpenAt(ROOT, path, n);
            if (f < 0) { Sys.Print("cannot open\n"); return; }
            byte* buf = stackalloc byte[512];
            int got;
            while ((got = Sys.Read(f, buf, 512)) > 0) Sys.Write(buf, got);
            Sys.Print("\n");
            Sys.Close(f);
        }
    }

    static void CmdDevs()
    {
        unchecked
        {
            uint* rec = stackalloc uint[8];
            for (uint i = 0; Sys.DevList(i, rec) == 1; i++)
            {
                Sys.PrintI(i); Sys.Print(": loc "); Sys.PrintHex(rec[0]);
                Sys.Print(" class "); Sys.PrintHex(rec[1]);
                Sys.Print(" id "); Sys.PrintHex(rec[2]);
                Sys.Print(rec[3] == 0 ? " free\n" : rec[3] == 1 ? " claimed\n" : " kernel\n");
            }
        }
    }

    static void CmdDevRun(string prog, byte* arg)
    {
        unchecked
        {
            uint idx = ParseUint(arg);
            int d = Sys.DevOpen(0xFFFFFFFF, idx);
            if (d < 0) { Sys.Print("devopen failed: "); Sys.PrintI(d); Sys.Print("\n"); return; }

            byte* name = stackalloc byte[32];
            for (int i = 0; i < prog.Length; i++) name[i] = (byte)prog[i];
            name[prog.Length] = 0;

            int f = Sys.OpenAt(ROOT, name, prog.Length);
            if (f < 0) { Sys.Print("cannot open "); Sys.Print(prog); Sys.Print("\n"); Sys.Close(d); return; }

            byte* hb = stackalloc byte[16];
            SpawnH* hl = (SpawnH*)hb;
            hl[0].Slot = (uint)d;
            hl[0].Mask = 0;
            int ph = Sys.Spawn(f, name, prog.Length + 1, hl, 1, 0);
            Sys.Close(f);
            if (ph < 0) { Sys.Print("spawn failed: "); Sys.PrintI(ph); Sys.Print("\n"); Sys.Close(d); return; }

            Sys.Wait(ph);
            uint* info = stackalloc uint[4];
            Sys.HandleInfo(ph, info);
            Sys.Print(info[2] == 1 ? "exited, code " : "killed, code ");
            Sys.PrintI((long)info[3]);
            Sys.Print("\n");
            Sys.Close(ph);
        }
    }

    static void Check(string name, bool ok)
    {
        unchecked
        {
            if (!ok) fails++;
            Sys.Print(ok ? "  ok   " : "  FAIL ");
            Sys.Print(name);
            Sys.Print("\n");
        }
    }

    static void CmdSelftest()
    {
        unchecked
        {
            uint* info = stackalloc uint[4];
            int ph = SpawnLit("child.elf one two", false, 0);
            Check("spawn child.elf", ph >= 0);
            if (ph >= 0)
            {
                Sys.Wait(ph); Sys.HandleInfo(ph, info);
                Check("exit code 42 through the handle", info[2] == 1 && info[3] == 42);
                Sys.Close(ph);
            }

            ph = SpawnLit("spin.elf", false, 0);
            if (ph >= 0)
            {
                Sys.Sleep(50); Sys.HandleInfo(ph, info);
                Check("spin.elf running", info[2] == 0);
                Check("kill", Sys.Kill(ph) == 0);
                Sys.Wait(ph); Sys.HandleInfo(ph, info);
                Check("state killed", info[2] == 2);
                Sys.Close(ph);
            }

            Check("quota above the parent's budget refused", SpawnLit("child.elf", false, 1000000) == Abi.EQuota);
            ph = SpawnLit("child.elf", false, 64);
            Check("minimum quota still runs a child", ph >= 0);
            if (ph >= 0) { Sys.Wait(ph); Sys.Close(ph); }

            int* slots = stackalloc int[12];
            int n = 0;
            int err = 0;
            while (n < 12)
            {
                int s = SpawnLit("spin.elf", false, 0);
                if (s < 0) { err = s; break; }
                slots[n] = s;
                n++;
            }
            Check("parent budget runs out with EQuota", n >= 4 && n < 12 && err == Abi.EQuota);
            for (int i = 0; i < n; i++) { Sys.Kill(slots[i]); Sys.Wait(slots[i]); Sys.Close(slots[i]); }
            ph = SpawnLit("child.elf", false, 0);
            if (ph < 0) { Sys.Print("spawn err "); Sys.PrintI(-ph); Sys.Print("\n"); }
            Check("budget refunded after the children died", ph >= 0);
            if (ph >= 0) { Sys.Wait(ph); Sys.Close(ph); }
            Sys.Print("selftest done\n");
        }
    }

    static uint ParseUint(byte* s)
    {
        unchecked
        {
            uint v = 0;
            while (*s == (byte)' ') s++;
            while (*s >= (byte)'0' && *s <= (byte)'9') { v = v * 10 + (uint)(*s - (byte)'0'); s++; }
            return v;
        }
    }

    static void CmdStress(byte* arg)
    {
        unchecked
        {
            uint rounds = ParseUint(arg);
            if (rounds == 0) rounds = 10;

            int* bg = stackalloc int[8];
            int nbg = 0;
            for (int i = 0; i < 4; i++)
            {
                int s = SpawnLit("spin.elf", false, 128);
                if (s < 0) break;
                bg[nbg] = s;
                nbg++;
            }
            Sys.Print("stress: "); Sys.PrintI(nbg); Sys.Print(" background spinners\n");

            uint bad = 0;
            for (uint r = 1; r <= rounds; r++)
            {
                fails = 0;
                CmdSelftest();
                if (fails != 0)
                {
                    bad++;
                    Sys.Print("round "); Sys.PrintI(r); Sys.Print(" FAILED, checks failed: ");
                    Sys.PrintI(fails); Sys.Print("\n");
                }
            }

            for (int i = 0; i < nbg; i++) { Sys.Kill(bg[i]); Sys.Wait(bg[i]); Sys.Close(bg[i]); }

            Sys.Print("stress: "); Sys.PrintI(rounds); Sys.Print(" rounds, ");
            Sys.PrintI(bad); Sys.Print(bad != 0 ? " failed\nstress FAIL\n" : " failed\nstress PASS\n");
        }
    }

    // Like SpawnLine, but the child gets up to two of OUR handles (moved) instead of the root: slot 0 = h0, slot 1 = h1.
    static int SpawnH2(byte* line, int h0, int h1)
    {
        byte* blk = stackalloc byte[256];
        int n = 0;
        while (line[n] != 0 && n < 250) n++;
        if (line[n] != 0) return Abi.E2Big;
        for (int i = 0; i <= n; i++) blk[i] = line[i];
        n = Split(blk);
        if (n == 0) return Abi.EInval;
        int nameLen = 0;
        while (blk[nameLen] != 0) nameLen++;
        int f = Sys.OpenAt(ROOT, blk, nameLen);
        if (f < 0) return f;

        byte* hb = stackalloc byte[16];
        SpawnH* hl = (SpawnH*)hb;
        int hn = 0;
        if (h0 >= 0) { hl[hn].Slot = (uint)h0; hl[hn].Mask = 0; hn++; }
        if (h1 >= 0) { hl[hn].Slot = (uint)h1; hl[hn].Mask = 0; hn++; }
        int ph = Sys.Spawn(f, blk, n, hl, hn, 0);
        Sys.Close(f);
        return ph;
    }

    static void WaitPrint(int ph)
    {
        Sys.Wait(ph);
        uint* info = stackalloc uint[4];
        Sys.HandleInfo(ph, info);
        Sys.Print(info[2] == 1 ? "exited, code " : "killed, code ");
        Sys.PrintI((long)info[3]);
        Sys.Print("\n");
        Sys.Close(ph);
    }

    static byte* SkipNum(byte* s) { while (*s == (byte)' ') s++; while (*s >= (byte)'0' && *s <= (byte)'9') s++; return s; }

    static void CmdBlkd(byte* arg)          // blkd <device index from '\''devs'\''> [w]
    {
        uint idx = ParseUint(arg);
        byte* rest = SkipNum(arg);
        bool w = false;
        while (*rest == (byte)' ') rest++;
        if (*rest == (byte)'w') w = true;

        int d = Sys.DevOpen(0xFFFFFFFF, idx);
        if (d < 0) { Sys.Print("devopen failed: "); Sys.PrintI(d); Sys.Print("\n"); return; }
        int cc = Sys.ChanCreate();
        if (cc < 0) { Sys.Close(d); Sys.Print("chancreate failed\n"); return; }
        int m0 = cc & 0xFFFF, m1 = cc >> 16;

        byte* line = stackalloc byte[24];
        string s = w ? "blkd.elf -w" : "blkd.elf";
        for (int i = 0; i < s.Length; i++) line[i] = (byte)s[i];
        line[s.Length] = 0;
        int ph = SpawnH2(line, d, m1);
        if (ph < 0) { Sys.Print("spawn failed: "); Sys.PrintI(ph); Sys.Print("\n"); Sys.Close(d); Sys.Close(m0); Sys.Close(m1); return; }
        blkMaster = m0; blkdPh = ph;
        Sys.Print("blkd started\n");
    }

    static int stDev = -1, stFails;
    static ulong stLba, stCnt;
    static bool stW, stWatch;

    static void CopyLit(string s, byte* d) { for (int i = 0; i < s.Length; i++) d[i] = (byte)s[i]; d[s.Length] = 0; }

    static int StartBlkd(uint idx, bool w)
    {
        int d = Sys.DevOpen(0xFFFFFFFF, idx);
        if (d < 0) return d;
        int cc = Sys.ChanCreate();
        if (cc < 0) { Sys.Close(d); return cc; }
        int m0 = cc & 0xFFFF, m1 = cc >> 16;
        byte* line = stackalloc byte[24];
        CopyLit(w ? "blkd.elf -w" : "blkd.elf", line);
        int ph = SpawnH2(line, d, m1);
        if (ph < 0) { Sys.Close(d); Sys.Close(m0); Sys.Close(m1); return ph; }
        blkMaster = m0; blkdPh = ph;
        return 0;
    }

    static int StartFatd(ulong lba, ulong cnt, bool w)
    {
        int sl = -1;
        int rc = BlkClient.Slice(blkMaster, lba, cnt, w, &sl);        // writable only if blkd -w, and only if we ask
        if (rc < 0) return rc;
        int cc = Sys.ChanCreate();
        if (cc < 0) { Sys.Close(sl); return cc; }
        int f0 = cc & 0xFFFF, f1 = cc >> 16;
        byte* line = stackalloc byte[16];
        CopyLit("fatd.elf", line);
        int ph = SpawnH2(line, sl, f1);
        if (ph < 0) { Sys.Close(sl); Sys.Close(f0); Sys.Close(f1); return ph; }
        fsMaster = f0; fatdPh = ph;
        return 0;
    }

    // part = GPT slot + 1 (what the kernel's 'parts' prints), 0 = the whole disk. cnt = 0 means "to the end".
    static int ResolvePart(uint part, ulong* lba, ulong* cnt)
    {
        if (part == 0) { *lba = 0; *cnt = 0; return 0; }
        int whole = -1;
        int rc = BlkClient.Slice(blkMaster, 0, 0, false, &whole);
        if (rc < 0) return rc;
        ulong f = 0, l = 0;
        rc = UserGpt.Entry(whole, part - 1, &f, &l);
        Sys.Close(whole);
        if (rc < 0) return rc;
        *lba = f; *cnt = l - f + 1;
        return 0;
    }

    static bool Dead(int ph)
    {
        if (ph < 0) return false;
        uint* i = stackalloc uint[4];
        Sys.HandleInfo(ph, i);
        return i[2] != 0;                                             // 1 exited, 2 killed
    }

    static void Supervise()
    {
        bool bd = Dead(blkdPh), fd = Dead(fatdPh);
        if (!bd && !fd) return;
        if (stFails >= 3)
        {
            Sys.Print("supervisor: giving up after 3 restarts\n");
            if (fsMaster >= 0) { Sys.Close(fsMaster); fsMaster = -1; }
            if (fatdPh >= 0) { if (!fd) { Sys.Kill(fatdPh); Sys.Wait(fatdPh); } Sys.Close(fatdPh); fatdPh = -1; }
            if (blkMaster >= 0) { Sys.Close(blkMaster); blkMaster = -1; }
            if (blkdPh >= 0) { if (!bd) { Sys.Kill(blkdPh); Sys.Wait(blkdPh); } Sys.Close(blkdPh); blkdPh = -1; }
            stWatch = false;
            return;
        }
        stFails++;
        Sys.Print(bd ? "supervisor: blkd died, restarting the stack\n" : "supervisor: fatd died, restarting it\n");

        if (fatdPh >= 0)                                              // fatd first: its slice dies with blkd
        {
            if (!fd) { Sys.Kill(fatdPh); Sys.Wait(fatdPh); }
            Sys.Close(fatdPh); fatdPh = -1;
        }
        if (fsMaster >= 0) { Sys.Close(fsMaster); fsMaster = -1; }
        if (bd)
        {
            Sys.Close(blkdPh); blkdPh = -1;
            if (blkMaster >= 0) { Sys.Close(blkMaster); blkMaster = -1; }
            Sys.Sleep(100);                                           // the kernel quiesces the controller when the Dev handle dies
            int rc = StartBlkd((uint)stDev, stW);
            if (rc < 0) { Sys.Print("supervisor: blkd restart failed: "); Sys.PrintI(rc); Sys.Print("\n"); stWatch = false; return; }
        }
        int r2 = StartFatd(stLba, stCnt, stW);
        if (r2 < 0) { Sys.Print("supervisor: fatd restart failed: "); Sys.PrintI(r2); Sys.Print("\n"); stWatch = false; return; }
        Sys.Print("supervisor: stack is back (open files are gone: reconnect)\n");
    }

    static void CmdStack(byte* arg)            // stack <device index from 'devs'> <partition # or 0> [w]
    {
        if (blkdPh >= 0 || fatdPh >= 0) { Sys.Print("already up: stackdown first\n"); return; }
        uint idx = ParseUint(arg);
        byte* p = SkipNum(arg);
        uint part = ParseUint(p);
        p = SkipNum(p);
        while (*p == (byte)' ') p++;
        bool w = *p == (byte)'w';

        int rc = StartBlkd(idx, w);
        if (rc < 0) { Sys.Print("blkd failed: "); Sys.PrintI(rc); Sys.Print("\n"); return; }
        ulong lba = 0, cnt = 0;
        rc = ResolvePart(part, &lba, &cnt);
        if (rc < 0) { Sys.Print("partition lookup failed: "); Sys.PrintI(rc); Sys.Print("\n"); return; }
        if (w) { Sys.Print("WRITABLE: lba "); Sys.PrintI((long)lba); Sys.Print(" count "); Sys.PrintI((long)cnt); Sys.Print("\n"); }
        rc = StartFatd(lba, cnt, w);
        if (rc < 0) { Sys.Print("fatd failed: "); Sys.PrintI(rc); Sys.Print("\n"); return; }
        stDev = (int)idx; stLba = lba; stCnt = cnt; stW = w; stFails = 0; stWatch = true;
        Sys.Print("stack up (supervised)\n");
    }

    static void CmdStackDown()
    {
        stWatch = false;
        if (fsMaster >= 0) { Sys.Close(fsMaster); fsMaster = -1; }    // fatd sees "no clients", writes the clean bit, exits
        if (fatdPh >= 0) { Sys.Wait(fatdPh); Sys.Close(fatdPh); fatdPh = -1; }
        if (blkMaster >= 0) { Sys.Close(blkMaster); blkMaster = -1; } // blkd sees "no clients" and exits
        if (blkdPh >= 0) { Sys.Wait(blkdPh); Sys.Close(blkdPh); blkdPh = -1; }
        Sys.Print("stack down\n");
    }

    static void CmdKillSvc(byte* arg)          // killsvc blkd|fatd   (to test the supervisor)
    {
        int ph = StartsWith(arg, "blkd") ? blkdPh : fatdPh;
        if (ph < 0) { Sys.Print("not running\n"); return; }
        Sys.Kill(ph);
    }

    static void CmdSliceTool(byte* arg, string elf)   // blkcat|blkbench <lba> <count>: a READ-ONLY slice, one child
    {
        if (blkMaster < 0) { Sys.Print("start the stack first\n"); return; }
        ulong lba = ParseUint(arg);
        ulong cnt = ParseUint(SkipNum(arg));
        int sl = -1;
        int rc = BlkClient.Slice(blkMaster, lba, cnt, false, &sl);
        if (rc < 0) { Sys.Print("slice failed: "); Sys.PrintI(rc); Sys.Print("\n"); return; }
        byte* line = stackalloc byte[24];
        CopyLit(elf, line);
        int ph = SpawnH2(line, sl, -1);
        if (ph < 0) { Sys.Print("spawn failed: "); Sys.PrintI(ph); Sys.Print("\n"); Sys.Close(sl); return; }
        WaitPrint(ph);
    }

    static void CmdFatd(byte* arg)          // fatd <lba> <count>   (count 0 = to the end of the disk)
    {
        if (blkMaster < 0) { Sys.Print("start blkd first\n"); return; }
        ulong lba = ParseUint(arg);
        ulong cnt = ParseUint(SkipNum(arg));
        int sl = -1;
        int rc = BlkClient.Slice(blkMaster, lba, cnt, false, &sl);
        if (rc < 0) { Sys.Print("slice failed: "); Sys.PrintI(rc); Sys.Print("\n"); return; }
        int cc = Sys.ChanCreate();
        int f0 = cc & 0xFFFF, f1 = cc >> 16;
        byte* line = stackalloc byte[16];
        string s = "fatd.elf";
        for (int i = 0; i < s.Length; i++) line[i] = (byte)s[i];
        line[s.Length] = 0;
        int ph = SpawnH2(line, sl, f1);
        if (ph < 0) { Sys.Print("spawn failed: "); Sys.PrintI(ph); Sys.Print("\n"); Sys.Close(sl); Sys.Close(f0); Sys.Close(f1); return; }
        fsMaster = f0; fatdPh = ph;
        Sys.Print("fatd started\n");
    }

    static void CmdFs(byte* arg)            // fs ls <path> | fs cat <path>
    {
        if (fsMaster < 0) { Sys.Print("start fatd first\n"); return; }
        int nc = -1;
        int rc = FsClient.Connect(fsMaster, &nc);
        if (rc < 0) { Sys.Print("connect failed: "); Sys.PrintI(rc); Sys.Print("\n"); return; }
        byte* line = stackalloc byte[160];
        string s = "fstool.elf ";
        int n = 0;
        for (; n < s.Length; n++) line[n] = (byte)s[n];
        for (int i = 0; arg[i] != 0 && n < 158; i++) line[n++] = arg[i];
        line[n] = 0;
        int ph = SpawnH2(line, nc, -1);
        if (ph < 0) { Sys.Print("spawn failed: "); Sys.PrintI(ph); Sys.Print("\n"); Sys.Close(nc); return; }
        WaitPrint(ph);
    }

    static void CmdParts(byte* arg)            // parts <device index from 'devs'>
    {
        uint idx = ParseUint(arg);
        int d = Sys.DevOpen(0xFFFFFFFF, idx);
        if (d < 0) { Sys.Print("devopen failed: "); Sys.PrintI(d); Sys.Print("\n"); return; }
        int cc = Sys.ChanCreate();
        if (cc < 0) { Sys.Close(d); Sys.Print("chancreate failed\n"); return; }
        int m0 = cc & 0xFFFF, m1 = cc >> 16;
        byte* line = stackalloc byte[16];
        CopyLit("blkd.elf", line);
        int ph = SpawnH2(line, d, m1);
        if (ph < 0) { Sys.Close(d); Sys.Close(m0); Sys.Close(m1); Sys.Print("spawn blkd failed\n"); return; }

        int whole = -1;
        int rc = BlkClient.Slice(m0, 0, 0, false, &whole);
        if (rc == 0)
        {
            Sys.Print("  #   first lba   blocks      size (MiB)\n");
            for (uint i = 0; i < 16; i++)
            {
                ulong first = 0, last = 0;
                if (UserGpt.Entry(whole, i, &first, &last) == 0)
                {
                    ulong blocks = last - first + 1;
                    ulong mib = (blocks * 512) >> 20;
                    Sys.Print("  "); Sys.PrintI(i + 1);
                    Sys.Print("   "); Sys.PrintI((long)first);
                    Sys.Print("       "); Sys.PrintI((long)blocks);
                    Sys.Print("       "); Sys.PrintI((long)mib);
                    Sys.Print(" MiB\n");
                }
            }
            Sys.Close(whole);
        }
        else { Sys.Print("GPT slice failed\n"); }

        Sys.Close(m0);
        Sys.Wait(ph);
        Sys.Close(ph);
    }

    static void Main()
    {
        unchecked
        {
            Sys.Print("init: ready, type help\n");
            byte* line = stackalloc byte[128];
            while (true)
            {
                Sys.Print("# ");
                ReadLine(line, 128);
                if (line[0] == 0) continue;
                if (StrEq(line, "help")) Sys.Print("  ls [path]  cat <path>  run <path> [args]  clear  selftest  stress [rounds]  devs  devprobe <n>  stack <n> <part> [w]  stackdown  killsvc <svc>  blkcat <lba> <cnt>  blkbench <lba> <cnt>  fs <cmd>  exit\n");
                else if (StrEq(line, "ls")) CmdLs(line + 2);
                else if (StartsWith(line, "ls ")) CmdLs(line + 3);
                else if (StartsWith(line, "cat ")) CmdCat(line + 4);
                else if (StartsWith(line, "run ")) CmdRun(line + 4);
                else if (StrEq(line, "clear")) Sys.Clear();
                else if (StrEq(line, "selftest")) CmdSelftest();
                else if (StrEq(line, "devs") || StrEq(line, "lsdev")) CmdDevs();
                else if (StartsWith(line, "devprobe ")) CmdDevRun("devprobe.elf", line + 9);
                else if (StartsWith(line, "blkd ")) CmdBlkd(line + 5);
                else if (StartsWith(line, "stack ")) CmdStack(line + 6);
                else if (StrEq(line, "stackdown")) CmdStackDown();
                else if (StartsWith(line, "killsvc ")) CmdKillSvc(line + 8);
                else if (StartsWith(line, "blkcat ")) CmdSliceTool(line + 7, "blkcat.elf");
                else if (StartsWith(line, "blkbench ")) CmdSliceTool(line + 9, "blkbench.elf");
                else if (StartsWith(line, "fatd ")) CmdFatd(line + 5);
                else if (StartsWith(line, "fs ")) CmdFs(line + 3);
                else if (StartsWith(line, "nvmeqd ")) CmdDevRun("nvmeqd.elf", line + 7);
                else if (StrEq(line, "exit")) Sys.Exit(0);
                else if (StrEq(line, "stress")) CmdStress(line + 6);
                else if (StartsWith(line, "stress ")) CmdStress(line + 7);
                else if (StartsWith(line, "parts ")) CmdParts(line + 6);
                else Sys.Print("unknown command\n");
            }
        }
    }
}