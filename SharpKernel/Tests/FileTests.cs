#if !USERDISK
// FileTests.cs - shell commands for the file stack. Hooked into Shell.Execute with one line:
//     else if (FileTests.Handle(cmd, n)) { }
//
//   mount <part#>        set the root volume (starts NVMe + GPT if needed). Remounting invalidates open handles.
//   fatls2 [path]        list a directory through the handle code (no ring 3)
//   fatcat2 <path>       print the first 8 KiB of a file through the handle code
//   fattest <path>       sequential read in 512-byte steps: proves no chain re-walk; seeks back and compares
//   ring3file <path>     ring 3 process: Open, Read, Write(console), Seek, Read, Write, Close, read-after-close
//   ring3dir [path]      ring 3 process: Open a directory, 4 x ReadDir, print the names
//   ring3filebad <path>  hostile inputs; expect 17 rejections (listed when it starts), nothing crashes
//   ring3filekill <path> process faults while holding two handles; leak check must be clean
//
// Every ring3 test ends with the same leak check as the other ring3 tests. All of them need a mounted volume.
// These tests use the ambient OpOpen (Procs.Create defaults Ambient = 1).

static unsafe class FileTests
{
    const ulong TData = Ring3Tests.TCode + 0x1000;           // one extra RW page: path at +0, scratch above
    const string AsmRing = "0010000000010000";               // Rings.RingVa 0x10000001000
    const string AsmStub = "0000000000010000";               // Rings.StubVa 0x10000000000

    // rdi = ring, r10 = stub; SqTail = N (imm32 at code+23, patched), blocking doorbell, exit.
    const string ProgSubmit =
        "48BF" + AsmRing + " 49BA" + AsmStub + " C74704 00000000 B801010000 41FFD2 31C0 0F05 EBFE";
    // same, but faults (hlt -> #GP) instead of exiting
    const string ProgSubmitHlt =
        "48BF" + AsmRing + " 49BA" + AsmStub + " C74704 00000000 B801010000 41FFD2 F4 EBFE";

    // ------------------------------------------------------------ dispatch

    public static bool Handle(char* cmd, int n)
    {
        int a = NvmeShell.Arg(cmd, n, "mount");
        if (a >= 0) { MountCmd(cmd + a, n - a); return true; }
        a = NvmeShell.Arg(cmd, n, "fatls2");
        if (a >= 0) { Ls2(cmd + a, n - a); return true; }
        a = NvmeShell.Arg(cmd, n, "fatcat2");
        if (a >= 0) { Cat2(cmd + a, n - a); return true; }
        a = NvmeShell.Arg(cmd, n, "fattest");
        if (a >= 0) { FatTest(cmd + a, n - a); return true; }
        a = NvmeShell.Arg(cmd, n, "ring3file");
        if (a >= 0) { RunFile(cmd + a, n - a); return true; }
        a = NvmeShell.Arg(cmd, n, "ring3dir");
        if (a >= 0) { RunDir(cmd + a, n - a); return true; }
        a = NvmeShell.Arg(cmd, n, "ring3filebad");
        if (a >= 0) { RunBad(cmd + a, n - a); return true; }
        a = NvmeShell.Arg(cmd, n, "ring3filekill");
        if (a >= 0) { RunKill(cmd + a, n - a); return true; }
        return false;
    }

    // ------------------------------------------------------------ helpers

    static void Err(string what, int r)
    {
        Efi.Print("  "); Efi.Print(what); Efi.Print(": "); Efi.Print(Rings.ErrName(r)); Efi.Print("\n");
    }

    static bool NeedVol()
    {
        if (Fat.Mounted) return true;
        Efi.Print("  no volume: run 'mount <part#>' (numbers come from 'parts')\n");
        return false;
    }

    static bool EnsureMount(uint part)
    {
        if (!Nvme.Ready)
        {
            if (Nvme.Count() == 0) { Efi.Print("  no NVMe controller\n"); return false; }
            if (!Nvme.Init(0)) { Efi.Print("  nvme init failed: "); Efi.Print(Nvme.ErrText()); Efi.Print("\n"); return false; }
        }
        if (!Gpt.Valid && !Gpt.Load()) { Efi.Print("  GPT: "); Efi.Print(Gpt.ErrText()); Efi.Print("\n"); return false; }
        if (Fat.Mounted && Fat.Part == part) return true;
        if (!Fat.Mount(part)) { Efi.Print("  mount failed: "); Efi.Print(Fat.ErrText()); Efi.Print("\n"); return false; }
        Fat.Dump();
        return true;
    }

    static void MountCmd(char* c, int n)
    {
        int p = 0;
        ulong v = 0;
        if (!NvmeShell.Num(c, n, &p, &v) || v == 0)
        {
            if (Fat.Mounted) { Efi.Print("  root volume: partition "); Efi.PrintDec(Fat.Part); Efi.Print("\n"); }
            else Efi.Print("  usage: mount <partition#>   (numbers come from 'parts')\n");
            return;
        }
        if (EnsureMount((uint)v)) Efi.Print("  root volume set; programs can open files from it\n");
    }

    static void PutStr(byte* d, string s)
    {
        int i = 0;
        for (; i < s.Length; i++) d[i] = (byte)s[i];
        d[i] = 0;
    }

    // Process from ProgSubmit/ProgSubmitHlt with an extra RW data page: path at +0x00, "/nope/zz" at +0x80,
    // "/" at +0x90. SqTail = nOps. The thread is NOT started.
    static Proc* Make(string prog, uint nOps, char* path, int len)
    {
        ulong code = 0;
        Proc* p = Ring3Tests.Spawn(prog, &code);
        if (p == null) return null;
        ulong data = Procs.MapNew(p, TData, true);
        if (data == 0) { Procs.Destroy(p); Efi.Print("  out of pages\n"); return null; }

        *(uint*)(code + 23) = nOps;
        byte* d = (byte*)data;
        for (int i = 0; i < len && i < 127; i++) d[i] = (byte)path[i];
        PutStr(d + 0x80, "/nope/zz");
        PutStr(d + 0x90, "/");
        return p;
    }

    // idx-th SQE with A0..A2 and user data 400 + idx (so a rejection line maps straight to its op).
    static void Q(Proc* p, uint idx, uint op, ulong a0, ulong a1, ulong a2)
    {
        Rings.Prefill4(p, idx, op, 400UL + idx, a0, a1, a2, 0);
    }

    static bool CheckFile(char* a, int n, FatEnt* ent)
    {
        if (!NeedVol()) return false;
        if (n == 0) { Efi.Print("  usage: <cmd> <path>\n"); return false; }
        if (!Fat.Lookup(a, n, ent)) { Efi.Print("  "); Efi.Print(Fat.ErrText()); Efi.Print("\n"); return false; }
        if ((ent->Attr & 0x10) != 0) { Efi.Print("  is a directory\n"); return false; }
        return true;
    }

    // ------------------------------------------------------------ kernel-side tests

    static void Ls2(char* c, int n)
    {
        if (!NeedVol()) return;
        Handle h = default;
        int r = Files.OpenPath(c, n, &h);
        if (r != 0) { Err("open", r); return; }
        if (h.Kind != HandleKind.Dir) { Efi.Print("  not a directory (try fatcat2)\n"); return; }

        byte* rec = stackalloc byte[272];
        uint shown = 0;
        while (true)
        {
            r = Files.NextEntry(&h, rec);
            if (r < 0) { Err("readdir", r); return; }
            if (r == 0) break;

            uint size = *(uint*)rec, attr = *(uint*)(rec + 4);
            if ((attr & 0x10) != 0) Efi.Print("  <DIR>         ");
            else
            {
                Efi.Print("  ");
                for (int k = Nvme.Digits(size); k < 12; k++) Efi.Print(" ");
                Efi.PrintDec(size);
                Efi.Print("  ");
            }
            Nvme.PrintAscii(rec + 12);
            Efi.Print("\n");

            shown++;
            if (shown % 22 == 0)
            {
                Efi.Print("  -- press a key --");
                Efi.WaitKey();
                Efi.Print("\r                  \r");
            }
        }
        Efi.Print("  "); Efi.PrintDec(shown); Efi.Print(" entries\n");
    }

    static void Cat2(char* c, int n)
    {
        if (!NeedVol()) return;
        if (n == 0) { Efi.Print("  usage: fatcat2 <path>\n"); return; }
        Handle h = default;
        int r = Files.OpenPath(c, n, &h);
        if (r != 0) { Err("open", r); return; }
        if (h.Kind != HandleKind.File) { Efi.Print("  is a directory (try fatls2)\n"); return; }

        byte* b = stackalloc byte[512];
        char* o = stackalloc char[513];
        uint total = 0;
        while (total < 8192)
        {
            r = Files.ReadKernel(&h, b, 512);
            if (r < 0) { Err("read", r); return; }
            if (r == 0) break;

            int k = 0;
            for (int i = 0; i < r; i++)
            {
                byte ch = b[i];
                if (ch == (byte)'\r') continue;
                if (ch == (byte)'\n') o[k++] = '\n';
                else if (ch == (byte)'\t') o[k++] = ' ';
                else if (ch >= 32 && ch < 127) o[k++] = (char)ch;
                else o[k++] = '.';
            }
            o[k] = '\0';
            Efi.PrintRaw(o);
            total += (uint)r;
        }
        Efi.Print("\n  "); Efi.PrintDec(total); Efi.Print(" bytes read through a handle");
        if (h.Pos < h.Size) { Efi.Print(" (file is "); Efi.PrintDec(h.Size); Efi.Print(" bytes)"); }
        Efi.Print("\n");
    }

    static bool Same(byte* a, byte* b, uint n)
    {
        for (uint i = 0; i < n; i++) if (a[i] != b[i]) return false;
        return true;
    }

    static void FatTest(char* c, int n)
    {
        if (!NeedVol()) return;
        if (n == 0) { Efi.Print("  usage: fattest <path>\n"); return; }
        Handle h = default;
        int r = Files.OpenPath(c, n, &h);
        if (r != 0) { Err("open", r); return; }
        if (h.Kind != HandleKind.File) { Efi.Print("  is a directory\n"); return; }
        uint size = h.Size;
        if (size == 0) { Efi.Print("  file is empty, nothing to test\n"); return; }

        byte* b = stackalloc byte[512];
        byte* k0 = stackalloc byte[16];
        byte* km = stackalloc byte[16];
        uint mid = (size / 2) & ~511u;
        uint midLen = size - mid < 16 ? size - mid : 16;
        uint k0Len = size < 16 ? size : 16;

        ulong cr0 = Fat.ClusterReads, fs0 = Fat.FatSectorReads;
        uint total = 0;
        ulong sum = 0;
        bool ok = true;
        while (true)
        {
            uint at = total;
            r = Files.ReadKernel(&h, b, 512);
            if (r < 0) { Err("read", r); ok = false; break; }
            if (r == 0) break;
            if (at == 0) for (uint i = 0; i < k0Len; i++) k0[i] = b[i];
            if (at == mid) for (uint i = 0; i < midLen; i++) km[i] = b[i];
            for (int i = 0; i < r; i++) sum += b[i];
            total += (uint)r;
        }

        ulong cr = Fat.ClusterReads - cr0, fs = Fat.FatSectorReads - fs0;
        ulong clu = (size + Fat.ClusterBytes - 1) / Fat.ClusterBytes;
        ulong maxFat = (clu * 4) / Fat.Bps + 2;
        bool okLen = ok && total == size;
        bool okClu = cr <= clu;
        bool okFat = fs <= maxFat;

        Efi.Print("  read "); Efi.PrintDec(total); Efi.Print(" of "); Efi.PrintDec(size);
        Efi.Print(" bytes in 512-byte steps, sum "); Efi.PrintHex(sum); Efi.Print(okLen ? "  OK\n" : "  FAIL\n");
        Efi.Print("  cluster reads : "); Efi.PrintDec((uint)cr); Efi.Print(" (file has "); Efi.PrintDec((uint)clu);
        Efi.Print(okClu ? ")  OK\n" : ")  FAIL\n");
        Efi.Print("  FAT sector rd : "); Efi.PrintDec((uint)fs); Efi.Print(" (limit "); Efi.PrintDec((uint)maxFat);
        Efi.Print(okFat ? ")  OK, no re-walk\n" : ")  FAIL, chain re-walked\n");

        // backward seek restarts from the first cluster; the bytes must match what the sequential pass saw
        bool okMid = SeekTo(&h, (long)mid, 0) == (int)mid
                  && Files.ReadKernel(&h, b, 16) == (int)midLen && Same(b, km, midLen);
        bool okZero = SeekTo(&h, 0, 0) == 0
                  && Files.ReadKernel(&h, b, 16) == (int)k0Len && Same(b, k0, k0Len);
        Efi.Print("  seek back to "); Efi.PrintDec(mid); Efi.Print(": "); Efi.Print(okMid ? "OK\n" : "FAIL\n");
        Efi.Print("  seek back to 0: "); Efi.Print(okZero ? "OK\n" : "FAIL\n");

        Efi.Print(okLen && okClu && okFat && okMid && okZero ? "  fattest PASS\n" : "  fattest FAIL\n");
    }

    static int SeekTo(Handle* h, long off, ulong whence) => Files.SeekTo(h, off, whence);

    // ------------------------------------------------------------ ring3 tests

    static void RunFile(char* a, int n)
    {
        ulong procs0 = Procs.Count, f0 = Ring3Tests.Frames(), h0 = Heap.Used;
        FatEnt ent = default;
        if (!CheckFile(a, n, &ent)) return;
        ulong n1 = ent.Size < 200 ? ent.Size : 200;
        ulong n2 = ent.Size < 16 ? ent.Size : 16;

        Proc* p = Make(ProgSubmit, 8, a, n);
        if (p == null) return;
        Q(p, 0, Rings.OpOpen, TData, (ulong)n, 0);
        Q(p, 1, Rings.OpRead, 0, TData + 0x100, n1);
        Q(p, 2, Rings.OpWrite, TData + 0x100, n1, 0);        // the first bytes of the file, on the console
        Q(p, 3, Rings.OpSeek, 0, 0, 0);
        Q(p, 4, Rings.OpRead, 0, TData + 0x400, n2);
        Q(p, 5, Rings.OpWrite, TData + 0x400, n2, 0);        // the same first bytes again, after the seek
        Q(p, 6, Rings.OpClose, 0, 0, 0);
        Q(p, 7, Rings.OpRead, 0, TData + 0x100, 8);          // closed: must be rejected (ud 407)

        Efi.Print("  expect the file's start printed twice, then 'ud 407 ... rejected: bad handle slot'\n");
        if (!Ring3Tests.Go(p)) return;
        Ring3Tests.Settle(procs0, f0, h0);
    }

    static void RunDir(char* a, int n)
    {
        if (!NeedVol()) return;
        ulong procs0 = Procs.Count, f0 = Ring3Tests.Frames(), h0 = Heap.Used;

        Proc* p = Make(ProgSubmit, 9, a, n);
        if (p == null) return;
        Q(p, 0, Rings.OpOpen, TData, (ulong)n, 0);
        for (uint i = 0; i < 4; i++)
        {
            ulong rec = TData + 0x100 + (ulong)i * 0x120;
            Q(p, 1 + i, Rings.OpReadDir, 0, rec, 0);
            Q(p, 5 + i, Rings.OpWrite, rec + 12, 24, 0);     // the name field ('.' where it is NUL)
        }

        Efi.Print("  expect up to 4 directory names (a missing one prints as dots)\n");
        if (!Ring3Tests.Go(p)) return;
        Ring3Tests.Settle(procs0, f0, h0);
    }

    static void RunBad(char* a, int n)
    {
        ulong procs0 = Procs.Count, f0 = Ring3Tests.Frames(), h0 = Heap.Used;
        FatEnt ent = default;
        if (!CheckFile(a, n, &ent)) return;

        Proc* p = Make(ProgSubmit, 35, a, n);
        if (p == null) return;
        ulong len = (ulong)n;
        ulong bad = Ring3Tests.TCode + 0x500000;             // user range, unmapped

        Q(p, 0, Rings.OpOpen, TData, len, 0);                // ok, slot 0
        Q(p, 1, Rings.OpRead, 7, TData + 0x100, 16);         // slot never opened
        Q(p, 2, Rings.OpRead, 99, TData + 0x100, 16);        // slot out of range
        Q(p, 3, Rings.OpClose, 0, 0, 0);                     // ok
        Q(p, 4, Rings.OpRead, 0, TData + 0x100, 16);         // use after close
        Q(p, 5, Rings.OpOpen, TData + 0x80, 8, 0);           // "/nope/zz": no such file
        Q(p, 6, Rings.OpOpen, TData, 300, 0);                // path too long
        Q(p, 7, Rings.OpOpen, TData, len, 1);                // reserved flags
        Q(p, 8, Rings.OpOpen, bad, len, 0);                  // path pointer unmapped
        Q(p, 9, Rings.OpOpen, TData, len, 0);                // ok, slot 0 again
        Q(p, 10, Rings.OpRead, 0, bad, 16);                  // destination unmapped
        Q(p, 11, Rings.OpRead, 0, 0x100000, 16);             // destination = kernel address
        Q(p, 12, Rings.OpRead, 0, Rings.InfoVa, 16);         // destination = shared READ-ONLY info page
        Q(p, 13, Rings.OpRead, 0, Rings.StubVa, 16);         // destination = shared read-only stub page
        Q(p, 14, Rings.OpRead, 0, Ring3Tests.TCode, 16);     // destination = own read-only code page
        Q(p, 15, Rings.OpReadDir, 0, TData + 0x400, 0);      // ReadDir on a file handle
        Q(p, 16, Rings.OpSeek, 0, 0xFFFFFFFFFFFFFFFBUL, 0);  // seek to -5
        Q(p, 17, Rings.OpSeek, 0, 0x7FFFFFFFFFFFFFFFUL, 0);  // seek far past EOF
        Q(p, 18, Rings.OpSeek, 0, 0, 9);                     // bad whence
        for (uint i = 19; i < 35; i++) Q(p, i, Rings.OpOpen, TData, len, 0);   // 15 fit (slots 1..15), the 16th does not

        Efi.Print("  expect 17 rejections: ud 401 402 404 405 406 407 408 410-418 and 434 (no free slot); nothing crashes\n");
        if (!Ring3Tests.Go(p)) return;
        Ring3Tests.Settle(procs0, f0, h0);
    }

    static void RunKill(char* a, int n)
    {
        ulong procs0 = Procs.Count, f0 = Ring3Tests.Frames(), h0 = Heap.Used;
        FatEnt ent = default;
        if (!CheckFile(a, n, &ent)) return;

        Proc* p = Make(ProgSubmitHlt, 3, a, n);
        if (p == null) return;
        Q(p, 0, Rings.OpOpen, TData, (ulong)n, 0);
        Q(p, 1, Rings.OpRead, 0, TData + 0x100, 64);
        Q(p, 2, Rings.OpOpen, TData + 0x90, 1, 0);           // "/" : a directory handle too

        Efi.Print("  opens a file and a directory, then faults holding both; expect #GP and no leak\n");
        if (!Ring3Tests.Go(p)) return;
        Ring3Tests.Settle(procs0, f0, h0);
    }
}
#endif
