// Files.cs - file and directory handles, RAM-ONLY version (after the disk moved to user space).
//
// The kernel now knows exactly one file system: the initrd (Initrd.cs), one flat read-only directory. Everything else
// (FAT on disk, writing) is done by user-space servers (blkd, fatd) that speak channels, not handles.
// A file/dir handle is plain data (Gen = Initrd.RamGen, Start/Size/Pos), so closing it releases nothing.
//
// Rights: Read (file: read, dir: list), Lookup (dir: open children), Transfer (may be sent through a channel).
// A child never has more rights than the directory it was opened from.
//
// Ring ops (ring worker, caller's thread):
//   OpOpenAt  A0 = dir slot, A1 = path va, A2 = len (<= 255), A3 = flags (bit 0: drop Write, kept for ABI compatibility)  -> slot
//   OpRead    A0 = slot, A1 = dest va, A2 = n (clamped to 64 KiB)             -> bytes read, 0 = EOF
//   OpSeek    A0 = slot, A1 = signed offset, A2 = 0 set / 1 cur / 2 end       -> new position
//   OpReadDir A0 = slot, A1 = dest va of a 272-byte record                    -> 1 entry, 0 = end
//   OpClose   see Handles.DoClose
// Gone with the disk: OpOpen (ambient path from the volume root), OpFCreate, OpFWrite, OpFTrunc, OpUnlink.
// Their numbers stay reserved in Rings.cs and answer EInval.

static unsafe class Files
{
    public const uint Max = Handles.Max;                     // handles per process
    public const uint MaxRead = 65536;                       // per op: bounds the time spent in one doorbell
    public const uint Chunk = 4096;
    public const uint MaxPath = 255;
    public const uint DirRec = 272;

    // ------------------------------------------------------------ core (kernel buffers only)

    // Reads up to n bytes at the handle's position into kernel memory. 0 = EOF.
    public static int ReadKernel(Handle* h, byte* dst, uint n)
    {
        if (h->Gen != Initrd.RamGen) return Rings.EBadObj;
        int r = Initrd.ReadAt(h->Start, h->Size, h->Pos, dst, n);
        if (r > 0) h->Pos += (uint)r;
        return r;
    }

    // whence: 0 = from start, 1 = from current, 2 = from end. Seeking to EOF is allowed, past it is ERange.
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
        if (h->Gen != Initrd.RamGen) return Rings.EBadObj;
        return Initrd.DirNext(h, rec);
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

    public static int DoOpenAt(Proc* p, ulong dirSlot, ulong va, ulong len, ulong flags)
    {
        if (!Handles.TryGet(p, dirSlot, out Handle* d))
            return Rings.EBadObj;
        if (!d->Is(HandleKind.Dir)) return Rings.EType;
        if (!d->Has(Right.Lookup)) return Rings.ENoCap;
        if (d->Gen != Initrd.RamGen) return Rings.EBadObj;

        if (p->Handles == null || flags > 1) return Rings.EInval;
        if (len > MaxPath) return Rings.E2Big;
        if (len != 0 && !Rings.UserRange(p->Pml4, va, len)) return Rings.EFault;

        int slot = Handles.Alloc(p);
        if (slot < 0) return Rings.EBusy;

        byte* tmp = stackalloc byte[256];
        char* path = stackalloc char[256];
        if (len != 0 && !Rings.CopyIn(p->Pml4, va, tmp, len)) return Rings.EFault;
        for (ulong i = 0; i < len; i++)
            path[i] = (tmp[i] >= 32 && tmp[i] < 127) ? (char)tmp[i] : '?';

        Right rights = (flags & 1) != 0 ? (d->Rights & ~Right.Write) : d->Rights;
        int r = Initrd.OpenAt(path, (int)len, p->Handles + slot, rights);
        return r != 0 ? r : slot;
    }

    public static int DoRead(Proc* p, ulong slot, ulong va, ulong n)
    {
        if (!Handles.TryGet(p, slot, out Handle* h))
            return Rings.EBadObj;
        if (!h->Is(HandleKind.File)) return Rings.EType;
        if (!h->Has(Right.Read)) return Rings.ENoCap;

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
        return SeekTo(h, off, whence);
    }

    public static int DoReadDir(Proc* p, ulong slot, ulong va)
    {
        if (!Handles.TryGet(p, slot, out Handle* h))
            return Rings.EBadObj;
        if (!h->Is(HandleKind.Dir)) return Rings.EType;
        if (!h->Has(Right.Read)) return Rings.ENoCap;
        if (!UserWritable(p->Pml4, va, DirRec)) return Rings.EFault;

        byte* rec = stackalloc byte[272];
        int r = NextEntry(h, rec);
        if (r <= 0) return r;
        if (!CopyOut(p->Pml4, va, rec, DirRec)) return Rings.EFault;
        return 1;
    }
}