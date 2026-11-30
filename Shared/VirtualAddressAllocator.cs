// Page-granular virtual address range allocator: bump pointer + sorted, coalescing free list.
// Pure logic: the caller supplies the range-table storage, so it works before any heap exists.
// Every reservation carries one trailing unmapped guard page, so a linear overrun faults instead of
// silently running into the neighbouring mapping.

namespace SharpKernel.Abi;

public struct VaRange
{
    public ulong Start;
    public ulong Length;   // bytes, includes the guard page
}

public unsafe struct VirtualAddressAllocator
{
    public const ulong PageSize = 4096;

    private VaRange* _ranges;
    private uint _capacity;
    private uint _count;
    private ulong _start;
    private ulong _end;
    private ulong _cursor;
    private ulong _reserved;

    public readonly uint FreeRangeCount => _count;
    public readonly ulong Cursor => _cursor;
    public readonly ulong ReservedBytes => _reserved;

    public void Initialize(ulong start, ulong end, VaRange* storage, uint capacity)
    {
        _start = (start + 0xFFF) & ~0xFFFUL;
        _end = end & ~0xFFFUL;
        if (_end < _start) _end = _start;
        _cursor = _start;
        _ranges = storage;
        _capacity = capacity;
        _count = 0;
        _reserved = 0;
    }

    /// <summary>Returns the base of <paramref name="pages"/> usable pages (plus a hidden guard page), or 0.</summary>
    public ulong Reserve(ulong pages)
    {
        if (_ranges == null || pages == 0 || pages >= (_end - _start) / PageSize) return 0;
        ulong length = (pages + 1) * PageSize;

        for (uint i = 0; i < _count; i++)
        {
            if (_ranges[i].Length < length) continue;

            ulong va = _ranges[i].Start;
            if (_ranges[i].Length == length)
            {
                RemoveAt(i);
            }
            else
            {
                _ranges[i].Start += length;
                _ranges[i].Length -= length;
            }

            _reserved += length;
            return va;
        }

        if (length > _end - _cursor) return 0;

        ulong result = _cursor;
        _cursor += length;
        _reserved += length;
        return result;
    }

    /// <summary>Gives back a reservation. Rejects misaligned, foreign, overlapping (double free) and table-full releases.</summary>
    public bool Release(ulong va, ulong pages)
    {
        if (_ranges == null || pages == 0 || (va & 0xFFF) != 0) return false;
        if (pages >= (_end - _start) / PageSize) return false;

        ulong length = (pages + 1) * PageSize;
        if (va < _start || va >= _cursor || length > _cursor - va) return false;

        uint index = 0;
        while (index < _count && _ranges[index].Start < va) index++;

        if (index > 0 && _ranges[index - 1].Start + _ranges[index - 1].Length > va) return false;
        if (index < _count && va + length > _ranges[index].Start) return false;

        // Topmost reservation: lower the bump pointer instead of recording a range (never needs table space).
        if (va + length == _cursor)
        {
            _cursor = va;
            if (index > 0 && _ranges[index - 1].Start + _ranges[index - 1].Length == va)
            {
                _cursor = _ranges[index - 1].Start;
                RemoveAt(index - 1);
            }

            _reserved -= length;
            return true;
        }

        bool mergePrev = index > 0 && _ranges[index - 1].Start + _ranges[index - 1].Length == va;
        bool mergeNext = index < _count && va + length == _ranges[index].Start;

        if (mergePrev && mergeNext)
        {
            _ranges[index - 1].Length += length + _ranges[index].Length;
            RemoveAt(index);
        }
        else if (mergePrev)
        {
            _ranges[index - 1].Length += length;
        }
        else if (mergeNext)
        {
            _ranges[index].Start = va;
            _ranges[index].Length += length;
        }
        else
        {
            if (_count == _capacity) return false;
            for (uint i = _count; i > index; i--) _ranges[i] = _ranges[i - 1];
            _ranges[index].Start = va;
            _ranges[index].Length = length;
            _count++;
        }

        _reserved -= length;
        return true;
    }

    private void RemoveAt(uint index)
    {
        for (uint i = index; i + 1 < _count; i++) _ranges[i] = _ranges[i + 1];
        _count--;
    }
}
