// First-fit boundary-tag kernel heap backed by a fixed contiguous region from PhysicalMemoryAllocator.
//
// Block layout (16-byte aligned payloads):
//   [ size | inUseBit (8 bytes) | previousBlockSize (8 bytes) | payload... ]
//
// Splits blocks on allocation and coalesces adjacent free neighbors on Free.
// Not ISR-safe; page-aligned DMA buffers must come from PhysicalMemoryAllocator directly.

using SharpKernel.Synchronization;

namespace SharpKernel.Memory;

/// <summary>First-fit boundary-tag kernel heap allocator backed by contiguous physical pages.</summary>
internal static unsafe class KernelHeap
{
    private const ulong HeaderSize = 16;
    private const ulong MinimumBlockSize = 32;

    private static byte* s_start;
    private static byte* s_end;

    public static ulong TotalBytes { get; private set; }
    public static ulong UsedBytes { get; private set; }
    public static ulong AllocationCount { get; private set; }
    public static ulong FreeCount { get; private set; }
    public static ulong InvalidFreeCount { get; private set; }
    public static ulong BlockCount { get; private set; }

    /// <summary>Allocates the heap backing arena (halving down to 16 pages if needed) and initializes the free list.</summary>
    public static bool Initialize(ulong requestedPages)
    {
        PhysicalAddress arena = PhysicalAddress.Zero;
        while (requestedPages >= 16)
        {
            arena = PhysicalMemoryAllocator.AllocateContiguousPages(requestedPages);
            if (!arena.IsZero)
            {
                break;
            }

            requestedPages /= 2;
        }

        if (arena.IsZero)
        {
            return false;
        }

        s_start = arena.ToPointer<byte>();
        TotalBytes = requestedPages * PhysicalMemoryAllocator.PageSize;
        s_end = s_start + TotalBytes;

        ulong* initialHeader = (ulong*)s_start;
        initialHeader[0] = TotalBytes;
        initialHeader[1] = 0;

        UsedBytes = 0;
        AllocationCount = 0;
        FreeCount = 0;
        InvalidFreeCount = 0;
        return true;
    }

    /// <summary>Allocates at least <paramref name="size"/> bytes from the kernel heap, or returns <c>null</c> if exhausted.</summary>
    public static void* Allocate(ulong size)
    {
#if KTEST
        if (SharpOS.TestKit.OomHooks.ShouldFail()) return null;
#endif
        using (Locks.Heap.Enter())
        {
            return AllocateLocked(size);
        }
    }

    /// <summary>Allocates <paramref name="size"/> zero-initialized bytes from the kernel heap, or returns <c>null</c>.</summary>
    public static void* AllocateZeroed(ulong size)
    {
        void* pointer = Allocate(size);
        if (pointer != null)
        {
            MemoryOperations.Zero(pointer, size);
        }
        return pointer;
    }

    /// <summary>Allocates storage for a single <typeparamref name="T"/> element.</summary>
    public static T* Allocate<T>() where T : unmanaged => (T*)Allocate((ulong)sizeof(T));

    /// <summary>Allocates an array of <paramref name="count"/> <typeparamref name="T"/> elements with overflow checking.</summary>
    public static T* Allocate<T>(ulong count) where T : unmanaged
    {
        ulong elementSize = (ulong)sizeof(T);
        if (count > 0xFFFFFFFFFFFFFFFFUL / elementSize)
        {
            return null;
        }
        return (T*)Allocate(count * elementSize);
    }

    /// <summary>Allocates zero-initialized storage for a single <typeparamref name="T"/> element.</summary>
    public static T* AllocateZeroed<T>() where T : unmanaged => (T*)AllocateZeroed((ulong)sizeof(T));

    /// <summary>Allocates a zero-initialized array of <paramref name="count"/> <typeparamref name="T"/> elements.</summary>
    public static T* AllocateZeroed<T>(ulong count) where T : unmanaged
    {
        ulong elementSize = (ulong)sizeof(T);
        if (count > 0xFFFFFFFFFFFFFFFFUL / elementSize)
        {
            return null;
        }
        return (T*)AllocateZeroed(count * elementSize);
    }

    /// <summary>Attempts to allocate a single <typeparamref name="T"/> element.</summary>
    public static bool TryAllocate<T>(out T* pointer) where T : unmanaged
    {
        pointer = Allocate<T>();
        return pointer != null;
    }

    /// <summary>Attempts to allocate <paramref name="count"/> <typeparamref name="T"/> elements.</summary>
    public static bool TryAllocate<T>(ulong count, out T* pointer) where T : unmanaged
    {
        pointer = Allocate<T>(count);
        return pointer != null;
    }

    /// <summary>Attempts to allocate a zero-initialized <typeparamref name="T"/> element.</summary>
    public static bool TryAllocateZeroed<T>(out T* pointer) where T : unmanaged
    {
        pointer = AllocateZeroed<T>();
        return pointer != null;
    }

    /// <summary>Attempts to allocate <paramref name="count"/> zero-initialized <typeparamref name="T"/> elements.</summary>
    public static bool TryAllocateZeroed<T>(ulong count, out T* pointer) where T : unmanaged
    {
        pointer = AllocateZeroed<T>(count);
        return pointer != null;
    }

    /// <summary>Frees a heap allocation and coalesces adjacent free blocks.</summary>
    public static void Free(void* pointer)
    {
        if (pointer == null)
        {
            return;
        }

        using (Locks.Heap.Enter())
        {
            byte* block = (byte*)pointer - HeaderSize;
            if (block < s_start || block >= s_end)
            {
                InvalidFreeCount++;
                return;
            }

            ulong* header = (ulong*)block;
            if ((header[0] & 1) == 0)
            {
                InvalidFreeCount++;
                return;
            }

            ulong blockSize = header[0] & ~1UL;
            UsedBytes -= blockSize;
            FreeCount++;
            header[0] = blockSize;

            // Coalesce with the physically next block if free.
            byte* next = block + blockSize;
            if (next < s_end)
            {
                ulong* nextHeader = (ulong*)next;
                if ((nextHeader[0] & 1) == 0)
                {
                    blockSize += nextHeader[0];
                    header[0] = blockSize;
                }
            }

            // Coalesce into the physically previous block if free.
            if (header[1] != 0)
            {
                byte* prev = block - header[1];
                ulong* prevHeader = (ulong*)prev;
                if ((prevHeader[0] & 1) == 0)
                {
                    prevHeader[0] += blockSize;
                    block = prev;
                    blockSize = prevHeader[0];
                }
            }

            byte* following = block + blockSize;
            if (following < s_end)
            {
                ((ulong*)following)[1] = blockSize;
            }
        }
    }

    /// <summary>Returns the usable payload byte capacity of the heap block containing <paramref name="pointer"/>.</summary>
    public static ulong GetPayloadSize(void* pointer)
    {
        ulong* header = (ulong*)((byte*)pointer - HeaderSize);
        return (header[0] & ~1UL) - HeaderSize;
    }

    /// <summary>Resizes a heap allocation to at least <paramref name="newSize"/> bytes, copying existing data if relocated.</summary>
    public static void* Reallocate(void* pointer, ulong newSize)
    {
        if (pointer == null)
        {
            return Allocate(newSize);
        }

        ulong oldSize = GetPayloadSize(pointer);
        if (newSize <= oldSize)
        {
            return pointer;
        }

        void* replacement = Allocate(newSize);
        if (replacement == null)
        {
            return null;
        }

        MemoryOperations.Copy(replacement, pointer, oldSize);
        Free(pointer);
        return replacement;
    }

    /// <summary>Returns the largest contiguous payload size currently available in the heap.</summary>
    public static ulong GetLargestFreeBlockSize()
    {
        using (Locks.Heap.Enter())
        {
            ulong best = 0;
            byte* cursor = s_start;
            while (cursor < s_end)
            {
                ulong word = ((ulong*)cursor)[0];
                ulong blockSize = word & ~1UL;
                if ((word & 1) == 0 && blockSize > best)
                {
                    best = blockSize;
                }
                cursor += blockSize;
            }

            return best >= HeaderSize ? best - HeaderSize : 0;
        }
    }

    /// <summary>
    /// Walks every block and verifies boundary tags, sizes, and coalescing invariants.
    /// </summary>
    public static bool VerifyIntegrity()
    {
        using (Locks.Heap.Enter())
        {
            BlockCount = 0;
            byte* cursor = s_start;
            ulong expectedPrevSize = 0;
            bool prevWasFree = false;

            while (cursor < s_end)
            {
                ulong* header = (ulong*)cursor;
                ulong blockSize = header[0] & ~1UL;
                bool isFree = (header[0] & 1) == 0;

                if (blockSize < MinimumBlockSize || (blockSize & 15) != 0 || cursor + blockSize > s_end)
                {
                    return false;
                }

                if (header[1] != expectedPrevSize || (isFree && prevWasFree))
                {
                    return false;
                }

                expectedPrevSize = blockSize;
                prevWasFree = isFree;
                cursor += blockSize;
                BlockCount++;
            }

            return cursor == s_end;
        }
    }

    private static void* AllocateLocked(ulong size)
    {
        if (s_start == null || size > TotalBytes)
        {
            return null;
        }

        if (size == 0)
        {
            size = 1;
        }

        ulong needed = ((size + 15) & ~15UL) + HeaderSize;
        if (needed < MinimumBlockSize)
        {
            needed = MinimumBlockSize;
        }

        byte* cursor = s_start;
        while (cursor < s_end)
        {
            ulong* header = (ulong*)cursor;
            ulong blockSize = header[0] & ~1UL;

            if ((header[0] & 1) == 0 && blockSize >= needed)
            {
                if (blockSize - needed >= MinimumBlockSize)
                {
                    byte* tail = cursor + needed;
                    ulong* tailHeader = (ulong*)tail;
                    tailHeader[0] = blockSize - needed;
                    tailHeader[1] = needed;

                    byte* afterTail = tail + (blockSize - needed);
                    if (afterTail < s_end)
                    {
                        ((ulong*)afterTail)[1] = blockSize - needed;
                    }

                    blockSize = needed;
                }

                header[0] = blockSize | 1;
                UsedBytes += blockSize;
                AllocationCount++;
                return cursor + HeaderSize;
            }

            cursor += blockSize;
        }

        return null;
    }
}
