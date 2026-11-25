// NvmeShell.cs - shell commands for the read-only disk stack: nvme, nvmeread, parts, fatls, fatcat.
//
// Hooked into Shell.Execute with one line (see NVME.md): NvmeShell.Handle returns true when it
// recognised and ran the command. Nothing is touched at boot: the controller is only
// initialised when you type 'nvme'.

static unsafe class NvmeShell
{
    // ------------------------------------------------------------ parsing

    // If `c` starts with the word `w` (followed by end or a space), returns the index of the
    // first argument character (n if there are none), else -1.
    public static int Arg(char* c, int n, string w)
    {
        int len = w.Length;
        if (n < len) return -1;
        for (int i = 0; i < len; i++)
            if (c[i] != w[i]) return -1;
        if (n == len) return n;
        if (c[len] != ' ') return -1;
        int p = len;
        while (p < n && c[p] == ' ') p++;
        return p;
    }

    static int HexVal(char ch)
    {
        if (ch >= '0' && ch <= '9') return ch - '0';
        if (ch >= 'a' && ch <= 'f') return ch - 'a' + 10;
        if (ch >= 'A' && ch <= 'F') return ch - 'A' + 10;
        return -1;
    }

    // Decimal or 0x-hex number starting at *p (leading spaces skipped). Advances *p.
    public static bool Num(char* c, int n, int* p, ulong* v)
    {
        int i = *p;
        while (i < n && c[i] == ' ') i++;

        ulong r = 0;
        int digits = 0;
        if (i + 1 < n && c[i] == '0' && (c[i + 1] == 'x' || c[i + 1] == 'X'))
        {
            i += 2;
            while (i < n)
            {
                int h = HexVal(c[i]);
                if (h < 0) break;
                r = (r << 4) | (ulong)h;
                i++; digits++;
            }
        }
        else
        {
            while (i < n && c[i] >= '0' && c[i] <= '9')
            {
                r = r * 10 + (ulong)(c[i] - '0');
                i++; digits++;
            }
        }
        if (digits == 0) return false;
        *p = i;
        *v = r;
        return true;
    }

#if USERDISK
    public static bool Handle(char* cmd, int n)
    {
        if (Arg(cmd, n, "nvme") >= 0 || Arg(cmd, n, "nvmeread") >= 0 || Arg(cmd, n, "parts") >= 0 ||
            Arg(cmd, n, "fatls") >= 0 || Arg(cmd, n, "fatcat") >= 0 || Arg(cmd, n, "mount") >= 0 ||
            Arg(cmd, n, "writeon") >= 0 || Arg(cmd, n, "writeoff") >= 0 || Arg(cmd, n, "sync") >= 0 ||
            Arg(cmd, n, "fatwrite") >= 0 || Arg(cmd, n, "fatmkdir") >= 0 || Arg(cmd, n, "fatrm") >= 0 ||
            Arg(cmd, n, "fatrmdir") >= 0 || Arg(cmd, n, "writetest") >= 0 ||
            Arg(cmd, n, "fatls2") >= 0 || Arg(cmd, n, "fatcat2") >= 0 || Arg(cmd, n, "fattest") >= 0 ||
            Arg(cmd, n, "ring3file") >= 0 || Arg(cmd, n, "ring3dir") >= 0 ||
            Arg(cmd, n, "ring3filebad") >= 0 || Arg(cmd, n, "ring3filekill") >= 0)
        {
            Efi.Print("  no disk driver in this kernel (USERDISK build)\n");
            return true;
        }
        return false;
    }
#else    // ------------------------------------------------------------ dispatch

    public static bool Handle(char* cmd, int n)
    {
        int a = Arg(cmd, n, "nvme");
        if (a >= 0) { NvmeCmd(cmd + a, n - a); return true; }

        a = Arg(cmd, n, "nvmeread");
        if (a >= 0) { NvmeRead(cmd + a, n - a); return true; }

        a = Arg(cmd, n, "parts");
        if (a >= 0) { Parts(); return true; }

        a = Arg(cmd, n, "fatls");
        if (a >= 0) { FatLs(cmd + a, n - a); return true; }

        a = Arg(cmd, n, "fatcat");
        if (a >= 0) { FatCat(cmd + a, n - a); return true; }

        return false;
    }

    // ------------------------------------------------------------ nvme [n]

    static void NvmeCmd(char* c, int n)
    {
        uint idx = 0;
        int p = 0;
        ulong v = 0;
        if (Num(c, n, &p, &v)) idx = (uint)v;

        uint count = Nvme.Count();
        Efi.Print("  NVMe controllers: "); Efi.PrintDec(count); Efi.Print("\n");
        if (count == 0)
        {
            if (Nvme.RaidSeen != 0)
            {
                Efi.Print("  but "); Efi.PrintDec(Nvme.RaidSeen);
                Efi.Print(" RAID/RST controller(s) (01:04): set the BIOS storage mode to AHCI\n");
            }
            else Efi.Print("  check 'pci': the drive may be hidden behind Intel VMD\n");
            return;
        }

        if (!Nvme.Ready || Nvme.Index != idx)
        {
            if (!Nvme.Init(idx))
            {
                Efi.Print("  init failed: "); Efi.Print(Nvme.ErrText());
                if (Nvme.Err == 21) { Efi.Print(" (status "); Pci.HexN(Nvme.LastStatus, 3); Efi.Print(")"); }
                Efi.Print("\n");
                return;
            }
        }
        Nvme.Dump();
    }

    // ------------------------------------------------------------ nvmeread <lba>

    static void NvmeRead(char* c, int n)
    {
        if (!Nvme.Ready) { Efi.Print("  run 'nvme' first\n"); return; }

        int p = 0;
        ulong lba = 0;
        if (!Num(c, n, &p, &lba)) { Efi.Print("  usage: nvmeread <lba>   (decimal or 0x...)\n"); return; }

        uint bs = Nvme.LbaSize;
        byte* buf = (byte*)Heap.Alloc(bs);
        if (buf == null) { Efi.Print("  out of memory\n"); return; }

        if (!Nvme.ReadBytes(lba * bs, bs, buf))
        {
            Efi.Print("  read failed: "); Efi.Print(Nvme.ErrText()); Efi.Print("\n");
            Heap.Free(buf);
            return;
        }

        Efi.Print("  lba "); Efi.PrintHex(lba); Efi.Print(", "); Efi.PrintDec(bs); Efi.Print(" bytes");
        if (bs > 512) Efi.Print(" (first 512 shown)");
        Efi.Print("\n");
        Hexdump(buf, bs > 512 ? 512u : bs);
        Heap.Free(buf);
    }

    static void Hexdump(byte* b, uint n)
    {
        char* a = stackalloc char[20];
        uint lines = 0;
        for (uint o = 0; o < n; o += 16)
        {
            Efi.Print("  "); Pci.HexN(o, 4); Efi.Print("  ");
            for (uint i = 0; i < 16; i++)
            {
                if (o + i < n) { Pci.HexN(b[o + i], 2); Efi.Print(" "); }
                else Efi.Print("   ");
                if (i == 7) Efi.Print(" ");

                byte ch = (o + i < n) ? b[o + i] : (byte)' ';
                a[i] = (ch >= 32 && ch < 127) ? (char)ch : '.';
            }
            a[16] = '\0';
            Efi.Print(" |"); Efi.PrintRaw(a); Efi.Print("|\n");

            lines++;
            if (lines % 22 == 0 && o + 16 < n)
            {
                Efi.Print("  -- press a key --");
                Efi.WaitKey();
                Efi.Print("\r                  \r");
            }
        }
    }

    // ------------------------------------------------------------ parts

    static void Parts()
    {
        if (!Nvme.Ready) { Efi.Print("  run 'nvme' first\n"); return; }
        if (!Gpt.Load()) { Efi.Print("  GPT: "); Efi.Print(Gpt.ErrText()); Efi.Print("\n"); return; }
        Gpt.Dump();
    }

    // ------------------------------------------------------------ fatls / fatcat

    public static bool Mount(uint part)
    {
        if (!Nvme.Ready) { Efi.Print("  run 'nvme' first\n"); return false; }
        if (!Gpt.Valid && !Gpt.Load()) { Efi.Print("  GPT: "); Efi.Print(Gpt.ErrText()); Efi.Print("\n"); return false; }
        if (Fat.Mounted && Fat.Part == part) return true;

        if (!Fat.Mount(part))
        {
            Efi.Print("  mount failed: "); Efi.Print(Fat.ErrText()); Efi.Print("\n");
            return false;
        }
        Fat.Dump();
        return true;
    }

    static void FatLs(char* c, int n)
    {
        int p = 0;
        ulong v = 0;
        if (!Num(c, n, &p, &v) || v == 0)
        {
            Efi.Print("  usage: fatls <partition#> [path]   (numbers come from 'parts')\n");
            return;
        }
        if (!Mount((uint)v)) return;

        while (p < n && c[p] == ' ') p++;
        FatEnt ent = default;
        if (!Fat.Lookup(c + p, n - p, &ent))
        {
            Efi.Print("  "); Efi.Print(Fat.ErrText()); Efi.Print("\n");
            return;
        }
        if ((ent.Attr & 0x10) == 0) { Efi.Print("  not a directory (try fatcat)\n"); return; }
        Fat.List(ent.Cluster);
    }

    static void FatCat(char* c, int n)
    {
        const uint Max = 8192;

        int p = 0;
        ulong v = 0;
        if (!Num(c, n, &p, &v) || v == 0)
        {
            Efi.Print("  usage: fatcat <partition#> <path>\n");
            return;
        }
        while (p < n && c[p] == ' ') p++;
        if (p >= n) { Efi.Print("  usage: fatcat <partition#> <path>\n"); return; }
        if (!Mount((uint)v)) return;

        FatEnt ent = default;
        if (!Fat.Lookup(c + p, n - p, &ent))
        {
            Efi.Print("  "); Efi.Print(Fat.ErrText()); Efi.Print("\n");
            return;
        }
        if ((ent.Attr & 0x10) != 0) { Efi.Print("  is a directory (try fatls)\n"); return; }

        byte* buf = (byte*)Heap.Alloc(Max);
        if (buf == null) { Efi.Print("  out of memory\n"); return; }

        uint got = 0;
        if (!Fat.ReadFile(&ent, buf, Max, &got))
        {
            Efi.Print("  read failed: "); Efi.Print(Fat.ErrText()); Efi.Print("\n");
            Heap.Free(buf);
            return;
        }

        char* ob = stackalloc char[132];
        int k = 0;
        for (uint i = 0; i < got; i++)
        {
            byte ch = buf[i];
            char o;
            if (ch == (byte)'\n') o = '\n';
            else if (ch == (byte)'\r') continue;
            else if (ch == (byte)'\t') o = ' ';
            else if (ch >= 32 && ch < 127) o = (char)ch;
            else o = '.';

            ob[k++] = o;
            if (k == 128) { ob[k] = '\0'; Efi.PrintRaw(ob); k = 0; }
        }
        ob[k] = '\0';
        Efi.PrintRaw(ob);

        Efi.Print("\n");
        if (ent.Size > got)
        {
            Efi.Print("  ... truncated: "); Efi.PrintDec(got); Efi.Print(" of ");
            Efi.PrintDec(ent.Size); Efi.Print(" bytes shown\n");
        }
        Heap.Free(buf);
    }
#endif
}
