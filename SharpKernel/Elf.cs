// Elf.cs - Phase 6 + Phase 7: static ELF64 loader and the `run` / `link` shell commands.
//
// Thread context only (the shell calls it). It never runs on the ring worker, so RingMutex is not held
// across disk reads. Lock order is unchanged: nothing here holds a lock while it calls Files/Fat.
//
// Accepted: ET_EXEC, EM_X86_64, little endian, static (no PT_INTERP / PT_DYNAMIC).
// Every PT_LOAD must lie in [ImageLow, ImageHigh): PML4 slot 1 and above, below the TLS area.
// W^X: a segment that is both writable and executable is refused. Segments must not share a page.
// The entry point must lie inside an executable PT_LOAD.
//
// Memory map of a new process:
//   ImageLow .. ImageHigh      the image (owned frames, freed with the address space)
//   TlsVa .. TlsTop            only if the ELF has PT_TLS: 16 pages RW + NX, guard page above and below.
//                              Thread pointer (FS_BASE) = TlsVa + 15 pages, its first word points to itself
//                              (x86-64 TLS variant II), the .tdata/.tbss block sits right below it.
//   StackLow .. StackTop       64 KiB stack, RW + NX, one unmapped guard page below it
//   Rings.SysVa ...            stub / rings / info page, as for every process
// Every page above is charged to the process quota (Proc.Quota).
//
// Authority (Phase 7): a new process gets NO ambient file access. What it can touch is exactly what the
// launcher hands it:
//   run [-r] <path> [args...]
//   An argument that starts with '@' becomes a startup handle at slots 0, 1, 2, ... in order (argv shows
//   the name without the '@'):
//       @name         the file or directory `name`, opened here (the shell is trusted)
//       @:input       a channel that receives keyboard events, and the keyboard focus (see Input.cs)
//       @:link        the channel end made by `link` (see below)
//   -r also gives the child the old ambient OpOpen (path from the volume root), a stopgap for old programs.
//
//   link <command A> -- <command B>
//   Starts both programs connected by one channel. Each side puts `@:link` where it wants its end, e.g.
//       link ping.elf @:link -- pong.elf @:link
//
// Startup frame at rsp (16-byte aligned, SysV):
//   argc | argv[0..argc-1] | NULL | envp: NULL | auxv: AT_PAGESZ 4096, AT_HANDLES count, AT_NULL
// AT_HANDLES (0x100, private) is the number of startup handles, which occupy slots 0..count-1.
// Strings sit above it at the top of the stack page. No environment.

unsafe struct ElfLaunch
{
    public Handle* Fh;
    public byte* Strs;
    public uint* Off;
    public uint Argc;
    public uint ArgBytes;
    public Handle* Handles;
    public byte* Kinds;
    public uint HandleCount;
    public int InputSlot;
    public bool Ambient;
    public Proc* Parent;
    public uint* ParentSlots;
    public uint* ParentMasks;
    public ulong Quota;
}

static unsafe class Elf
{
    public const ulong ImageLow = Rings.UserLow;                       // 0x8000000000
    public const ulong StackTop = Rings.SysVa - 0x1000;
    public const uint StackPages = 16;
    public const ulong StackLow = StackTop - StackPages * 4096UL;
    public const ulong TlsPages = 16;
    public const ulong TlsTop = StackLow - 0x1000;                     // guard page between TLS and stack
    public const ulong TlsVa = TlsTop - TlsPages * 4096UL;
    public const ulong ImageHigh = TlsVa - 0x1000;                     // guard page between image and TLS
    public const ulong StartBlockVa = StackTop - 8;                    // last word of the stack page: the initial rsp

    public const ulong AtPageSz = 6, AtHandles = 0x100;

    const uint MaxPhdr = 16;
    const uint MaxImagePages = 8192;                                   // 32 MiB per process image
    const uint MaxArgs = 16;
    const uint MaxArgBytes = 1024;

    public static uint Err;
    public static int OpenErr;                                         // Rings.E* code when Err == 1 or 15
    public static Handle PendingLink;                                  // set by `link` for the next Start
    public static bool PendingInit;                                    // set by InitLauncher for the next Start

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
        if (e == 10) return "out of memory (or over the process quota)";
        if (e == 11) return "bad command line (too many or too long arguments)";
        if (e == 12) return "thread create failed";
        if (e == 13) return "file read failed";
        if (e == 14) return "no loadable segments";
        if (e == 15) return "cannot open a @handle argument";
        if (e == 16) return "too many @handle arguments";
        if (e == 17) return "TLS segment too large (max 60 KiB) or badly aligned";
        if (e == 18) return "unknown or repeated @: handle (known: @:input, @:link, once each)";
        if (e == 19) return "@:link only works inside the 'link' command";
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
    static bool ReadExact(Handle* h, ulong off, byte* dst, uint n)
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
    // A token that starts with '@' (not argv[0]) is a handle argument: the '@' is dropped from the
    // string and bit i of *hmask is set.
    static bool ParseArgs(char* c, int n, byte* strs, uint* off, uint* argc, uint* bytes, uint* hmask)
    {
        int i = 0;
        uint k = 0, cnt = 0, mask = 0;
        while (true)
        {
            while (i < n && c[i] == ' ') i++;
            if (i >= n) break;
            if (cnt == MaxArgs) return false;

            if (c[i] == '@')
            {
                if (cnt == 0) return false;                        // the program itself is not a handle
                i++;
                if (i >= n || c[i] == ' ') return false;           // "@" with no name
                mask |= 1u << (int)cnt;
            }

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
        *hmask = mask;
        return cnt > 0;
    }

    static bool StrIs(byte* s, string w)
    {
        for (int i = 0; i < w.Length; i++)
            if (s[i] != (byte)w[i]) return false;
        return s[w.Length] == 0;
    }

    // ------------------------------------------------------------ loader

    // Old signature, kept for callers outside this file: ambient access, as before Phase 7.
    public static ulong Start(char* c, int n) => Start(c, n, true);

    // Loads and starts the program named by the first word of c, the other words become argv[1..].
    // Words starting with '@' are opened here and handed over as startup handles.
    // Returns the process id, or 0 with Err set. The process id stays valid for Procs.TakeExit.
    public static ulong Start(char* c, int n, bool ambient)
    {
        Err = 0; OpenErr = 0;

        byte* strs = stackalloc byte[1024];
        uint* off = stackalloc uint[16];
        uint argc = 0, ab = 0, hmask = 0;
        if (!ParseArgs(c, n, strs, off, &argc, &ab, &hmask)) return Fail(null, 11);

        uint nh = 0;
        for (uint i = 1; i < argc; i++)
            if ((hmask & (1u << (int)i)) != 0) nh++;
        if (nh > Handles.Max) return Fail(null, 16);

        int plen = 0;
        while (plen < n && c[plen] != ' ') plen++;
        if (plen > (int)Files.MaxPath) return Fail(null, 11);

        Handle fh = default;
        int r = Files.OpenPath(c, plen, &fh);
        if (r != 0) { OpenErr = r; return Fail(null, 1); }
        if (!fh.Is(HandleKind.File)) return Fail(null, 2);

        // ---- startup handles: files and directories are opened now (plain data, nothing to undo);
        //      channels are made later, once the process exists ----
        byte* ihb = stackalloc byte[16 * 56];               // 16 * sizeof(Handle); bytes avoid the checked multiply
        Handle* ih = (Handle*)ihb;
        
        byte* kind = stackalloc byte[16];                           // 0 file/dir, 1 @:input, 2 @:link
        char* pc = stackalloc char[272];
        uint hk = 0;
        int inputSlot = -1, linkSlot = -1;
        for (uint i = 1; i < argc; i++)
        {
            if ((hmask & (1u << (int)i)) == 0) continue;

            byte* s = strs + off[i];
            kind[hk] = 0;
            ih[hk] = default;
            if (s[0] == (byte)':')
            {
                if (StrIs(s, ":input") && inputSlot < 0) { kind[hk] = 1; inputSlot = (int)hk; }
                else if (StrIs(s, ":link") && linkSlot < 0)
                {
                    if (PendingLink.Is(HandleKind.None)) return Fail(null, 19);
                    kind[hk] = 2; linkSlot = (int)hk;
                }
                else return Fail(null, 18);
                hk++;
                continue;
            }
            bool rw = false;
            if (s[0] == (byte)'+') { rw = true; s++; }          // "@+name": the child may write

            uint len = 0;
            while (s[len] != 0) len++;
            if (len > Files.MaxPath) return Fail(null, 11);
            for (uint k = 0; k < len; k++) pc[k] = (char)s[k];

            int hr = Files.OpenPathRw(pc, (int)len, &ih[hk], rw);
            if (hr != 0) { OpenErr = hr; return Fail(null, 15); }
            hk++;
        }

        ElfLaunch l = default;
        l.Fh = &fh;
        l.Strs = strs;
        l.Off = off;
        l.Argc = argc;
        l.ArgBytes = ab;
        l.Handles = ih;
        l.Kinds = kind;
        l.HandleCount = hk;
        l.InputSlot = inputSlot;
        l.Ambient = ambient;

        Channel* ic = null;
        ulong id = Build(&l, &ic, null, null);
        if (id != 0 && ic != null)
        {
            Input.SetFocus(ic);
        }

        return id;
    }

    // The loader proper. fh = the opened ELF. kind[k] says where startup handle k comes from:
    //   0 = ih[k] (opened by Start), 1 = @:input (kernel channel, only if inputSlot >= 0),
    //   2 = PendingLink, 3 = moved/copied from parent->Handles[pslot[k]] with rights & pmask[k].
    // Returns the process id or 0 with Err set. *icOut = the kernel end of the input channel, for Start to focus.
    public static ulong Build(
        ElfLaunch* l,
        Channel** icOut,
        ProcRef** refOut,
        uint* errOut)
    {
        Mutex* m = Locks.LoadMutex();                   // Err / PendingLink / PendingInit are loader-global
        Mutex.Acquire(m);
        ulong id = BuildLocked(l, icOut, refOut);
        if (errOut != null)
        {
            *errOut = Err;
        }

        Mutex.Release(m);
        return id;
    }

    public static ulong BuildLocked(
        ElfLaunch* l,
        Channel** icOut,
        ProcRef** refOut)
    {
        if (refOut != null)
        {
            *refOut = null;
        }

        *icOut = null;

        Handle* fh = l->Fh;
        byte* strs = l->Strs;
        uint* off = l->Off;
        uint argc = l->Argc;
        uint ab = l->ArgBytes;
        Handle* ih = l->Handles;
        byte* kind = l->Kinds;
        uint hk = l->HandleCount;
        int inputSlot = l->InputSlot;
        bool ambient = l->Ambient;
        Proc* parent = l->Parent;
        uint* pslot = l->ParentSlots;
        uint* pmask = l->ParentMasks;
        ulong quota = l->Quota;
        // ---- ELF header ----
        byte* eh = stackalloc byte[64];
        if (fh->Size < 64) return Fail(null, 3);
        if (!ReadExact(fh, 0, eh, 64)) return Fail(null, 13);
        if (*(uint*)eh != 0x464C457Fu || eh[4] != 2 || eh[5] != 1 || eh[6] != 1) return Fail(null, 3);
        if (*(ushort*)(eh + 16) != 2 || *(ushort*)(eh + 18) != 0x3E) return Fail(null, 3);

        ulong entry = *(ulong*)(eh + 24);
        ulong phoff = *(ulong*)(eh + 32);
        uint phent = *(ushort*)(eh + 54);
        uint phnum = *(ushort*)(eh + 56);
        if (phent != 56 || phnum == 0 || phnum > MaxPhdr) return Fail(null, 4);
        if (phoff > fh->Size || phoff + (ulong)phnum * 56 > fh->Size) return Fail(null, 4);

        byte* ph = stackalloc byte[896];                            // MaxPhdr * 56
        if (!ReadExact(fh, phoff, ph, phnum * 56)) return Fail(null, 13);

        // ---- pass 1: validate everything before allocating anything ----
        uint loads = 0, pages = 0;
        bool entryOk = false;
        bool haveTls = false;
        ulong tlsOff = 0, tlsFsz = 0, tlsMsz = 0, tlsAl = 1;
        for (uint i = 0; i < phnum; i++)
        {
            byte* p = ph + i * 56;
            uint type = *(uint*)p;
            if (type == 2 || type == 3) return Fail(null, 3);       // PT_DYNAMIC / PT_INTERP: static only

            if (type == 7)                                          // PT_TLS
            {
                ulong toff = *(ulong*)(p + 8), tfsz = *(ulong*)(p + 32), tmsz = *(ulong*)(p + 40), tal = *(ulong*)(p + 48);
                if (haveTls) return Fail(null, 4);
                if (tmsz < tfsz || tmsz > (TlsPages - 1) * 4096) return Fail(null, 17);
                if (tal > 4096 || (tal & (tal - 1)) != 0) return Fail(null, 17);
                if (toff > fh->Size || tfsz > fh->Size - toff) return Fail(null, 4);
                haveTls = true;
                tlsOff = toff; tlsFsz = tfsz; tlsMsz = tmsz; tlsAl = tal == 0 ? 1 : tal;
                continue;
            }
            if (type != 1) continue;

            uint fl = *(uint*)(p + 4);
            ulong poff = *(ulong*)(p + 8), va = *(ulong*)(p + 16);
            ulong fsz = *(ulong*)(p + 32), msz = *(ulong*)(p + 40);
            if (msz < fsz) return Fail(null, 4);
            if (msz == 0) continue;
            if (poff > fh->Size || fsz > fh->Size - poff) return Fail(null, 4);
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
        if (refOut != null) { *refOut = proc->Ref; Cpu.Xadd(&proc->Ref->Refs, 1u); }

        proc->Ambient = ambient ? 1u : 0u;
        if (PendingInit) { proc->Trusted = 1; PendingInit = false; }
        if (parent != null)
        {
            proc->ParentId = parent->Id;
            proc->Quota = quota;                                       // the image is charged against the child's quota
            proc->Reserved = quota;
            Cpu.Xadd(&parent->Pages, quota);                                    // refunded in Rings.Unregister
        }
        for (uint k = 0; k < hk; k++)
        {
            if (kind[k] == 0) proc->Handles[k] = ih[k];
            else if (kind[k] == 2) { proc->Handles[k] = PendingLink; PendingLink = default; }   // the process owns it now
            else if (kind[k] == 3) Handles.Transfer(parent->Handles + pslot[k], proc->Handles + k, (Right)pmask[k]);
        }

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
                ulong fr = Procs.MapNewX(proc, pg, wr, ex);         // zeroed, owned, charged to the quota
                if (fr == 0) return Fail(proc, 10);

                // file bytes that land in this page (the rest, including .bss, stays zero)
                ulong s2 = pg > va ? pg : va;
                ulong e2 = pg + 4096;
                if (e2 > va + fsz) e2 = va + fsz;
                if (s2 < e2 && !ReadExact(fh, poff + (s2 - va), (byte*)(fr + (s2 - pg)), (uint)(e2 - s2)))
                    return Fail(proc, 13);
            }
        }

        // ---- TLS ----
        ulong tp = 0;
        if (haveTls)
        {
            ulong* tf = stackalloc ulong[16];
            for (uint i = 0; i < TlsPages; i++)
            {
                ulong fr = Procs.MapNewX(proc, TlsVa + i * 4096UL, true, false);
                if (fr == 0) return Fail(proc, 10);
                tf[i] = fr;
            }
            tp = TlsVa + (TlsPages - 1) * 4096;
            ulong blk = tp - ((tlsMsz + tlsAl - 1) & ~(tlsAl - 1));   // block ends at tp, start aligned
            ulong done = 0;
            while (done < tlsFsz)                                   // .tdata from the file, .tbss stays zero
            {
                ulong va = blk + done;
                ulong pi = (va - TlsVa) / 4096, po = va & 0xFFF;
                ulong cnt = 4096 - po;
                if (cnt > tlsFsz - done) cnt = tlsFsz - done;
                if (!ReadExact(fh, tlsOff + done, (byte*)(tf[pi] + po), (uint)cnt)) return Fail(proc, 13);
                done += cnt;
            }
            *(ulong*)(tf[TlsPages - 1]) = tp;                       // thread control block: self pointer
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
        ulong strBase = StackTop - 16 - ab;
        ulong sp0 = strBase & ~15UL;
        uint words = argc + 9;                                      // argc, argv[argc+1], envp NULL, 3 auxv pairs
        ulong sp = (sp0 - (ulong)words * 8) & ~15UL;
        if (StackTop - sp > 4096) return Fail(proc, 11);
        *(ulong*)(topFrame + 4096 - 8) = sp;                           // user code reads this to find argc/argv/auxv

        byte* t2 = (byte*)(topFrame + (strBase - baseVa));
        for (uint k = 0; k < ab; k++) t2[k] = strs[k];

        ulong* w = (ulong*)(topFrame + (sp - baseVa));
        w[0] = argc;
        for (uint k = 0; k < argc; k++) w[1 + k] = strBase + off[k];
        w[1 + argc] = 0;                                            // argv terminator
        w[2 + argc] = 0;                                            // envp terminator (empty environment)
        w[3 + argc] = AtPageSz; w[4 + argc] = 4096;                 // AT_PAGESZ
        w[5 + argc] = AtHandles; w[6 + argc] = hk;                  // AT_HANDLES: slots 0..hk-1 are startup handles
        w[7 + argc] = 0; w[8 + argc] = 0;                           // AT_NULL

        // ---- the input channel is made last, so a failure above has nothing extra to undo ----
        Channel* ic = null;
        if (inputSlot >= 0)
        {
            ic = Channels.CreateKernel(proc->Handles + inputSlot);
            if (ic == null) return Fail(proc, 10);
        }

        Thread* th = Sched.CreateUserIn(proc, entry, sp, 0, tp);
        if (th == null)
        {
            ulong rc = Fail(proc, 12);                              // closes the process's end
            Input.ReleaseUnused(ic);                                // and the kernel's
            return rc;
        }
        *icOut = ic;
        return id;
    }

    // ------------------------------------------------------------ shell: run / link

    public static bool Handle(char* cmd, int n)
    {
        int a = NvmeShell.Arg(cmd, n, "link");
        if (a >= 0) { Link(cmd + a, n - a); return true; }

        a = NvmeShell.Arg(cmd, n, "run");
        if (a < 0) return false;

        char* c = cmd + a;
        int m = n - a;
        bool ambient = false;
        if (m >= 2 && c[0] == '-' && c[1] == 'r' && (m == 2 || c[2] == ' '))
        {
            ambient = true;
            c += 2; m -= 2;
            while (m > 0 && c[0] == ' ') { c++; m--; }
        }

        if (m <= 0)
        {
            Efi.Print("  usage: run [-r] <path> [args...]   (needs 'mount <part#>' first)\n");
            Efi.Print("         @name = hand over a file/dir as a handle, @+name = same with write access, @:input = keyboard events, -r = old ambient open\n");
            return true;
        }
        Run(c, m, ambient);
        return true;
    }

    static void PrintStartError()
    {
        Efi.Print("  run failed: ");
        if (Err == 1) Efi.Print(Rings.ErrName(OpenErr));
        else if (Err == 15) { Efi.Print("@ argument: "); Efi.Print(Rings.ErrName(OpenErr)); }
        else Efi.Print(ErrText());
        Efi.Print("\n");
    }

    // Waits up to 60 s for process id and prints how it ended.
    static void Wait(ulong id)
    {
        ulong code = 0;
        for (int w = 0; w < 6000; w++)
        {
            uint kind = Procs.TakeExit(id, &code);
            if (kind != 0)
            {
                if (kind == 1) { Efi.Print("  process "); Efi.PrintDec((uint)id); Efi.Print(" exited, code "); Efi.PrintDec((uint)code); Efi.Print("\n"); }
                else { Efi.Print("  process "); Efi.PrintDec((uint)id); Efi.Print(" killed (fault, ring violation or ctrl-c, see above)\n"); }
                return;
            }
            Sched.Sleep(10);
        }
        Efi.Print("  process "); Efi.PrintDec((uint)id); Efi.Print(" still running after 60 s (see 'ps')\n");
    }

    static void Run(char* c, int n, bool ambient)
    {
        ulong id = Start(c, n, ambient);
        if (id == 0) { PrintStartError(); return; }

        Efi.Print("  process "); Efi.PrintDec((uint)id); Efi.Print(" started\n");
        Wait(id);
        Input.ClearFocus();                                         // the shell has the keyboard again
    }

    // link <A> -- <B>
    static void Link(char* c, int n)
    {
        int sep = -1;
        for (int i = 0; i + 3 < n; i++)
            if (c[i] == ' ' && c[i + 1] == '-' && c[i + 2] == '-' && c[i + 3] == ' ') { sep = i; break; }

        char* a = c; int an = sep;
        char* b = null; int bn = 0;
        if (sep >= 0)
        {
            b = c + sep + 4; bn = n - sep - 4;
            while (bn > 0 && b[0] == ' ') { b++; bn--; }
        }
        if (sep <= 0 || bn <= 0)
        {
            Efi.Print("  usage: link <prog A> [args] -- <prog B> [args]   (put @:link where each side wants its end)\n");
            return;
        }

        Handle h0 = default, h1 = default;
        if (!Channels.CreatePair(&h0, &h1)) { Efi.Print("  out of memory\n"); return; }

        PendingLink = h0;
        ulong ida = Start(a, an, ambient: false);
        DropPending();                                             // not consumed: start failed early
        if (ida == 0) { Efi.Print("  A: "); PrintStartError(); Handles.Drop(&h1); return; }

        PendingLink = h1;
        ulong idb = Start(b, bn, ambient: false);
        DropPending();
        if (idb == 0) { Efi.Print("  B: "); PrintStartError(); }

        Efi.Print("  A = process "); Efi.PrintDec((uint)ida);
        if (idb != 0) { Efi.Print(", B = process "); Efi.PrintDec((uint)idb); }
        Efi.Print("\n");
        Wait(ida);
        if (idb != 0) Wait(idb);
        Input.ClearFocus();
    }

    // PendingLink is a static, so its address can't be taken: copy it to a local first.
    static void DropPending()
    {
        Handle tmp = PendingLink;
        PendingLink = default;
        if (!tmp.Is(HandleKind.None)) Handles.Drop(&tmp);
    }
}