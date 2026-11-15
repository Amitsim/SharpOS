// Files.cs - Phase 5: file and directory handles.
//
// A handle is plain data in a per-process table (Proc.Handles, Files.Max entries). It carries its
// own position, so freeing the table on teardown frees everything: no kernel objects to detach.
// Phase 7 turns this table into the CapTable (Kind + Rights are already there).
//
//   File : Pos = byte offset, (Cur, CurIdx) = cached cluster and its index in the chain
//   Dir  : Pos = index of the next 32-byte entry, (Cur, CurIdx) as above
//   Gen  : Fat.Gen at open time. A remount makes every older handle fail with EBadObj.
//
// Ring ops (worker thread, RingMutex held, so the ring op functions never take it):
//   OpOpen    A0 = path va, A1 = len (<= 255), A2 = flags (must be 0)   -> slot
//   OpRead    A0 = slot, A1 = dest va, A2 = n (clamped to 64 KiB)       -> bytes read, 0 = EOF
//   OpSeek    A0 = slot, A1 = signed offset, A2 = 0 set / 1 cur / 2 end -> new position
//   OpClose   A0 = slot                                                 -> 0
//   OpReadDir A0 = slot, A1 = dest va of a 272-byte record              -> 1 entry, 0 = end
//
// TEMPORARY: paths resolve from the root of the mounted volume. That is ambient authority;
// Phase 7 replaces it with a scoped Dir capability.
//
// The kernel never points the disk at user memory: data goes disk -> Fat cluster buffer ->
// 4 KiB kernel bounce buffer -> CopyOut (which demands user + WRITE on every page, so a read
// cannot be aimed at the shared read-only info/stub pages).
//
// Lock order: RingMutex -> FatMutex -> NvmeMutex -> HeapMutex. The *Core functions below take
// no lock of their own besides FatMutex (inside Fat), so the shell can call them directly.

unsafe struct FileHandle { public uint Kind, Rights, Gen, Start, Cur, CurIdx, Size, Pos; }   // 32 bytes

static unsafe class Files
{
    public const uint Max = 16;                              // handles per process
    public const uint KNone = 0, KFile = 1, KDir = 2;
    public const uint RRead = 1;
    public const uint MaxRead = 65536;                       // per op: bounds the time RingMutex is held
    public const uint Chunk = 4096;
    public const uint MaxPath = 255;
    public const uint DirRec = 272;

    // ------------------------------------------------------------ core (kernel buffers only)

    // Fills *h on success; leaves it untouched on failure. Returns 0 or a negative Rings.E* code.
    public static int OpenPath(char* path, int len, FileHandle* h)
    {
        FatEnt ent = default;
        uint gen = 0;
        int r = Fat.Open(path, len, &ent, &gen);
        if (r != 0) return r;

        h->Rights = RRead;
        h->Gen = gen;
        h->Start = ent.Cluster;
        h->Cur = ent.Cluster;
        h->CurIdx = 0;
        h->Size = ent.Size;
        h->Pos = 0;
        h->Kind = (ent.Attr & 0x10) != 0 ? KDir : KFile;     // set last
        return 0;
    }

    // Reads up to n bytes at the handle's position into kernel memory. 0 = EOF.
    public static int ReadKernel(FileHandle* h, byte* dst, uint n)
    {
        int r = Fat.ReadAt(h->Gen, h->Start, h->Size, &h->Cur, &h->CurIdx, h->Pos, dst, n);
        if (r > 0) h->Pos += (uint)r;
        return r;
    }

    // whence: 0 = from start, 1 = from current, 2 = from end. Seeking to EOF is allowed, past it is
    // ERange. The new position is returned, so positions above 2 GiB - 1 cannot be reported: ERange.
    public static int SeekTo(FileHandle* h, long off, ulong whence)
    {
        long b;
        if (whence == 0) b = 0;
        else if (whence == 1) b = (long)h->Pos;
        else if (whence == 2) b = (long)h->Size;
        else return Rings.EInval;

        if (off < -b) return Rings.EInval;
        if (off > (long)h->Size - b) return Rings.ERange;
        long np = b + off;
        if (np > 0x7FFFFFFF) return Rings.ERange;
        h->Pos = (uint)np;
        return (int)np;
    }

    // Next directory entry into rec (>= DirRec bytes, zeroed here so no stack garbage reaches ring 3).
    // 1 = filled, 0 = end, negative = error.
    public static int NextEntry(FileHandle* h, byte* rec)
    {
        Heap.Fill(rec, 0, DirRec);
        return Fat.DirNext(h->Gen, h->Start, &h->Cur, &h->CurIdx, &h->Pos, rec);
    }

    // ------------------------------------------------------------ user memory

    // Every page of [va, va+len) must be mapped user AND writable.
    static bool UserWritable(ulong pml4, ulong va, ulong len)
    {
        if (va < Rings.UserLow || va >= Rings.UserTop || len > Rings.UserTop - va) return false;
        ulong ph = 0, fl = 0;
        for (ulong a = va & ~0xFFFUL; a < va + len; a += 4096)
            if (!Paging.Translate(pml4, a, &ph, &fl) || (fl & 6) != 6) return false;
        return true;
    }

    static bool CopyOut(ulong pml4, ulong va, byte* src, ulong n)
    {
        while (n > 0)
        {
            ulong ph = 0, fl = 0;
            if (!Paging.Translate(pml4, va, &ph, &fl) || (fl & 6) != 6) return false;
            ulong k = 4096 - (va & 0xFFF);
            if (k > n) k = n;
            Heap.Copy((void*)ph, src, k);
            src += k; va += k; n -= k;
        }
        return true;
    }

    static FileHandle* Get(Proc* p, ulong slot)
    {
        if (p->Handles == null || slot >= Max) return null;
        FileHandle* h = p->Handles + slot;
        return h->Kind == KNone ? null : h;
    }

    // ------------------------------------------------------------ ring ops

    public static int DoOpen(Proc* p, ulong va, ulong len, ulong flags)
    {
        if (p->Handles == null) return Rings.EInval;
        if (flags != 0) return Rings.EInval;                 // reserved
        if (len > MaxPath) return Rings.E2Big;
        if (len != 0 && !Rings.UserRange(p->Pml4, va, len)) return Rings.EFault;

        uint slot = 0;
        while (slot < Max && p->Handles[slot].Kind != KNone) slot++;
        if (slot == Max) return Rings.EBusy;

        byte* tmp = stackalloc byte[256];
        char* path = stackalloc char[256];
        if (len != 0 && !Rings.CopyIn(p->Pml4, va, tmp, len)) return Rings.EFault;
        for (ulong i = 0; i < len; i++)
            path[i] = (tmp[i] >= 32 && tmp[i] < 127) ? (char)tmp[i] : '?';

        int r = OpenPath(path, (int)len, p->Handles + slot);
        if (r != 0) return r;
        return (int)slot;
    }

    public static int DoRead(Proc* p, ulong slot, ulong va, ulong n)
    {
        FileHandle* h = Get(p, slot);
        if (h == null) return Rings.EBadObj;
        if (h->Kind != KFile) return Rings.EType;
        if ((h->Rights & RRead) == 0) return Rings.EBadObj;

        if (n > MaxRead) n = MaxRead;                        // short reads are normal
        if (n == 0) return 0;
        if (!UserWritable(p->Pml4, va, n)) return Rings.EFault;

        byte* buf = (byte*)Heap.Alloc(Chunk);
        if (buf == null) return Rings.ENoMem;

        uint done = 0;
        int res = 0;
        while (done < n)
        {
            uint want = (uint)n - done;
            if (want > Chunk) want = Chunk;
            int got = ReadKernel(h, buf, want);
            if (got < 0) { res = got; break; }
            if (got == 0) break;                             // EOF
            if (!CopyOut(p->Pml4, va + done, buf, (ulong)got))
            {
                h->Pos -= (uint)got;                         // not delivered: do not consume it
                res = Rings.EFault;
                break;
            }
            done += (uint)got;
        }
        Heap.Free(buf);
        return done > 0 ? (int)done : res;
    }

    public static int DoSeek(Proc* p, ulong slot, long off, ulong whence)
    {
        FileHandle* h = Get(p, slot);
        if (h == null) return Rings.EBadObj;
        if (h->Kind != KFile) return Rings.EType;
        return SeekTo(h, off, whence);
    }

    public static int DoClose(Proc* p, ulong slot)
    {
        FileHandle* h = Get(p, slot);
        if (h == null) return Rings.EBadObj;
        Heap.Fill(h, 0, (ulong)sizeof(FileHandle));
        return 0;
    }

    public static int DoReadDir(Proc* p, ulong slot, ulong va)
    {
        FileHandle* h = Get(p, slot);
        if (h == null) return Rings.EBadObj;
        if (h->Kind != KDir) return Rings.EType;
        if (!UserWritable(p->Pml4, va, DirRec)) return Rings.EFault;

        byte* rec = stackalloc byte[272];
        int r = NextEntry(h, rec);
        if (r <= 0) return r;
        if (!CopyOut(p->Pml4, va, rec, DirRec)) return Rings.EFault;
        return 1;
    }
}
