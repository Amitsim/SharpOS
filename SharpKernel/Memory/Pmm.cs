// Pmm.cs - step 5: physical page allocator.
//
// One bit per 4 KiB frame, 1 = used, 0 = free. Everything starts as "used"; pages
// become free only when explicitly handed over with Free()/AddRegion.
//
// Before ExitBootServices the firmware still owns all memory, so we must not hand out
// pages it might also give away. Init() therefore CLAIMS an arena from the firmware
// (AllocatePages at a fixed address) and only that arena is free for us. At step 6,
// after ExitBootServices, call Pmm.Free(start, pages) for every region of the final
// map that is reusable (Conventional, BootServices*, Loader*, AcpiReclaim) and the
// allocator grows to cover the whole machine. The bitmap already spans them all.
//
// No static initializers, no arrays, no classes: plain statics and pointers (zerolib).

static unsafe class Pmm
{
    public const ulong PageSize = 4096;
    const ulong MaxArenaPages = 16384;   // 64 MiB claimed from firmware for now
    const ulong OneMiB = 0x100000;

    public static ulong TotalFrames;     // frames covered by the bitmap
    public static ulong FreeFrames;
    public static ulong ArenaBase, ArenaFrames;
    public static ulong BitmapBase, BitmapPages;

    static ulong* bitmap;
    static ulong words;
    static ulong hint;                   // word index where the next search starts

    // ------------------------------------------------------------ map helper

    // Fetches the memory map into a pool buffer. Caller must FreePool the result.
    // Returns null on failure. Step by *descSize*, never sizeof(EfiMemoryDescriptor).
    public static EfiMemoryDescriptor* LoadMap(ulong* count, ulong* descSize)
    {
        EfiBootServices* bs = Efi.ST->BootServices;
        ulong size = 0, key = 0, ds = 0;
        uint ver = 0;

        bs->GetMemoryMap(&size, null, &key, &ds, &ver);   // BufferTooSmall, fills size/ds
        size += ds * 16;                                  // AllocatePool changes the map

        EfiMemoryDescriptor* map = null;
        if (EfiStatus.IsError(bs->AllocatePool(EfiMemoryType.LoaderData, size, (void**)&map)))
            return null;
        if (EfiStatus.IsError(bs->GetMemoryMap(&size, map, &key, &ds, &ver)))
        {
            bs->FreePool(map);
            return null;
        }
        *count = size / ds;
        *descSize = ds;
        return map;
    }

    // Types whose pages we may eventually own.
    static bool Freeable(uint t)
    {
        return t == EfiMemoryType.Conventional ||
               t == EfiMemoryType.LoaderCode ||
               t == EfiMemoryType.LoaderData ||
               t == EfiMemoryType.BootServicesCode ||
               t == EfiMemoryType.BootServicesData ||
               t == EfiMemoryType.AcpiReclaim;
    }

    // ------------------------------------------------------------ setup

    public static bool Init()
    {
        EfiBootServices* bs = Efi.ST->BootServices;
        ulong count = 0, ds = 0;

        // Pass 1: how high do we need the bitmap to reach? (MMIO is ignored on purpose,
        // a 64-bit PCI window would make the bitmap huge for no benefit.)
        EfiMemoryDescriptor* map = LoadMap(&count, &ds);
        if (map == null) return false;

        ulong highest = 0;
        for (ulong i = 0; i < count; i++)
        {
            EfiMemoryDescriptor* d = (EfiMemoryDescriptor*)((byte*)map + i * ds);
            if (!Freeable(d->Type)) continue;
            ulong end = d->PhysicalStart + d->NumberOfPages * PageSize;
            if (end > highest) highest = end;
        }
        bs->FreePool(map);
        if (highest == 0) return false;

        // Allocate the bitmap itself from firmware (LoaderData, never freed by us).
        TotalFrames = highest / PageSize;
        words = (TotalFrames + 63) / 64;
        BitmapPages = (words * 8 + PageSize - 1) / PageSize;

        ulong bm = 0;
        if (EfiStatus.IsError(bs->AllocatePages(EfiAllocateType.AnyPages, EfiMemoryType.LoaderData, BitmapPages, &bm)))
            return false;
        BitmapBase = bm;
        bitmap = (ulong*)bm;
        for (ulong i = 0; i < words; i++) bitmap[i] = ~0UL;   // everything used
        FreeFrames = 0;

        // Pass 2 (after the bitmap allocation changed the map): pick the largest
        // conventional region above 1 MiB and claim up to MaxArenaPages of it.
        map = LoadMap(&count, &ds);
        if (map == null) return false;

        ulong bestStart = 0, bestPages = 0;
        for (ulong i = 0; i < count; i++)
        {
            EfiMemoryDescriptor* d = (EfiMemoryDescriptor*)((byte*)map + i * ds);
            if (d->Type != EfiMemoryType.Conventional) continue;
            if (d->PhysicalStart < OneMiB) continue;
            if (d->NumberOfPages > bestPages)
            {
                bestStart = d->PhysicalStart;
                bestPages = d->NumberOfPages;
            }
        }
        bs->FreePool(map);
        if (bestPages == 0) return false;

        if (bestPages > MaxArenaPages) bestPages = MaxArenaPages;

        ulong addr = bestStart;
        if (EfiStatus.IsError(bs->AllocatePages(EfiAllocateType.Address, EfiMemoryType.LoaderData, bestPages, &addr)))
            return false;

        ArenaBase = bestStart;
        ArenaFrames = bestPages;
        hint = (bestStart / PageSize) / 64;
        FreeLocked(bestStart, bestPages);
        return true;
    }

    public static ulong AllocPage()
    {
        Mutex* m = Locks.PmmMutex();
        Mutex.Acquire(m);
        ulong r = AllocPageLocked();
        Mutex.Release(m);
        return r;
    }

    public static ulong AllocPages(ulong n)
    {
        Mutex* m = Locks.PmmMutex();
        Mutex.Acquire(m);
        ulong r = AllocPagesLocked(n);
        Mutex.Release(m);
        return r;
    }

    public static void Free(ulong addr, ulong pages)
    {
        Mutex* m = Locks.PmmMutex();
        Mutex.Acquire(m);
        FreeLocked(addr, pages);
        Mutex.Release(m);
    }

    // ------------------------------------------------------------ alloc / free

    // Returns the physical address of one free page, or 0 if out of memory.
    private static ulong AllocPageLocked()
    {
        if (FreeFrames == 0) return 0;
        for (ulong k = 0; k < words; k++)
        {
            ulong w = hint + k;
            if (w >= words) w -= words;
            ulong v = bitmap[w];
            if (v == ~0UL) continue;

            int bit = 0;
            while (((v >> bit) & 1UL) != 0) bit++;

            bitmap[w] = v | (1UL << bit);
            FreeFrames--;
            hint = w;
            return (w * 64 + (ulong)bit) * PageSize;
        }
        return 0;
    }

    // Returns the address of n physically contiguous pages, or 0. First fit.
    private static ulong AllocPagesLocked(ulong n)
    {
        if (n == 0 || n > FreeFrames) return 0;
        if (n == 1) return AllocPageLocked();

        ulong run = 0;
        for (ulong f = 0; f < TotalFrames; f++)
        {
            if ((f & 63) == 0 && bitmap[f >> 6] == ~0UL) { run = 0; f += 63; continue; }

            if ((bitmap[f >> 6] & (1UL << (int)(f & 63))) != 0) { run = 0; continue; }

            run++;
            if (run == n)
            {
                ulong first = f + 1 - n;
                for (ulong i = 0; i < n; i++)
                {
                    ulong fr = first + i;
                    bitmap[fr >> 6] |= 1UL << (int)(fr & 63);
                }
                FreeFrames -= n;
                return first * PageSize;
            }
        }
        return 0;
    }

    // Marks pages free. Also used to add regions (step 6). Frame 0 and anything outside
    // the bitmap is ignored; freeing an already-free page is a harmless no-op.
    private static void FreeLocked(ulong addr, ulong pages)
    {
        ulong f = addr / PageSize;
        for (ulong i = 0; i < pages; i++)
        {
            ulong fr = f + i;
            if (fr == 0 || fr >= TotalFrames) continue;
            ulong mask = 1UL << (int)(fr & 63);
            if ((bitmap[fr >> 6] & mask) != 0)
            {
                bitmap[fr >> 6] &= ~mask;
                FreeFrames++;
            }
        }
    }

    public static void Zero(ulong addr, ulong pages)
    {
        if (pages == 0) return;
        if (Cpu.Ready)
        {
            Cpu.Memset((void*)addr, 0, pages * PageSize);
            return;
        }
        ulong* p = (ulong*)addr;
        ulong n = pages * (PageSize / 8);
        for (ulong i = 0; i < n; i++) p[i] = 0;
    }
}