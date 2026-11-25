#if !USERDISK
// FatShell.cs - shell commands for the write path.

static unsafe class FatShell
{
    static uint fails;

    public static bool Handle(char* cmd, int n)
    {
        int a = NvmeShell.Arg(cmd, n, "writeon");
        if (a >= 0) { WriteOn(cmd + a, n - a); return true; }

        a = NvmeShell.Arg(cmd, n, "writeoff");
        if (a >= 0)
        {
            bool ok = Fat.DisableWrites();
            Efi.Print(ok ? "  flushed, volume marked clean, writes disarmed\n" : "  disarmed, but the final flush / clean mark FAILED\n");
            return true;
        }

        a = NvmeShell.Arg(cmd, n, "sync");
        if (a >= 0) { Efi.Print(Fat.Sync() ? "  flushed\n" : "  nothing to flush (writes are not armed) or flush failed\n"); return true; }

        a = NvmeShell.Arg(cmd, n, "fatwrite");
        if (a >= 0) { FatWrite(cmd + a, n - a); return true; }

        a = NvmeShell.Arg(cmd, n, "fatmkdir");
        if (a >= 0) { PathCmd(cmd + a, n - a, 0); return true; }

        a = NvmeShell.Arg(cmd, n, "fatrm");
        if (a >= 0) { PathCmd(cmd + a, n - a, 1); return true; }

        a = NvmeShell.Arg(cmd, n, "fatrmdir");
        if (a >= 0) { PathCmd(cmd + a, n - a, 2); return true; }

        a = NvmeShell.Arg(cmd, n, "writetest");
        if (a >= 0) { WriteTest(); return true; }

        return false;
    }

    static void PrintErr(int r) { Efi.Print("  failed: "); Efi.Print(Rings.ErrName(r)); Efi.Print("\n"); }

    static void WriteOn(char* c, int n)
    {
        int p = 0;
        ulong v = 0;
        if (!NvmeShell.Num(c, n, &p, &v) || v == 0)
        {
            Efi.Print("  usage: writeon <partition#> yes   (numbers come from 'parts')\n");
            return;
        }
        while (p < n && c[p] == ' ') p++;
        bool yes = n - p == 3 && c[p] == 'y' && c[p + 1] == 'e' && c[p + 2] == 's';

        if (!NvmeShell.Mount((uint)v)) return;
        byte* e = Gpt.Entry((uint)v - 1);
        ulong bytes = (Gpt.Last(e) - Gpt.First(e) + 1) * Nvme.LbaSize;
        Efi.Print("  partition "); Efi.PrintDec((uint)v); Efi.Print(": "); Nvme.PrintSize(bytes);
        Efi.Print(", lba "); Efi.PrintHex(Gpt.First(e)); Efi.Print(" - "); Efi.PrintHex(Gpt.Last(e)); Efi.Print("\n");
        if (!yes)
        {
            Efi.Print("  this arms WRITES to that partition only. To confirm: writeon <partition#> yes\n");
            return;
        }
        if (!Fat.EnableWrites()) { Efi.Print("  cannot arm: "); Efi.Print(Fat.ErrText()); Efi.Print("\n"); return; }
        Efi.Print("  writes ARMED for partition "); Efi.PrintDec((uint)v);
        Efi.Print(". The volume is marked dirty until 'writeoff'.\n");
    }

    static int Str(string s, char* d)
    {
        for (int i = 0; i < s.Length; i++) d[i] = s[i];
        d[s.Length] = '\0';
        return s.Length;
    }

    static int Make(char* path, int len, bool dir, Handle* h)
    {
        FatEnt ent = default;
        uint gen = 0;
        int r = Fat.CreateAt(Fat.Gen, Fat.RootCluster, path, len, dir, &ent, &gen);
        if (r != 0) return r;
        Files.FillKernel(h, &ent, gen);
        return 0;
    }

    static bool Writable()
    {
        if (Fat.Mounted && Fat.Writable) return true;
        Efi.Print("  writes are not armed: 'writeon <partition#> yes'\n");
        return false;
    }

    static void PathCmd(char* c, int n, int mode)
    {
        int i = 0;
        while (i < n && c[i] == ' ') i++;
        if (i >= n) { Efi.Print("  usage: fatmkdir|fatrm|fatrmdir <path>\n"); return; }
        if (!Writable()) return;

        int r;
        if (mode == 0)
        {
            FatEnt ent = default;
            uint gen = 0;
            r = Fat.CreateAt(Fat.Gen, Fat.RootCluster, c + i, n - i, true, &ent, &gen);
        }
        else r = Fat.UnlinkAt(Fat.Gen, Fat.RootCluster, c + i, n - i, mode == 2);
        if (r != 0) PrintErr(r); else Efi.Print("  ok\n");
    }

    static void FatWrite(char* c, int n)
    {
        int i = 0;
        while (i < n && c[i] == ' ') i++;
        int s = i;
        while (i < n && c[i] != ' ') i++;
        int plen = i - s;
        while (i < n && c[i] == ' ') i++;
        int tlen = n - i;
        if (plen == 0) { Efi.Print("  usage: fatwrite <path> <text>\n"); return; }
        if (tlen > 120) tlen = 120;
        if (!Writable()) return;

        Handle h = default;
        int r = Files.OpenPath(c + s, plen, &h);
        if (r == Rings.ENoEnt) r = Make(c + s, plen, false, &h);
        else if (r == 0)
        {
            if (h.Kind != HandleKind.File) { Efi.Print("  is a directory\n"); return; }
            r = Files.TruncateKernel(&h, 0);
        }
        if (r != 0) { PrintErr(r); return; }

        byte* b = stackalloc byte[128];
        for (int k = 0; k < tlen; k++) b[k] = (byte)c[i + k];
        if (tlen > 0)
        {
            r = Files.WriteKernel(&h, b, (uint)tlen);
            if (r < 0) { PrintErr(r); return; }
        }
        Efi.Print("  wrote "); Efi.PrintDec((uint)tlen); Efi.Print(" bytes\n");
    }

    static void Chk(string what, bool ok)
    {
        Efi.Print("  "); Efi.Print(ok ? "ok   " : "FAIL "); Efi.Print(what); Efi.Print("\n");
        if (!ok) fails++;
    }

    static bool WriteN(Handle* h, uint from, uint count)
    {
        byte* b = (byte*)Heap.Alloc(1024);
        if (b == null) return false;
        uint done = 0;
        bool ok = true;
        while (done < count)
        {
            uint k = count - done;
            if (k > 1000) k = 1000;
            for (uint i = 0; i < k; i++) b[i] = (byte)((from + done + i) * 31 + 7);
            int w = Files.WriteKernel(h, b, k);
            if (w != (int)k) { ok = false; break; }
            done += k;
        }
        Heap.Free(b);
        return ok;
    }

    static bool Verify(Handle* h, uint expect)
    {
        byte* b = (byte*)Heap.Alloc(1024);
        if (b == null) return false;
        uint pos = 0;
        bool ok = true;
        while (pos < expect && ok)
        {
            uint want = expect - pos;
            if (want > 1024) want = 1024;
            int got = Files.ReadKernel(h, b, want);
            if (got <= 0) { ok = false; break; }
            for (int i = 0; i < got; i++)
                if (b[i] != (byte)((pos + (uint)i) * 31 + 7)) { ok = false; break; }
            pos += (uint)got;
        }
        if (ok) ok = Files.ReadKernel(h, b, 1) == 0;
        Heap.Free(b);
        return ok;
    }

    static bool Open(string path, Handle* h, char* p, uint size)
    {
        int l = Str(path, p);
        return Files.OpenPath(p, l, h) == 0 && h->Size == size;
    }

    static void WriteTest()
    {
        if (!Writable()) return;
        fails = 0;
        ulong a0 = Fat.Allocs, f0 = Fat.Frees;
        char* p = stackalloc char[96];
        byte* hello = stackalloc byte[16];
        Handle h = default;
        int l, r;

        l = Str("WTEST", p);
        r = Make(p, l, true, &h);
        Chk("mkdir WTEST", r == 0);
        if (r != 0) { Efi.Print("  (leftover from an aborted run? fatrm WTEST/..., then fatrmdir WTEST)\n"); return; }

        string hw = "hello world";
        for (int i = 0; i < hw.Length; i++) hello[i] = (byte)hw[i];
        l = Str("WTEST/small.txt", p);
        r = Make(p, l, false, &h);
        Chk("create 8.3 name (small.txt)", r == 0);
        Chk("write 11 bytes", Files.WriteKernel(&h, hello, 11) == 11 && h.Size == 11);

        l = Str("WTEST/A Long File Name.txt", p);
        r = Make(p, l, false, &h);
        Chk("create long name (needs LFN entries)", r == 0);
        Chk("write 70000 bytes (several clusters)", WriteN(&h, 0, 70000) && h.Size == 70000);

        l = Str("WTEST/A Long File Name 2.txt", p);
        Chk("second long name gets its own ~N alias", Make(p, l, false, &h) == 0);
        l = Str("WTEST/a long file name.txt", p);
        Chk("same name in another case is refused", Make(p, l, false, &h) == Rings.EExist);

        Chk("reopen with different case, size 70000", Open("wtest/a LONG file name.TXT", &h, p, 70000));
        Chk("70000 bytes read back identical", Verify(&h, 70000));

        Chk("open for truncate", Open("WTEST/A Long File Name.txt", &h, p, 70000));
        Chk("truncate to 5000", Files.TruncateKernel(&h, 5000) == 0 && h.Size == 5000);
        Chk("reopen: 5000 bytes, identical", Open("WTEST/A Long File Name.txt", &h, p, 5000) && Verify(&h, 5000));

        Chk("open for append", Open("WTEST/A Long File Name.txt", &h, p, 5000));
        Files.SeekTo(&h, 0, 2);
        Chk("append 3000 bytes", WriteN(&h, 5000, 3000) && h.Size == 8000);
        Chk("reopen: 8000 bytes, identical", Open("WTEST/A Long File Name.txt", &h, p, 8000) && Verify(&h, 8000));

        Chk("open for rewrite", Open("WTEST/A Long File Name.txt", &h, p, 8000));
        Chk("truncate to 0", Files.TruncateKernel(&h, 0) == 0 && h.Size == 0);
        Chk("write 20000 bytes into the emptied file", WriteN(&h, 0, 20000) && h.Size == 20000);

        Chk("remount drops every cache", Fat.Mount(Fat.Part));
        Chk("after remount: 20000 bytes, identical", Open("WTEST/A Long File Name.txt", &h, p, 20000) && Verify(&h, 20000));
        Chk("re-arm writes", Fat.EnableWrites());

        l = Str("WTEST", p);
        Chk("rmdir of a non-empty directory refused", Fat.UnlinkAt(Fat.Gen, Fat.RootCluster, p, l, true) == Rings.ENotEmpty);
        Chk("unlink of a directory refused", Fat.UnlinkAt(Fat.Gen, Fat.RootCluster, p, l, false) == Rings.EType);

        l = Str("WTEST/small.txt", p);
        Chk("unlink small.txt", Fat.UnlinkAt(Fat.Gen, Fat.RootCluster, p, l, false) == 0);
        Chk("unlink it again: no such file", Fat.UnlinkAt(Fat.Gen, Fat.RootCluster, p, l, false) == Rings.ENoEnt);
        Chk("open after unlink fails", Files.OpenPath(p, l, &h) == Rings.ENoEnt);
        l = Str("WTEST/A Long File Name.txt", p);
        Chk("unlink the long-named file", Fat.UnlinkAt(Fat.Gen, Fat.RootCluster, p, l, false) == 0);
        l = Str("WTEST/A Long File Name 2.txt", p);
        Chk("unlink the second one", Fat.UnlinkAt(Fat.Gen, Fat.RootCluster, p, l, false) == 0);
        l = Str("WTEST", p);
        Chk("rmdir WTEST", Fat.UnlinkAt(Fat.Gen, Fat.RootCluster, p, l, true) == 0);
        Chk("WTEST is gone", Files.OpenPath(p, l, &h) == Rings.ENoEnt);

        ulong da = Fat.Allocs - a0, df = Fat.Frees - f0;
        Chk("every cluster allocated was freed", da > 0 && da == df);
        Efi.Print("  clusters allocated "); Efi.PrintDec((uint)da); Efi.Print(", freed "); Efi.PrintDec((uint)df); Efi.Print("\n");
        Efi.Print(fails == 0 ? "  writetest PASS\n" : "  writetest FAIL\n");
        Efi.Print("  now 'writeoff', shut QEMU down and run fsck.fat -n on the image\n");
    }
}
#endif
