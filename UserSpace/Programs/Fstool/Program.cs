using System;

namespace UserSpace.Fstool;

static unsafe class Program
{
    static bool Is(byte* a, string s)
    {
        int i = 0;
        for (; i < s.Length; i++) if (a[i] != (byte)s[i]) return false;
        return a[i] == 0;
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
        else { Sys.Print("fstool: ls or cat\n"); Sys.Exit(2); }

        FsClient.Close(&fc, (uint)node);
        Sys.Exit(0);
    }
}