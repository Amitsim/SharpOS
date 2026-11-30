// User-space heap: FreeListHeap grown on demand with anonymous pages. No handles consumed, single-threaded.
// Growth only: memory is never handed back to the kernel (it is reclaimed when the process exits).

using SharpKernel.Abi;

namespace SharpOS;

public static unsafe class Heap
{
    private const ulong MinGrowPages = 64;      // 256 KiB
    private const ulong MaxGrowPages = 8192;    // matches the kernel's per-call limit

    private static FreeListHeap s_heap;

    public static ulong TotalBytes => s_heap.TotalBytes;
    public static ulong UsedBytes => s_heap.UsedBytes;
    public static ulong InvalidFreeCount => s_heap.InvalidFreeCount;

    public static void* Allocate(ulong size)
    {
        void* p = s_heap.Allocate(size);
        if (p != null) return p;

        if (!Grow(size)) return null;
        return s_heap.Allocate(size);
    }

    public static void* AllocateZeroed(ulong count, ulong elementSize)
    {
        if (elementSize != 0 && count > 0xFFFFFFFFFFFFFFFFUL / elementSize) return null;

        ulong bytes = count * elementSize;
        byte* p = (byte*)Allocate(bytes);
        if (p != null)
        {
            for (ulong i = 0; i < bytes; i++) p[i] = 0;
        }
        return p;
    }

    public static bool Free(void* pointer) => s_heap.Free(pointer);

    public static void* Reallocate(void* pointer, ulong newSize)
    {
        void* p = s_heap.Reallocate(pointer, newSize);
        if (p != null || pointer == null && newSize == 0) return p;

        if (!Grow(newSize)) return null;
        return s_heap.Reallocate(pointer, newSize);
    }

    private static bool Grow(ulong size)
    {
        if (size > MaxGrowPages * 4096 - 64) return false;

        ulong needPages = (((size + 15) & ~15UL) + 64 + 4095) / 4096;
        ulong pages = needPages < MinGrowPages ? MinGrowPages : needPages;

        return TryGrow(pages) || (pages != needPages && TryGrow(needPages));
    }

    private static bool TryGrow(ulong pages)
    {
        ulong va = VaSpace.Reserve((uint)pages);
        if (va == 0) return false;

        if (Syscall.MapAnonymous(va, pages, writable: true) < 0)
        {
            VaSpace.Release(va, (uint)pages);
            return false;
        }

        if (!s_heap.AddRegion((void*)va, pages * 4096))
        {
            Syscall.UnmapAnonymous(va, pages);
            VaSpace.Release(va, (uint)pages);
            return false;
        }

        return true;
    }
}
