// Heap.cs - step 2: kernel heap on top of Pmm.
//
// One contiguous region taken from Pmm.AllocPages, split into blocks laid out back to back:
//   [ size|used (8) | prevSize (8) | payload ... ]
// size is the TOTAL block size (header included, multiple of 16, bit 0 = in use),
// prevSize is the total size of the physically previous block (0 for the first one).
// First fit, split on alloc, coalesce both neighbours on free. Payloads are 16-byte aligned.
// No growth for now. DMA buffers that need page alignment (xHCI rings etc.) should come
// straight from Pmm.AllocPages, not from here.

// Limits:
//  - O(n) first-fit: Alloc walks every block. Add a free list or size bins if it gets slow.
//  - No locking: never call Alloc/Free from an interrupt handler.
//  - Fixed size, no growth (Init(pages) is a hard ceiling).
//  - Payloads are 16-byte aligned only. Page-aligned or DMA buffers (xHCI rings,
//    contexts) must come from Pmm.AllocPages directly.
static unsafe class Heap
{
    const ulong Hdr = 16;
    const ulong MinBlock = 32;

    public static ulong Total, Used, Allocs, Frees, BadFrees, Blocks;

    static byte* start;
    static byte* end;

    // pages = requested size in 4 KiB pages; halves until Pmm can give a contiguous run.
    public static bool Init(ulong pages)
    {
        ulong a = 0;
        while (pages >= 16)
        {
            a = Pmm.AllocPages(pages);
            if (a != 0) break;
            pages /= 2;
        }
        if (a == 0) return false;

        start = (byte*)a;
        Total = pages * Pmm.PageSize;
        end = start + Total;

        ulong* h = (ulong*)start;
        h[0] = Total;          // one big free block
        h[1] = 0;
        Used = 0; Allocs = 0; Frees = 0; BadFrees = 0;
        return true;
    }

    public static void* Alloc(ulong size)
    {
        Mutex* m = Locks.HeapMutex();
        Mutex.Acquire(m);
        void* r = AllocLocked(size);
        Mutex.Release(m);
        return r;
    }

    public static void Free(void* ptr)
    {
        Mutex* m = Locks.HeapMutex();
        Mutex.Acquire(m);
        FreeLocked(ptr);
        Mutex.Release(m);
    }

    private static void* AllocLocked(ulong size)
    {
        if (start == null || size > Total) return null;
        if (size == 0) size = 1;

        ulong need = ((size + 15) & ~15UL) + Hdr;
        if (need < MinBlock) need = MinBlock;

        byte* p = start;
        while (p < end)
        {
            ulong* h = (ulong*)p;
            ulong bs = h[0] & ~1UL;
            if ((h[0] & 1) == 0 && bs >= need)
            {
                if (bs - need >= MinBlock)               // split: the tail stays free
                {
                    byte* n = p + need;
                    ulong* nh = (ulong*)n;
                    nh[0] = bs - need;
                    nh[1] = need;
                    byte* nn = n + (bs - need);
                    if (nn < end) ((ulong*)nn)[1] = bs - need;
                    bs = need;
                }
                h[0] = bs | 1;
                Used += bs;
                Allocs++;
                return p + Hdr;
            }
            p += bs;
        }
        return null;
    }

    public static void* AllocZero(ulong size)
    {
        void* p = Alloc(size);
        if (p != null) Fill(p, 0, size);
        return p;
    }

    public static T* Alloc<T>() where T : unmanaged => (T*)Alloc((ulong)sizeof(T));

    public static T* Alloc<T>(ulong count) where T : unmanaged
        => (T*)Alloc(unchecked(count * (ulong)sizeof(T)));

    public static T* AllocZero<T>() where T : unmanaged => (T*)AllocZero((ulong)sizeof(T));

    public static T* AllocZero<T>(ulong count) where T : unmanaged
        => (T*)AllocZero(unchecked(count * (ulong)sizeof(T)));

    public static bool TryAlloc<T>(out T* ptr) where T : unmanaged
    {
        ptr = Alloc<T>();
        return ptr != null;
    }

    public static bool TryAlloc<T>(ulong count, out T* ptr) where T : unmanaged
    {
        ptr = Alloc<T>(count);
        return ptr != null;
    }

    public static bool TryAllocZero<T>(out T* ptr) where T : unmanaged
    {
        ptr = AllocZero<T>();
        return ptr != null;
    }

    public static bool TryAllocZero<T>(ulong count, out T* ptr) where T : unmanaged
    {
        ptr = AllocZero<T>(count);
        return ptr != null;
    }

    private static void FreeLocked(void* ptr)
    {
        if (ptr == null) return;
        byte* p = (byte*)ptr - Hdr;
        if (p < start || p >= end) { BadFrees++; return; }

        ulong* h = (ulong*)p;
        if ((h[0] & 1) == 0) { BadFrees++; return; }     // double free

        ulong bs = h[0] & ~1UL;
        Used -= bs;
        Frees++;
        h[0] = bs;

        // merge with the next block
        byte* n = p + bs;
        if (n < end)
        {
            ulong* nh = (ulong*)n;
            if ((nh[0] & 1) == 0) { bs += nh[0]; h[0] = bs; }
        }

        // merge into the previous block
        if (h[1] != 0)
        {
            byte* pv = p - h[1];
            ulong* ph = (ulong*)pv;
            if ((ph[0] & 1) == 0)
            {
                ph[0] += bs;
                p = pv;
                bs = ph[0];
            }
        }

        // whoever follows now has a new previous size
        byte* nx = p + bs;
        if (nx < end) ((ulong*)nx)[1] = bs;
    }

    public static ulong SizeOf(void* ptr)
    {
        ulong* h = (ulong*)((byte*)ptr - Hdr);
        return (h[0] & ~1UL) - Hdr;
    }

    public static void* Realloc(void* ptr, ulong size)
    {
        if (ptr == null) return Alloc(size);
        ulong old = SizeOf(ptr);
        if (size <= old) return ptr;

        void* n = Alloc(size);
        if (n == null) return null;
        Copy(n, ptr, old);
        Free(ptr);
        return n;
    }

    // ------------------------------------------------------------ helpers

    public static void Fill(void* dst, byte v, ulong n)
    {
        if (n == 0) return;
        if (Cpu.Ready) { Cpu.Memset(dst, v, n); return; }
        byte* d = (byte*)dst;
        for (ulong i = 0; i < n; i++) d[i] = v;
    }

    public static void Copy(void* dst, void* src, ulong n)
    {
        if (n == 0) return;
        if (Cpu.Ready) { Cpu.Memcpy(dst, src, n); return; }
        byte* d = (byte*)dst; byte* s = (byte*)src;
        for (ulong i = 0; i < n; i++) d[i] = s[i];
    }

    // ------------------------------------------------------------ diagnostics

    public static ulong LargestFree()
    {
        ulong best = 0;
        byte* p = start;
        while (p < end)
        {
            ulong w = ((ulong*)p)[0];
            ulong bs = w & ~1UL;
            if ((w & 1) == 0 && bs > best) best = bs;
            p += bs;
        }
        return best - (best >= Hdr ? Hdr : best);
    }

    // Walks every block: sizes sane, prev links match, no two free blocks adjacent,
    // sizes add up to the region. Sets Blocks.
    public static bool Check()
    {
        Mutex* m = Locks.HeapMutex();
        Mutex.Acquire(m);
        bool r = CheckLocked();
        Mutex.Release(m);
        return r;
    }

    static bool CheckLocked()
    {
        Blocks = 0;
        byte* p = start;
        ulong prev = 0;
        bool prevFree = false;
        while (p < end)
        {
            ulong* h = (ulong*)p;
            ulong bs = h[0] & ~1UL;
            bool free = (h[0] & 1) == 0;
            if (bs < MinBlock || (bs & 15) != 0 || p + bs > end) return false;
            if (h[1] != prev) return false;
            if (free && prevFree) return false;
            prev = bs;
            prevFree = free;
            p += bs;
            Blocks++;
        }
        return p == end;
    }
}