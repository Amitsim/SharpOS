using System;

namespace UserSpace.Fstool;

// Client for fatd.   fstool.elf ls|cat <path>   and, on a writable volume (Phase 4c):
//   write <path> <text...>   fill <path> <KiB>   mkdir <path>   rm <path>   rmdir <path>   sync
// slot 0 = a channel to fatd (init makes it with OpConnect and moves it here).

static unsafe class Program
{
    static bool Is(byte* a, string s)
    {
        int i = 0;
        for (; i < s.Length; i++) if (a[i] != (byte)s[i]) return false;
        return a[i] == 0;
    }

    static void Fail(string what, int rc)
    {
        Sys.Print("fstool: "); Sys.Print(what); Sys.Print(" failed: "); Sys.PrintI(rc); Sys.Print("\n");
        Sys.Exit(1);
    }

    static uint ParseUint(byte* s)
    {
        uint v = 0;
        while (*s >= (byte)'0' && *s <= (byte)'9') { v = v * 10 + (uint)(*s - (byte)'0'); s++; }
        return v;
    }

    // write <path> <text...> | fill <path> <KiB> | mkdir <path> | rm <path> | rmdir <path> | sync
    static void Mutate(FsConn* fc, byte* path)
    {
        byte* cmd = Sys.Argv[1];
        if (fc->Rw == 0) Fail("the volume is read-only", Abi.ERoFs);
        if (Is(cmd, "sync")) { int sr = FsClient.Sync(fc); if (sr < 0) Fail("sync", sr); Sys.Print("synced\n"); Sys.Exit(0); }

        byte* leaf = null;
        uint ll = 0;
        int parent = FsClient.OpenParent(fc, path, &leaf, &ll);
        if (parent < 0) Fail("parent directory", parent);

        if (Is(cmd, "mkdir"))
        {
            int n = FsClient.Create(fc, (uint)parent, leaf, ll, true);
            if (n < 0) Fail("mkdir", n);
            FsClient.Close(fc, (uint)n);
        }
        else if (Is(cmd, "rm") || Is(cmd, "rmdir"))
        {
            int r = FsClient.Unlink(fc, (uint)parent, leaf, ll, Is(cmd, "rmdir"));
            if (r < 0) Fail(Is(cmd, "rm") ? "rm" : "rmdir", r);
        }
        else
        {
            ulong sz = 0;
            uint at = 0;
            int node = FsClient.Lookup(fc, (uint)parent, leaf, ll, &sz, &at);
            if (node == Abi.ENoEnt) node = FsClient.Create(fc, (uint)parent, leaf, ll, false);
            else if (node >= 0 && sz != 0)
            {
                int tr = FsClient.Truncate(fc, (uint)node, 0);
                if (tr < 0) Fail("truncate", tr);
            }
            if (node < 0) Fail("create", node);

            if (Is(cmd, "fill"))
            {
                uint kib = Sys.Argc >= 4 ? ParseUint(Sys.Argv[3]) : 1;
                byte* blk = stackalloc byte[4096];
                ulong off = 0;
                for (uint k = 0; k < kib; k += 4)
                {
                    for (int i = 0; i < 4096; i++) blk[i] = (byte)('A' + ((off / 4096) % 26));    // block number as a letter
                    uint n = (kib - k) < 4 ? (kib - k) * 1024 : 4096;
                    int w = FsClient.Write(fc, (uint)node, off, blk, n);
                    if (w != (int)n) Fail("write", w);
                    off += n;
                }
                Sys.PrintI((long)off); Sys.Print(" bytes written\n");
            }
            else
            {
                byte* buf = stackalloc byte[512];
                int n = 0;
                for (int a = 3; a < Sys.Argc; a++)
                {
                    if (a > 3) buf[n++] = (byte)' ';
                    for (byte* t = Sys.Argv[a]; *t != 0 && n < 500; t++) buf[n++] = *t;
                }
                buf[n++] = (byte)'\n';
                int w = FsClient.Write(fc, (uint)node, 0, buf, (uint)n);
                if (w != n) Fail("write", w);
                Sys.PrintI(w); Sys.Print(" bytes written\n");
            }
            FsClient.Close(fc, (uint)node);
        }
        if (parent != 0) FsClient.Close(fc, (uint)parent);
        Sys.Exit(0);
    }

    static void Main()
    {
        Sys.InitArgs();
        if (Sys.Argc < 2) { Sys.Print("usage: fstool ls|cat <path>\n"); Sys.Exit(2); }

        FsConn fc = default;
        int rc = FsClient.Attach(&fc, 0, 17);
        if (rc < 0) { Sys.Print("fstool: attach failed "); Sys.PrintI(rc); Sys.Print("\n"); Sys.Exit(1); }

        byte* empty = stackalloc byte[1];
        empty[0] = 0;
        byte* path = Sys.Argc >= 3 ? Sys.Argv[2] : empty;

        byte* c1 = Sys.Argv[1];
        if (Is(c1, "write") || Is(c1, "fill") || Is(c1, "mkdir") || Is(c1, "rm") || Is(c1, "rmdir") || Is(c1, "sync")) Mutate(&fc, path);

        ulong size = 0;
        uint attr = 0;
        int node = FsClient.Open(&fc, path, &size, &attr);
        if (node < 0) { Sys.Print("fstool: cannot open: "); Sys.PrintI(node); Sys.Print("\n"); Sys.Exit(1); }

        if (Is(Sys.Argv[1], "ls"))
        {
            if ((attr & 0x10) == 0) { Sys.Print("fstool: not a directory\n"); Sys.Exit(1); }
            byte* rec = stackalloc byte[272];
            ulong cookie = 0;
            int n = 0;
            while (FsClient.ReadDir(&fc, (uint)node, &cookie, rec) == 1)
            {
                uint a = *(uint*)(rec + 4);
                if ((a & 0x10) != 0) Sys.Print("  <DIR>  ");
                else { Sys.Print("  "); Sys.PrintI(*(uint*)rec); Sys.Print("  "); }
                Sys.Print(rec + 12);
                Sys.Print("\n");
                n++;
            }
            Sys.PrintI(n); Sys.Print(" entries\n");
        }
        else if (Is(Sys.Argv[1], "cat"))
        {
            if ((attr & 0x10) != 0) { Sys.Print("fstool: is a directory\n"); Sys.Exit(1); }
            byte* buf = stackalloc byte[2048];
            ulong off = 0;
            while (true)
            {
                int got = FsClient.Read(&fc, (uint)node, off, buf, 2048);
                if (got < 0) { Sys.Print("fstool: read failed "); Sys.PrintI(got); Sys.Print("\n"); Sys.Exit(1); }
                if (got == 0) break;
                Sys.Write(buf, got);
                off += (ulong)got;
            }
            Sys.Print("\n");
        }
        else { Sys.Print("fstool: ls, cat, write, fill, mkdir, rm, rmdir or sync\n"); Sys.Exit(2); }

        FsClient.Close(&fc, (uint)node);
        Sys.Exit(0);
    }
}