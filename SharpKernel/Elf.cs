// Elf.cs - static ELF64 loader.
//
// Thread context only.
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

    public static uint Err;
    public static int OpenErr;                                         // Rings.E* code when Err == 1 or 15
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

    // ------------------------------------------------------------ loader

    // The loader proper.
    public static ulong Build(
        ElfLaunch* l,
        Channel** icOut,
        ProcRef** refOut,
        uint* errOut)
    {
        Mutex* m = Locks.LoadMutex();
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
        ulong id = proc->Id;
        if (refOut != null) { *refOut = proc->Ref; Cpu.Xadd(&proc->Ref->Refs, 1u); }

        proc->Ambient = ambient ? 1u : 0u;
        if (PendingInit) { proc->Trusted = 1; PendingInit = false; }
        if (parent != null)
        {
            proc->ParentId = parent->Id;
            proc->Quota = quota;
            proc->Reserved = quota;
            Cpu.Xadd(&parent->Pages, quota);
        }
        for (uint k = 0; k < hk; k++)
        {
            if (kind[k] == 0) proc->Handles[k] = ih[k];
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
                ulong fr = Procs.MapNewX(proc, pg, wr, ex);
                if (fr == 0) return Fail(proc, 10);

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
            ulong blk = tp - ((tlsMsz + tlsAl - 1) & ~(tlsAl - 1));
            ulong done = 0;
            while (done < tlsFsz)
            {
                ulong va = blk + done;
                ulong pi = (va - TlsVa) / 4096, po = va & 0xFFF;
                ulong cnt = 4096 - po;
                if (cnt > tlsFsz - done) cnt = tlsFsz - done;
                if (!ReadExact(fh, tlsOff + done, (byte*)(tf[pi] + po), (uint)cnt)) return Fail(proc, 13);
                done += cnt;
            }
            *(ulong*)(tf[TlsPages - 1]) = tp;
        }

        // ---- stack ----
        ulong topFrame = 0;
        for (uint i = 0; i < StackPages; i++)
        {
            ulong fr = Procs.MapNewX(proc, StackLow + i * 4096UL, true, false);
            if (fr == 0) return Fail(proc, 10);
            if (i == StackPages - 1) topFrame = fr;
        }

        // ---- startup frame ----
        ulong baseVa = StackTop - 4096;
        ulong strBase = StackTop - 16 - ab;
        ulong sp0 = strBase & ~15UL;
        uint words = argc + 9;
        ulong sp = (sp0 - (ulong)words * 8) & ~15UL;
        ulong entryRsp = sp - 8;
        if (StackTop - entryRsp > 4096) return Fail(proc, 11);
        *(ulong*)(topFrame + 4096 - 8) = sp;
        *(ulong*)(topFrame + (entryRsp - baseVa)) = 0;

        byte* t2 = (byte*)(topFrame + (strBase - baseVa));
        for (uint k = 0; k < ab; k++) t2[k] = strs[k];

        ulong* w = (ulong*)(topFrame + (sp - baseVa));
        w[0] = argc;
        for (uint k = 0; k < argc; k++) w[1 + k] = strBase + off[k];
        w[1 + argc] = 0;
        w[2 + argc] = 0;
        w[3 + argc] = AtPageSz; w[4 + argc] = 4096;
        w[5 + argc] = AtHandles; w[6 + argc] = hk;
        w[7 + argc] = 0; w[8 + argc] = 0;

        Channel* ic = null;
        if (inputSlot >= 0)
        {
            ic = Channels.CreateKernel(proc->Handles + inputSlot);
            if (ic == null) return Fail(proc, 10);
        }

        Thread* th = Sched.CreateUserIn(proc, entry, entryRsp, 0, tp);
        if (th == null)
        {
            ulong rc = Fail(proc, 12);
            Input.ReleaseUnused(ic);
            return rc;
        }
        *icOut = ic;
        return id;
    }
}