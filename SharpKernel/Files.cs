// Files.cs - file and directory handles (entries of the unified table, see Handles.cs).
//
// A file/dir handle is plain data: it carries its own position, so closing it releases nothing.
//
//   File : Pos = byte offset, (Cur, CurIdx) = cached cluster and its index in the chain
//   Dir  : Pos = index of the next 32-byte entry, (Cur, CurIdx) as above
//   Gen  : Fat.Gen at open time. A remount makes every older handle fail with EBadObj.
//
// Rights: RRead (file: read, dir: list), RLookup (dir: open children), RTransfer (may be sent through a
// channel). A child never has more rights than the directory it was opened from. Rights only shrink.
//
// Authority:
//   OpOpenAt opens a path RELATIVE TO A DIRECTORY HANDLE. "." and ".." are rejected, so a directory
//   handle is a real boundary: the process cannot name anything above it.
//   OpOpen (path from the volume root) is the old ambient authority. It only works for processes with
//   Proc.Ambient != 0 (old test helpers, and `run -r`). Everything else gets ENoCap.
//
// Ring ops (worker thread, RingMutex held, so the ring op functions never take it):
//   OpOpen    A0 = path va, A1 = len (<= 255), A2 = flags (must be 0)                -> slot   (ambient only)
//   OpOpenAt  A0 = dir slot, A1 = path va, A2 = len (<= 255), A3 = flags (0)         -> slot
//   OpRead    A0 = slot, A1 = dest va, A2 = n (clamped to 64 KiB)                    -> bytes read, 0 = EOF
//   OpSeek    A0 = slot, A1 = signed offset, A2 = 0 set / 1 cur / 2 end              -> new position
//   OpClose   A0 = slot (any handle kind, see Handles.DoClose)                       -> 0
//   OpReadDir A0 = slot, A1 = dest va of a 272-byte record                           -> 1 entry, 0 = end
//
// The kernel never points the disk at user memory: data goes disk -> Fat cluster buffer ->
// 4 KiB kernel bounce buffer -> CopyOut (which demands user + WRITE on every page, so a read
// cannot be aimed at the shared read-only info/stub pages).
//
// Lock order: RingMutex -> FatMutex -> NvmeMutex -> HeapMutex. The *Core functions below take
// no lock of their own besides FatMutex (inside Fat), so the shell can call them directly.

static unsafe class Files
{
    public const uint Max = Handles.Max;                     // handles per process
    public const uint MaxRead = 65536;                       // per op: bounds the time RingMutex is held
    public const uint MaxWrite = 16384;                      // per op: bounds the time RingMutex is held
    public const uint Chunk = 4096;
    public const uint MaxPath = 255;
    public const uint DirRec = 272;

    // ------------------------------------------------------------ core (kernel buffers only)

    // Fills *h from a looked-up entry. `allowed` is the rights of whatever authorised the open;
    // the new handle gets the subset that makes sense for its kind. Kind is set last.
    static void Fill(Handle* h, FatEnt* ent, uint gen, Right allowed)
    {
        bool isDir = (ent->Attr & 0x10) != 0;
        h->Rights = allowed & (isDir ? (Right.Read | Right.Lookup | Right.Write | Right.Transfer) : (Right.Read | Right.Write | Right.Transfer));
        h->Gen = gen;
        h->Side = ent->DirClu;
        h->Pad = (ent->DirIdx & 0xFFFF) | ((Fat.Epoch & 0xFFFF) << 16);
        h->Start = ent->Cluster;
        h->Cur = ent->Cluster;
        h->CurIdx = 0;
        h->Size = ent->Size;
        h->Pos = 0;
        h->Kind = isDir ? HandleKind.Dir : HandleKind.File;
    }

    // Trusted kernel path (shell, ELF loader): resolves from the volume root, full rights.
    // Fills *h on success; leaves it untouched on failure. Returns 0 or a negative Rings.E* code.
    public static int OpenPath(char* path, int len, Handle* h)
    {
        FatEnt ent = default;
        uint gen = 0;
        int r = Fat.Open(path, len, &ent, &gen);
        if (r != 0) return r;
        Fill(h, &ent, gen, Right.Read | Right.Lookup | Right.Transfer);
        return 0;
    }

    // Confined path: relative to the directory (dirGen, dirStart), no "." or "..". The directory's
    // values are passed by value so the caller may write *h into the same table.
    public static int OpenPathAt(uint dirGen, uint dirStart, Right dirRights, char* path, int len, Handle* h)
    {
        if (dirGen == Initrd.RamGen) return Initrd.OpenAt(path, len, h, dirRights);
        FatEnt ent = default;
        uint gen = 0;
        int r = Fat.OpenAt(dirGen, dirStart, path, len, &ent, &gen);
        if (r != 0) return r;
        Fill(h, &ent, gen, dirRights);
        return 0;
    }

    // Reads up to n bytes at the handle's position into kernel memory. 0 = EOF.
    public static int ReadKernel(Handle* h, byte* dst, uint n)
    {
        int r = h->Gen == Initrd.RamGen
            ? Initrd.ReadAt(h->Start, h->Size, h->Pos, dst, n)
            : Fat.ReadAt(h->Gen, h->Start, h->Size, &h->Cur, &h->CurIdx, h->Pos, dst, n);
        if (r > 0) h->Pos += (uint)r;
        return r;
    }

    // whence: 0 = from start, 1 = from current, 2 = from end. Seeking to EOF is allowed, past it is
    // ERange. The new position is returned, so positions above 2 GiB - 1 cannot be reported: ERange.
    public static int SeekTo(Handle* h, long off, ulong whence)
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
    public static int NextEntry(Handle* h, byte* rec)
    {
        Heap.Fill(rec, 0, DirRec);
        if (h->Gen == Initrd.RamGen) return Initrd.DirNext(h, rec);
        return Fat.DirNext(h->Gen, h->Start, &h->Cur, &h->CurIdx, &h->Pos, rec);
    }

    // ------------------------------------------------------------ user memory

    // Every page of [va, va+len) must be mapped user AND writable.
    public static bool UserWritable(ulong pml4, ulong va, ulong len)
    {
        if (va < Rings.UserLow || va >= Rings.UserTop || len > Rings.UserTop - va) return false;
        ulong ph = 0, fl = 0;
        for (ulong a = va & ~0xFFFUL; a < va + len; a += 4096)
            if (!Paging.Translate(pml4, a, &ph, &fl) || (fl & 6) != 6) return false;
        return true;
    }

    public static bool CopyOut(ulong pml4, ulong va, byte* src, ulong n)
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

    // ------------------------------------------------------------ ring ops

    // Shared by OpOpen and OpOpenAt. `at` selects the confined path, with the directory's values
    // already read out of the table (the new handle goes into a different, free slot).
    static int OpenCommon(Proc* p, bool at, uint dGen, uint dStart, Right dRights, ulong va, ulong len, ulong flags)
    {
        if (p->Handles == null) return Rings.EInval;
        if (flags > 1 || (!at && flags != 0)) return Rings.EInval;
        if (len > MaxPath) return Rings.E2Big;
        if (len != 0 && !Rings.UserRange(p->Pml4, va, len)) return Rings.EFault;

        int slot = Handles.Alloc(p);
        if (slot < 0) return Rings.EBusy;

        byte* tmp = stackalloc byte[256];
        char* path = stackalloc char[256];
        if (len != 0 && !Rings.CopyIn(p->Pml4, va, tmp, len)) return Rings.EFault;
        for (ulong i = 0; i < len; i++)
            path[i] = (tmp[i] >= 32 && tmp[i] < 127) ? (char)tmp[i] : '?';

        Right rights = (flags & 1) != 0 ? (dRights & ~Right.Write) : dRights;
        int r = at ? OpenPathAt(dGen, dStart, rights, path, (int)len, p->Handles + slot)
                   : OpenPath(path, (int)len, p->Handles + slot);
        if (r != 0) return r;
        return slot;
    }

    // Ambient open: only for processes that were explicitly given (or, for old test helpers,
    // default to) the volume root.
    public static int DoOpen(Proc* p, ulong va, ulong len, ulong flags)
    {
        if (p->Ambient == 0) return Rings.ENoCap;
        return OpenCommon(p, false, 0, 0, 0, va, len, flags);
    }

    public static int DoOpenAt(Proc* p, ulong dirSlot, ulong va, ulong len, ulong flags)
    {
        if (!Handles.TryGet(p, dirSlot, out Handle* d))
            return Rings.EBadObj;
        if (!d->Is(HandleKind.Dir)) return Rings.EType;
        if (!d->Has(Right.Lookup)) return Rings.ENoCap;
        if (!Fresh(d)) return Rings.EBadObj;
        return OpenCommon(p, true, d->Gen, d->Start, d->Rights, va, len, flags);
    }

    public static int DoRead(Proc* p, ulong slot, ulong va, ulong n)
    {
        if (!Handles.TryGet(p, slot, out Handle* h))
            return Rings.EBadObj;

        if (!h->Is(HandleKind.File)) return Rings.EType;
        if (!h->Has(Right.Read)) return Rings.ENoCap;
        if (!Fresh(h)) return Rings.EBadObj;

        if (n > MaxRead) n = MaxRead;                        // short reads are normal
        if (n == 0) return 0;
        if (!UserWritable(p->Pml4, va, n)) return Rings.EFault;

        if (!Heap.TryAlloc(Chunk, out byte* buf)) return Rings.ENoMem;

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
        if (!Handles.TryGet(p, slot, out Handle* h))
            return Rings.EBadObj;
        if (!h->Is(HandleKind.File)) return Rings.EType;
        if (!Fresh(h)) return Rings.EBadObj;
        return SeekTo(h, off, whence);
    }

    public static int DoReadDir(Proc* p, ulong slot, ulong va)
    {
        if (!Handles.TryGet(p, slot, out Handle* h))
            return Rings.EBadObj;
        if (!h->Is(HandleKind.Dir)) return Rings.EType;
        if (!h->Has(Right.Read)) return Rings.ENoCap;
        if (!Fresh(h)) return Rings.EBadObj;
        if (!UserWritable(p->Pml4, va, DirRec)) return Rings.EFault;

        byte* rec = stackalloc byte[272];
        int r = NextEntry(h, rec);
        if (r <= 0) return r;
        if (!CopyOut(p->Pml4, va, rec, DirRec)) return Rings.EFault;
        return 1;
    }

    // ------------------------------------------------------------ writes

    public static int OpenPathRw(char* path, int len, Handle* h, bool rw)
    {
        FatEnt ent = default;
        uint gen = 0;
        int r = Fat.Open(path, len, &ent, &gen);
        if (r != 0) return r;
        Fill(h, &ent, gen, Right.Read | Right.Lookup | Right.Transfer | (rw ? Right.Write : Right.None));
        return 0;
    }

    public static void FillKernel(Handle* h, FatEnt* ent, uint gen) => Fill(h, ent, gen, Right.Read | Right.Lookup | Right.Write | Right.Transfer);

    static bool Fresh(Handle* h)
    {
        if (h->Gen == Initrd.RamGen) return true;
        uint ep = Fat.Epoch & 0xFFFF;
        if ((h->Pad >> 16) == ep) return true;

        uint size = 0, start = 0;
        if (!Fat.Revalidate(h->Gen, h->Side, h->Pad & 0xFFFF, h->Start, h->Is(HandleKind.Dir), &size, &start)) return false;
        if (h->Is(HandleKind.File))
        {
            h->Start = start; h->Size = size;
            h->Cur = start; h->CurIdx = 0;
            if (h->Pos > size) h->Pos = size;
        }
        else { h->Cur = h->Start; h->CurIdx = 0; }
        h->Pad = (h->Pad & 0xFFFF) | (ep << 16);
        return true;
    }

    public static int WriteKernel(Handle* h, byte* src, uint n)
    {
        int r = Fat.WriteAt(h->Gen, h->Side, h->Pad & 0xFFFF, h->Pos, src, n, &h->Start, &h->Size, &h->Cur, &h->CurIdx);
        if (r > 0) h->Pos += (uint)r;
        return r;
    }

    public static int TruncateKernel(Handle* h, uint size)
    {
        int r = Fat.TruncateAt(h->Gen, h->Side, h->Pad & 0xFFFF, size, &h->Start, &h->Size, &h->Cur, &h->CurIdx);
        if (r == 0 && h->Pos > h->Size) 
            h->Pos = h->Size;

        return r;
    }

    static int UserPath(Proc* p, ulong va, ulong len, char* path)
    {
        if (len == 0) return Rings.EInval;
        if (len > MaxPath) return Rings.E2Big;
        if (!Rings.UserRange(p->Pml4, va, len)) 
            return Rings.EFault;
        byte* tmp = stackalloc byte[256];
        if (!Rings.CopyIn(p->Pml4, va, tmp, len))
            return Rings.EFault;

        for (ulong i = 0; i < len; i++)
            path[i] = (tmp[i] >= 32 && tmp[i] < 127) ? (char)tmp[i] : '?';

        return 0;
    }

    public static int DoFCreate(Proc* p, ulong dirSlot, ulong va, ulong len, ulong flags)
    {
        if (p->Handles == null) return Rings.EInval;
        if (!Handles.TryGet(p, dirSlot, out Handle* d))
            return Rings.EBadObj;
        if (!d->Is(HandleKind.Dir)) return Rings.EType;
        if (!d->Has(Right.Lookup | Right.Write)) return Rings.ENoCap;
        if (flags > 1) return Rings.EInval;
        if (!Fresh(d)) return Rings.EBadObj;
        int slot = Handles.Alloc(p);
        if (slot < 0) return Rings.EBusy;

        char* path = stackalloc char[256];
        int pr = UserPath(p, va, len, path);
        if (pr != 0) return pr;

        FatEnt ent = default;
        uint gen = 0;
        int r = Fat.CreateAt(d->Gen, d->Start, path, (int)len, flags == 1, &ent, &gen);
        if (r != 0) return r;
        Fill(p->Handles + slot, &ent, gen, d->Rights);
        return slot;
    }

    public static int DoFWrite(Proc* p, ulong slot, ulong va, ulong n)
    {
        if (!Handles.TryGet(p, slot, out Handle* h))
            return Rings.EBadObj;
        if (!h->Is(HandleKind.File)) return Rings.EType;
        if (!h->Has(Right.Write)) return Rings.ENoCap;
        if (!Fresh(h)) return Rings.EBadObj;
        if (n > MaxWrite) n = MaxWrite;
        if (n == 0) return 0;
        if (!Rings.UserRange(p->Pml4, va, n)) return Rings.EFault;

        if (!Heap.TryAlloc(Chunk, out byte* buf)) return Rings.ENoMem;
        uint done = 0;
        int res = 0;
        while (done < n)
        {
            uint k = (uint)n - done;
            if (k > Chunk) k = Chunk;
            if (!Rings.CopyIn(p->Pml4, va + done, buf, k)) { res = Rings.EFault; break; }
            int w = WriteKernel(h, buf, k);
            if (w < 0) { res = w; break; }
            done += (uint)w;
            if ((uint)w < k) break;
        }
        Heap.Free(buf);
        return done > 0 ? (int)done : res;
    }

    public static int DoFTrunc(Proc* p, ulong slot, ulong size)
    {
        if (!Handles.TryGet(p, slot, out Handle* h))
            return Rings.EBadObj;
        if (!h->Is(HandleKind.File)) return Rings.EType;
        if (!h->Has(Right.Write)) return Rings.ENoCap;
        if (!Fresh(h)) return Rings.EBadObj;
        if (size > 0xFFFFFFFFUL) return Rings.ERange;
        int r = TruncateKernel(h, (uint)size);
        if (r == 0) h->Pad = (h->Pad & 0xFFFF) | ((Fat.Epoch & 0xFFFF) << 16);
        return r;
    }

    public static int DoUnlink(Proc* p, ulong dirSlot, ulong va, ulong len, ulong flags)
    {
        if (!Handles.TryGet(p, dirSlot, out Handle* d))
            return Rings.EBadObj;
        if (!d->Is(HandleKind.Dir)) return Rings.EType;
        if (!d->Has(Right.Lookup | Right.Write)) return Rings.ENoCap;
        if (flags > 1) return Rings.EInval;
        if (!Fresh(d)) return Rings.EBadObj;

        char* path = stackalloc char[256];
        int pr = UserPath(p, va, len, path);
        if (pr != 0) return pr;
        return Fat.UnlinkAt(d->Gen, d->Start, path, (int)len, flags == 1);
    }
}