// First-fit boundary-tag heap with an explicit doubly linked free list. Pure logic over caller-supplied regions.
//
// Block:  [ size | inUse (8) | previousBlockSize (8) | payload... ]   payload is 16-byte aligned, min block 32.
// Region: [ block ... block ][ sentinel header: size 0, in use ]      the sentinel stops coalescing at the end;
//         the first block has previousBlockSize 0 and stops it at the start.
// Not thread safe (user processes have one thread today).

namespace SharpKernel.Abi;

public unsafe struct FreeListHeap
{
    private struct FreeNode
    {
        public FreeNode* Next;
        public FreeNode* Prev;
    }

    private const ulong HeaderSize = 16;
    private const ulong MinBlockSize = 32;
    private const ulong InUse = 1;

    private FreeNode* _head;

    public ulong TotalBytes { get; private set; }
    public ulong UsedBytes { get; private set; }
    public ulong AllocationCount { get; private set; }
    public ulong FreeCount { get; private set; }
    public ulong InvalidFreeCount { get; private set; }
    public uint RegionCount { get; private set; }

    /// <summary>Donates memory to the heap. Regions need not be adjacent.</summary>
    public bool AddRegion(void* start, ulong size)
    {
        if (!Align(start, ref size, out ulong begin)) return false;

        ulong blockSize = size - HeaderSize;
        ulong* first = (ulong*)begin;
        first[0] = blockSize;
        first[1] = 0;

        ulong* sentinel = (ulong*)(begin + blockSize);
        sentinel[0] = InUse;
        sentinel[1] = blockSize;

        Link((FreeNode*)(begin + HeaderSize));
        TotalBytes += size;
        RegionCount++;
        return true;
    }

    public void* Allocate(ulong size)
    {
        if (size == 0) size = 1;
        if (size > TotalBytes) return null;

        ulong need = ((size + 15) & ~15UL) + HeaderSize;
        if (need < MinBlockSize) need = MinBlockSize;

        for (FreeNode* node = _head; node != null; node = node->Next)
        {
            ulong* header = (ulong*)((byte*)node - HeaderSize);
            ulong blockSize = header[0];
            if (blockSize < need) continue;

            Unlink(node);

            if (blockSize - need >= MinBlockSize)
            {
                byte* tail = (byte*)header + need;
                ulong tailSize = blockSize - need;
                ((ulong*)tail)[0] = tailSize;
                ((ulong*)tail)[1] = need;
                ((ulong*)(tail + tailSize))[1] = tailSize;   // block after the tail (or the sentinel)
                Link((FreeNode*)(tail + HeaderSize));
                blockSize = need;
            }

            header[0] = blockSize | InUse;
            UsedBytes += blockSize;
            AllocationCount++;
            return (byte*)header + HeaderSize;
        }

        return null;
    }

    public bool Free(void* pointer)
    {
        if (pointer == null) return true;
        if (((ulong)pointer & 15) != 0) { InvalidFreeCount++; return false; }

        byte* block = (byte*)pointer - HeaderSize;
        ulong* header = (ulong*)block;
        if ((header[0] & InUse) == 0) { InvalidFreeCount++; return false; }

        ulong size = header[0] & ~InUse;
        UsedBytes -= size;
        FreeCount++;

        ulong* nextHeader = (ulong*)(block + size);
        if ((nextHeader[0] & InUse) == 0)
        {
            Unlink((FreeNode*)((byte*)nextHeader + HeaderSize));
            size += nextHeader[0];
        }

        ulong previousSize = header[1];
        if (previousSize != 0)
        {
            ulong* previousHeader = (ulong*)(block - previousSize);
            if ((previousHeader[0] & InUse) == 0)
            {
                Unlink((FreeNode*)((byte*)previousHeader + HeaderSize));
                header[0] = 0;                      // stale header must never look "in use" again (double-free detection)
                size += previousSize;
                block = (byte*)previousHeader;
                header = previousHeader;
            }
        }

        header[0] = size;
        ((ulong*)(block + size))[1] = size;
        Link((FreeNode*)(block + HeaderSize));
        return true;
    }

    public static ulong GetPayloadSize(void* pointer) =>
        (((ulong*)((byte*)pointer - HeaderSize))[0] & ~InUse) - HeaderSize;

    /// <summary>Grows by allocate-copy-free; shrinking keeps the block. Returns null (original untouched) on failure.</summary>
    public void* Reallocate(void* pointer, ulong newSize)
    {
        if (pointer == null) return Allocate(newSize);

        ulong capacity = GetPayloadSize(pointer);
        if (newSize <= capacity) return pointer;

        void* replacement = Allocate(newSize);
        if (replacement == null) return null;

        byte* d = (byte*)replacement;
        byte* s = (byte*)pointer;
        for (ulong i = 0; i < capacity; i++) d[i] = s[i];

        Free(pointer);
        return replacement;
    }

    public readonly uint FreeBlockCount()
    {
        uint n = 0;
        for (FreeNode* node = _head; node != null; node = node->Next) n++;
        return n;
    }

    public readonly ulong LargestFreeBlock()
    {
        ulong best = 0;
        for (FreeNode* node = _head; node != null; node = node->Next)
        {
            ulong payload = ((ulong*)((byte*)node - HeaderSize))[0] - HeaderSize;
            if (payload > best) best = payload;
        }
        return best;
    }

    /// <summary>Walks one region (same arguments as <see cref="AddRegion"/>) and checks every boundary-tag invariant.</summary>
    public static bool VerifyRegion(void* start, ulong size)
    {
        if (!Align(start, ref size, out ulong begin)) return false;

        byte* cursor = (byte*)begin;
        byte* end = cursor + size - HeaderSize;
        ulong expectedPrevious = 0;
        bool previousFree = false;

        while (cursor < end)
        {
            ulong* header = (ulong*)cursor;
            ulong blockSize = header[0] & ~InUse;
            bool free = (header[0] & InUse) == 0;

            if (blockSize < MinBlockSize || (blockSize & 15) != 0 || blockSize > (ulong)(end - cursor)) return false;
            if (header[1] != expectedPrevious) return false;
            if (free && previousFree) return false;     // two adjacent free blocks: coalescing missed

            expectedPrevious = blockSize;
            previousFree = free;
            cursor += blockSize;
        }

        if (cursor != end) return false;
        ulong* sentinel = (ulong*)end;
        return sentinel[0] == InUse && sentinel[1] == expectedPrevious;
    }

    private static bool Align(void* start, ref ulong size, out ulong begin)
    {
        begin = ((ulong)start + 15) & ~15UL;
        ulong lost = begin - (ulong)start;
        if (size < lost) return false;

        size = (size - lost) & ~15UL;
        return size >= MinBlockSize + HeaderSize;
    }

    private void Link(FreeNode* node)
    {
        node->Prev = null;
        node->Next = _head;
        if (_head != null) _head->Prev = node;
        _head = node;
    }

    private void Unlink(FreeNode* node)
    {
        if (node->Prev != null) node->Prev->Next = node->Next; else _head = node->Next;
        if (node->Next != null) node->Next->Prev = node->Prev;
    }
}
