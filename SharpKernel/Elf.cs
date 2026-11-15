// Elf.cs - Phase 6: static ELF64 loader and the `run` shell command.
//
// Thread context only (the shell calls it). It never runs on the ring worker, so RingMutex is not held
// across disk reads. Lock order is unchanged: nothing here holds a lock while it calls Files/Fat.
//
// Accepted: ET_EXEC, EM_X86_64, little endian, static (no PT_INTERP / PT_DYNAMIC).
// Every PT_LOAD must lie in [ImageLow, ImageHigh): PML4 slot 1 and above, below the user stack.
// W^X: a segment that is both writable and executable is refused. Segments must not share a page.
// The entry point must lie inside an executable PT_LOAD.
//
// Memory map of a new process:
//   ImageLow .. ImageHigh      the image (owned frames, freed with the address space)
//   StackLow .. StackTop       64 KiB stack, RW + NX, one unmapped guard page below it
//   Rings.SysVa ...            stub / rings / info page, as for every process
//
// Startup frame at rsp (16-byte aligned, SysV):
//   argc | argv[0..argc-1] | NULL | envp: NULL | auxv: AT_PAGESZ 4096, AT_NULL
// Strings sit above it at the top of the stack page. No environment, no TLS (Phase 7).

static unsafe class Elf
{
    public const ulong ImageLow = Rings.UserLow;                       // 0x8000000000
    public const ulong StackTop = Rings.SysVa - 0x1000;
    public const uint StackPages = 16;
    public const ulong StackLow = StackTop - StackPages * 4096UL;
    public const ulong ImageHigh = StackLow - 0x1000;                  // guard page between image and stack

    const uint MaxPhdr = 16;
    const uint MaxImagePages = 8192;                                   // 32 MiB per process image
    const uint MaxArgs = 16;
    const uint MaxArgBytes = 1024;

    public static uint Err;
    public static int OpenErr;                                         // Rings.E* code when Err == 1

    public static string ErrText()
    {
        uint e = Err;
        if (e == 1) return "cannot open file";
        if (e == 2) return "not a regular file";
        if (e == 3) return "not a static ELF64 x86-64 ET_EXEC executable";
        if (e == 4) return "bad program header table";
        if (e == 5) return "segment outside the user image area (link at 0x8000400000)";
        if (e == 6) return "segment is writable and executable";
        if (e == 7) return "segments overlap or share a page (link with -z max-page-size=4096)";
        if (e == 8) return "image too large";
        if (e == 9) return "entry point is not in an executable segment";
        if (e == 10) return "out of memory";
        if (e == 11) return "bad command line (too many or too long arguments)";
        if (e == 12) return "thread create failed";
        if (e == 13) return "file read failed";
        if (e == 14) return "no loadable segments";
        return "unknown error";
    }

    static ulong Fail(Proc* p, uint e)
    {
        Err = e;
        if (p != null) Procs.Destroy(p);
        return 0;
    }

    // ------------------------------------------------------------ helpers

    // Reads exactly n bytes at file offset off into kernel memory.
    static bool ReadExact(FileHandle* h, ulong off, byte* dst, uint n)
    {
        if (n == 0) return true;
        if (off > 0x7FFFFFFF) return false;
        if (Files.SeekTo(h, (long)off, 0) < 0) return false;
        uint done = 0;
        while (done < n)
        {
            int got = Files.ReadKernel(h, dst + done, n - done);
            if (got <= 0) return false;
            done += (uint)got;
        }
        return true;
    }

    // Page-aligned [lo, hi) covered by a PT_LOAD header. False for other types and empty segments.
    static bool LoadRange(byte* p, ulong* lo, ulong* hi)
    {
        if (*(uint*)p != 1) return false;
        ulong va = *(ulong*)(p + 16), msz = *(ulong*)(p + 40);
        if (msz == 0) return false;
        *lo = va & ~0xFFFUL;
        *hi = (va + msz + 0xFFF) & ~0xFFFUL;
        return true;
    }

    // Splits the tail of the command line into NUL-terminated strings (argv[0] = the path as typed).
    static bool ParseArgs(char* c, int n, byte* strs, uint* off, uint* argc, uint* bytes)
    {
        int i = 0;
        uint k = 0, cnt = 0;
        while (true)
        {
            while (i < n && c[i] == ' ') i++;
            if (i >= n) break;
            if (cnt == MaxArgs) return false;
            off[cnt++] = k;
            while (i < n && c[i] != ' ')
            {
                if (k + 2 > MaxArgBytes) return false;             // room for this byte and the NUL
                strs[k++] = (byte)c[i++];
            }
            strs[k++] = 0;
        }
        *argc = cnt;
        *bytes = k;
        return cnt > 0;
    }

    // ------------------------------------------------------------ loader

    // Loads and starts the program named by the first word of c, the other words become argv[1..].
    // Returns the process id, or 0 with Err set. The process id stays valid for Procs.TakeExit.
    public static ulong Start(char* c, int n)
    {
        Err = 0; OpenErr = 0;

        byte* strs = stackalloc byte[1024];
        uint* off = stackalloc uint[16];
        uint argc = 0, ab = 0;
        if (!ParseArgs(c, n, strs, off, &argc, &ab)) return Fail(null, 11);

        int plen = 0;
        while (plen < n && c[plen] != ' ') plen++;
        if (plen > (int)Files.MaxPath) return Fail(null, 11);

        FileHandle fh = default;
        int r = Files.OpenPath(c, plen, &fh);
        if (r != 0) { OpenErr = r; return Fail(null, 1); }
        if (fh.Kind != Files.KFile) return Fail(null, 2);

        // ---- ELF header ----
        byte* eh = stackalloc byte[64];
        if (fh.Size < 64) return Fail(null, 3);
        if (!ReadExact(&fh, 0, eh, 64)) return Fail(null, 13);
        if (*(uint*)eh != 0x464C457Fu || eh[4] != 2 || eh[5] != 1 || eh[6] != 1) return Fail(null, 3);
        if (*(ushort*)(eh + 16) != 2 || *(ushort*)(eh + 18) != 0x3E) return Fail(null, 3);

        ulong entry = *(ulong*)(eh + 24);
        ulong phoff = *(ulong*)(eh + 32);
        uint phent = *(ushort*)(eh + 54);
        uint phnum = *(ushort*)(eh + 56);
        if (phent != 56 || phnum == 0 || phnum > MaxPhdr) return Fail(null, 4);
        if (phoff > fh.Size || phoff + (ulong)phnum * 56 > fh.Size) return Fail(null, 4);

        byte* ph = stackalloc byte[896];                            // MaxPhdr * 56
        if (!ReadExact(&fh, phoff, ph, phnum * 56)) return Fail(null, 13);

        // ---- pass 1: validate everything before allocating anything ----
        uint loads = 0, pages = 0;
        bool entryOk = false;
        for (uint i = 0; i < phnum; i++)
        {
            byte* p = ph + i * 56;
            uint type = *(uint*)p;
            if (type == 2 || type == 3) return Fail(null, 3);       // PT_DYNAMIC / PT_INTERP: static only
            if (type != 1) continue;

            uint fl = *(uint*)(p + 4);
            ulong poff = *(ulong*)(p + 8), va = *(ulong*)(p + 16);
            ulong fsz = *(ulong*)(p + 32), msz = *(ulong*)(p + 40);
            if (msz < fsz) return Fail(null, 4);
            if (msz == 0) continue;
            if (poff > fh.Size || fsz > fh.Size - poff) return Fail(null, 4);
            if (va < ImageLow || va >= ImageHigh || msz > ImageHigh - va) return Fail(null, 5);
            if ((fl & 3) == 3) return Fail(null, 6);

            ulong lo = 0, hi = 0;
            LoadRange(p, &lo, &hi);
            for (uint j = 0; j < i; j++)
            {
                ulong lj = 0, hj = 0;
                if (LoadRange(ph + j * 56, &lj, &hj) && lo < hj && lj < hi) return Fail(null, 7);
            }
            pages += (uint)((hi - lo) / 4096);
            if (pages > MaxImagePages) return Fail(null, 8);
            if ((fl & 1) != 0 && entry >= va && entry - va < msz) entryOk = true;
            loads++;
        }
        if (loads == 0) return Fail(null, 14);
        if (!entryOk) return Fail(null, 9);

        // ---- pass 2: build the process ----
        Proc* proc = Procs.Create();
        if (proc == null) return Fail(null, 10);
        ulong id = proc->Id;                                        // proc may be gone once the thread dies

        for (uint i = 0; i < phnum; i++)
        {
            byte* p = ph + i * 56;
            ulong lo = 0, hi = 0;
            if (!LoadRange(p, &lo, &hi)) continue;

            uint fl = *(uint*)(p + 4);
            ulong poff = *(ulong*)(p + 8), va = *(ulong*)(p + 16), fsz = *(ulong*)(p + 32);
            bool wr = (fl & 2) != 0, ex = (fl & 1) != 0;

            for (ulong pg = lo; pg < hi; pg += 4096)
            {
                ulong fr = Procs.MapNewX(proc, pg, wr, ex);         // zeroed, owned
                if (fr == 0) return Fail(proc, 10);

                // file bytes that land in this page (the rest, including .bss, stays zero)
                ulong s = pg > va ? pg : va;
                ulong e = pg + 4096;
                if (e > va + fsz) e = va + fsz;
                if (s < e && !ReadExact(&fh, poff + (s - va), (byte*)(fr + (s - pg)), (uint)(e - s)))
                    return Fail(proc, 13);
            }
        }

        // ---- stack ----
        ulong topFrame = 0;
        for (uint i = 0; i < StackPages; i++)
        {
            ulong fr = Procs.MapNewX(proc, StackLow + i * 4096UL, true, false);
            if (fr == 0) return Fail(proc, 10);
            if (i == StackPages - 1) topFrame = fr;
        }

        // ---- startup frame (all of it lives in the top stack page; the kernel writes via the identity map) ----
        ulong baseVa = StackTop - 4096;
        ulong strBase = StackTop - ab;
        ulong sp0 = strBase & ~15UL;
        uint words = argc + 7;                                      // argc, argv[argc+1], envp NULL, 2 auxv pairs
        ulong sp = (sp0 - (ulong)words * 8) & ~15UL;
        if (StackTop - sp > 4096) return Fail(proc, 11);

        byte* t = (byte*)(topFrame + (strBase - baseVa));
        for (uint k = 0; k < ab; k++) t[k] = strs[k];

        ulong* w = (ulong*)(topFrame + (sp - baseVa));
        w[0] = argc;
        for (uint k = 0; k < argc; k++) w[1 + k] = strBase + off[k];
        w[1 + argc] = 0;                                            // argv terminator
        w[2 + argc] = 0;                                            // envp terminator (empty environment)
        w[3 + argc] = 6; w[4 + argc] = 4096;                        // AT_PAGESZ
        w[5 + argc] = 0; w[6 + argc] = 0;                           // AT_NULL

        Thread* th = Sched.CreateUserIn(proc, entry, sp, 0);
        if (th == null) return Fail(proc, 12);
        return id;
    }

    // ------------------------------------------------------------ shell: run <path> [args...]

    public static bool Handle(char* cmd, int n)
    {
        int a = NvmeShell.Arg(cmd, n, "run");
        if (a < 0) return false;
        if (a >= n) { Efi.Print("  usage: run <path> [args...]   (needs 'mount <part#>' first)\n"); return true; }
        Run(cmd + a, n - a);
        return true;
    }

    static void Run(char* c, int n)
    {
        ulong id = Start(c, n);
        if (id == 0)
        {
            Efi.Print("  run failed: ");
            if (Err == 1) Efi.Print(Rings.ErrName(OpenErr)); else Efi.Print(ErrText());
            Efi.Print("\n");
            return;
        }

        Efi.Print("  process "); Efi.PrintDec((uint)id); Efi.Print(" started\n");

        ulong code = 0;
        for (int w = 0; w < 6000; w++)                              // wait up to 60 s
        {
            uint kind = Procs.TakeExit(id, &code);
            if (kind != 0)
            {
                if (kind == 1) { Efi.Print("  process "); Efi.PrintDec((uint)id); Efi.Print(" exited, code "); Efi.PrintDec((uint)code); Efi.Print("\n"); }
                else { Efi.Print("  process "); Efi.PrintDec((uint)id); Efi.Print(" killed (fault or ring violation, see above)\n"); }
                return;
            }
            Sched.Sleep(10);
        }
        Efi.Print("  still running after 60 s (see 'ps')\n");
    }
}