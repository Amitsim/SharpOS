using SharpKernel.Abi;
using SharpKernel.Cpu;
using SharpKernel.Memory;
using SharpKernel.Processes;
using SharpOS.TestKit;

namespace SharpKernel.Tests;

public unsafe partial struct AnonymousMemoryTests
{
    private const ulong Base = MemoryLayout.MapRangeStart;
    private Process* _proc;

    public AnonymousMemoryTests()
    {
        _proc = TestProcess.Create();
        Assert.NotNull(_proc);
    }

    public void Dispose()
    {
        TestProcess.Destroy(_proc);
    }

    private bool Mapped(ulong va) => PageTables.IsMapped(_proc->PageMapAddress, new VirtualAddress(va));

    [Fact]
    public void Map_gives_zeroed_writable_pages_and_unmap_refunds_quota_and_frames()
    {
        ulong chargedBefore = _proc->ChargedPages;

        // Warm-up cycle builds the intermediate page tables, so the frame count below is exact.
        Assert.Status(KernelResult.Ok, AnonymousMemory.Map(_proc, Base, 4, 1));
        Assert.Status(KernelResult.Ok, AnonymousMemory.Unmap(_proc, Base, 4));

        ulong freeBefore = PhysicalMemoryAllocator.FreeFrames;
        Assert.Status(KernelResult.Ok, AnonymousMemory.Map(_proc, Base, 4, 1));
        Assert.True(_proc->ChargedPages == chargedBefore + 4);
        Assert.True(UserMemory.IsWritable(_proc->PageMapAddress, new VirtualAddress(Base), 4 * 4096));

        byte* probe = stackalloc byte[64];
        byte* back = stackalloc byte[64];
        for (int i = 0; i < 64; i++) probe[i] = 0xFF;
        Assert.True(UserMemory.CopyFromUser(_proc->PageMapAddress, new VirtualAddress(Base + 3 * 4096 + 100), probe, 64));
        for (int i = 0; i < 64; i++) Assert.True(probe[i] == 0);

        // A write that crosses a page boundary inside the mapping must round-trip.
        for (int i = 0; i < 64; i++) probe[i] = (byte)(i + 1);
        Assert.True(UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(Base + 4090), probe, 64));
        Assert.True(UserMemory.CopyFromUser(_proc->PageMapAddress, new VirtualAddress(Base + 4090), back, 64));
        for (int i = 0; i < 64; i++) Assert.True(back[i] == (byte)(i + 1));

        Assert.Status(KernelResult.Ok, AnonymousMemory.Unmap(_proc, Base, 4));
        Assert.True(_proc->ChargedPages == chargedBefore);
        Assert.True(PhysicalMemoryAllocator.FreeFrames == freeBefore);
        Assert.True(!Mapped(Base));
        Assert.True(!UserMemory.IsWritable(_proc->PageMapAddress, new VirtualAddress(Base), 1));
    }

    [Fact]
    public void Read_only_mapping_rejects_writes_and_remapping_after_unmap_gets_fresh_zero_pages()
    {
        Assert.Status(KernelResult.Ok, AnonymousMemory.Map(_proc, Base, 1, 0));
        Assert.True(UserMemory.IsReadable(_proc->PageMapAddress, new VirtualAddress(Base), 4096));
        Assert.True(!UserMemory.IsWritable(_proc->PageMapAddress, new VirtualAddress(Base), 1));
        Assert.Status(KernelResult.Ok, AnonymousMemory.Unmap(_proc, Base, 1));

        Assert.Status(KernelResult.Ok, AnonymousMemory.Map(_proc, Base, 1, 1));
        byte* b = stackalloc byte[1];
        b[0] = 0x5A;
        Assert.True(UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(Base), b, 1));
        Assert.Status(KernelResult.Ok, AnonymousMemory.Unmap(_proc, Base, 1));

        Assert.Status(KernelResult.Ok, AnonymousMemory.Map(_proc, Base, 1, 1));
        b[0] = 0xFF;
        Assert.True(UserMemory.CopyFromUser(_proc->PageMapAddress, new VirtualAddress(Base), b, 1));
        Assert.True(b[0] == 0);   // a recycled frame must never leak the previous contents
    }

    [Fact]
    public void Map_validates_arguments_and_protects_non_map_regions()
    {
        ulong chargedBefore = _proc->ChargedPages;

        Assert.Status(KernelResult.Invalid, AnonymousMemory.Map(_proc, Base, 1, 2));        // unknown flag
        Assert.Status(KernelResult.Invalid, AnonymousMemory.Map(_proc, Base, 0, 1));        // zero pages
        Assert.Status(KernelResult.TooBig, AnonymousMemory.Map(_proc, Base, AnonymousMemory.MaxPagesPerCall + 1, 1));
        Assert.Status(KernelResult.OutOfRange, AnonymousMemory.Map(_proc, Base + 1, 1, 1)); // misaligned
        Assert.Status(KernelResult.OutOfRange, AnonymousMemory.Map(_proc, Base - 4096, 1, 1));
        Assert.Status(KernelResult.OutOfRange, AnonymousMemory.Map(_proc, MemoryLayout.MapRangeEnd, 1, 1));
        Assert.Status(KernelResult.OutOfRange, AnonymousMemory.Map(_proc, MemoryLayout.MapRangeEnd - 4096, 2, 1));
        Assert.Status(KernelResult.OutOfRange, AnonymousMemory.Map(_proc, 0xFFFFFFFFFFFFF000UL, 1, 1));
        Assert.Status(KernelResult.OutOfRange, AnonymousMemory.Map(_proc, MemoryLayout.UserLow, 1, 1));  // ELF image area
        Assert.Status(KernelResult.OutOfRange, AnonymousMemory.Map(_proc, MemoryLayout.RingVa, 1, 1));   // shared system pages

        Assert.True(_proc->ChargedPages == chargedBefore);
        Assert.True(!Mapped(Base));
    }

    [Fact]
    public void Overlap_is_busy_without_side_effects_and_object_mappings_are_not_unmappable_here()
    {
        int mem = MemoryObject.Create(_proc, 1, 0);
        Assert.True(mem >= 0);
        ulong objVa = Base + 8 * 4096;
        Assert.Status(KernelResult.Ok, (int)MemoryObject.Map(_proc, (ulong)mem, new VirtualAddress(objVa), 1));

        // Range [6, 10) overlaps the object at page 8: must fail before mapping pages 6 and 7.
        Assert.Status(KernelResult.Busy, AnonymousMemory.Map(_proc, Base + 6 * 4096, 4, 1));
        Assert.True(!Mapped(Base + 6 * 4096));
        Assert.True(!Mapped(Base + 7 * 4096));

        Assert.Status(KernelResult.Ok, AnonymousMemory.Map(_proc, Base, 4, 1));
        Assert.Status(KernelResult.Busy, AnonymousMemory.Map(_proc, Base + 3 * 4096, 2, 1));
        Assert.True(!Mapped(Base + 4 * 4096));

        // The object mapping is not anonymous memory.
        Assert.Status(KernelResult.WrongType, AnonymousMemory.Unmap(_proc, objVa, 1));
        Assert.True(Mapped(objVa));

        // And a MemoryObject cannot be mapped on top of anonymous pages.
        int mem2 = MemoryObject.Create(_proc, 1, 0);
        Assert.True(mem2 >= 0);
        int mapStatus = (int)MemoryObject.Map(_proc, (ulong)mem2, new VirtualAddress(Base), 1);
        Assert.Status(KernelResult.Busy, mapStatus);
    }

    [Fact]
    public void Quota_is_enforced_before_anything_is_mapped()
    {
        _proc->PageQuota = _proc->ChargedPages + 2;

        Assert.Status(KernelResult.QuotaExceeded, AnonymousMemory.Map(_proc, Base, 3, 1));
        Assert.True(!Mapped(Base));
        Assert.Status(KernelResult.Ok, AnonymousMemory.Map(_proc, Base, 2, 1));
        Assert.Status(KernelResult.QuotaExceeded, AnonymousMemory.Map(_proc, Base + 4 * 4096, 1, 1));
    }

    [Fact]
    public void Unmap_supports_partial_ranges_and_is_all_or_nothing()
    {
        ulong chargedBefore = _proc->ChargedPages;
        Assert.Status(KernelResult.Ok, AnonymousMemory.Map(_proc, Base, 4, 1));

        // Punch out the middle two pages.
        Assert.Status(KernelResult.Ok, AnonymousMemory.Unmap(_proc, Base + 4096, 2));
        Assert.True(Mapped(Base));
        Assert.True(!Mapped(Base + 4096));
        Assert.True(!Mapped(Base + 2 * 4096));
        Assert.True(Mapped(Base + 3 * 4096));
        Assert.True(_proc->ChargedPages == chargedBefore + 2);

        // The range now has a hole: nothing may be unmapped, not even the valid first page.
        Assert.Status(KernelResult.NotFound, AnonymousMemory.Unmap(_proc, Base, 4));
        Assert.True(Mapped(Base));
        Assert.True(Mapped(Base + 3 * 4096));

        Assert.Status(KernelResult.NotFound, AnonymousMemory.Unmap(_proc, Base + 100 * 4096, 1));
        Assert.Status(KernelResult.OutOfRange, AnonymousMemory.Unmap(_proc, MemoryLayout.UserLow, 1));
        Assert.Status(KernelResult.Invalid, AnonymousMemory.Unmap(_proc, Base, 0));

        Assert.Status(KernelResult.Ok, AnonymousMemory.Unmap(_proc, Base, 1));
        Assert.Status(KernelResult.Ok, AnonymousMemory.Unmap(_proc, Base + 3 * 4096, 1));
        Assert.True(_proc->ChargedPages == chargedBefore);
    }

    [Fact]
    public void Process_destruction_frees_anonymous_frames()
    {
        ulong freeBefore = PhysicalMemoryAllocator.FreeFrames;

        Process* p = TestProcess.Create();
        Assert.NotNull(p);
        Assert.Status(KernelResult.Ok, AnonymousMemory.Map(p, Base, 16, 1));
        Assert.True(PhysicalMemoryAllocator.FreeFrames < freeBefore);

        TestProcess.Destroy(p);
        Assert.True(PhysicalMemoryAllocator.FreeFrames == freeBefore);
    }

    [OomSweep]
    public static void Anonymous_map_rolls_back_on_oom()
    {
        Process* p = TestProcess.Create();
        if (p == null)
        {
            Assert.True(Oom.Injected);
            return;
        }

        ulong chargedBefore = p->ChargedPages;
        int rc = AnonymousMemory.Map(p, Base, 8, 1);
        if (rc != 0)
        {
            Assert.True(Oom.Injected);
            Assert.True(p->ChargedPages == chargedBefore);
            for (ulong i = 0; i < 8; i++)
            {
                Assert.True(!PageTables.IsMapped(p->PageMapAddress, new VirtualAddress(Base + i * 4096)));
            }
        }
        else
        {
            Assert.True(!Oom.Injected);
            Assert.Status(KernelResult.Ok, AnonymousMemory.Unmap(p, Base, 8));
            Assert.True(p->ChargedPages == chargedBefore);
        }

        TestProcess.Destroy(p);
    }
}

public unsafe partial struct VaAllocatorTests
{
    private const ulong Start = 1UL << 41;
    private VaRange* _storage;

    public VaAllocatorTests()
    {
        _storage = KernelHeap.AllocateZeroed<VaRange>(8);
        Assert.NotNull(_storage);
    }

    public void Dispose()
    {
        KernelHeap.Free(_storage);
    }

    private VirtualAddressAllocator Make(ulong arenaPages, uint capacity = 8)
    {
        VirtualAddressAllocator a = default;
        a.Initialize(Start, Start + arenaPages * 4096, _storage, capacity);
        return a;
    }

    [Fact]
    public void Reservations_are_sequential_aligned_and_separated_by_a_guard_page()
    {
        VirtualAddressAllocator a = Make(1024);
        ulong first = a.Reserve(4);
        ulong second = a.Reserve(2);

        Assert.True(first == Start);
        Assert.True(second == first + 5 * 4096);          // 4 pages + 1 guard
        Assert.True((first & 0xFFF) == 0 && (second & 0xFFF) == 0);
        Assert.True(a.ReservedBytes == (5 + 3) * 4096UL);
    }

    [Fact]
    public void Release_reuses_exact_fit_coalesces_neighbours_and_lowers_the_cursor()
    {
        VirtualAddressAllocator a = Make(1024);
        ulong ra = a.Reserve(1);
        ulong rb = a.Reserve(2);
        ulong rc = a.Reserve(1);

        Assert.True(a.Release(rb, 2));
        Assert.True(a.FreeRangeCount == 1);
        Assert.True(a.Reserve(2) == rb);                  // exact fit reuses the hole
        Assert.True(a.FreeRangeCount == 0);

        Assert.True(a.Release(rb, 2));
        Assert.True(a.Release(ra, 1));                    // merges into the hole after it
        Assert.True(a.FreeRangeCount == 1);
        Assert.True(a.Release(rc, 1));                    // topmost: cursor drops, then merges back to the start

        Assert.True(a.FreeRangeCount == 0);
        Assert.True(a.Cursor == Start);
        Assert.True(a.ReservedBytes == 0);
    }

    [Fact]
    public void Split_hole_serves_smaller_requests_first_fit()
    {
        VirtualAddressAllocator a = Make(1024);
        ulong big = a.Reserve(7);                          // 8 pages with guard
        ulong tail = a.Reserve(1);
        Assert.True(a.Release(big, 7));

        ulong small = a.Reserve(2);                        // 3 pages carved from the front of the hole
        Assert.True(small == big);
        ulong next = a.Reserve(2);
        Assert.True(next == big + 3 * 4096);
        Assert.True(tail != 0);
    }

    [Fact]
    public void Release_rejects_double_free_foreign_and_misaligned_addresses()
    {
        VirtualAddressAllocator a = Make(1024);
        ulong r1 = a.Reserve(2);
        ulong r2 = a.Reserve(2);

        Assert.True(a.Release(r1, 2));
        Assert.True(!a.Release(r1, 2));                    // double free
        Assert.True(!a.Release(r1 + 4096, 1));             // inside a free range
        Assert.True(!a.Release(r2 + 1, 2));                // misaligned
        Assert.True(!a.Release(Start - 4096, 1));          // below the arena
        Assert.True(!a.Release(Start + 900 * 4096, 1));    // never handed out
        Assert.True(!a.Release(r2, 0));
        Assert.True(a.Release(r2, 2));
    }

    [Fact]
    public void Exhaustion_and_overflow_return_zero()
    {
        VirtualAddressAllocator a = Make(3);
        Assert.True(a.Reserve(0) == 0);
        Assert.True(a.Reserve(0xFFFFFFFFFFFFFFFFUL) == 0);
        Assert.True(a.Reserve(3) == 0);                    // needs 4 pages with the guard
        ulong r = a.Reserve(1);
        Assert.True(r != 0);
        Assert.True(a.Reserve(1) == 0);                    // 1 page left, needs 2
        Assert.True(a.Release(r, 1));
        Assert.True(a.Reserve(2) == r);                    // 3 pages fit exactly
    }

    [Fact]
    public void Full_range_table_refuses_a_hole_but_still_lowers_the_cursor()
    {
        VirtualAddressAllocator a = Make(1024, capacity: 2);
        ulong r0 = a.Reserve(1);
        a.Reserve(1);
        ulong r2 = a.Reserve(1);
        a.Reserve(1);
        ulong r4 = a.Reserve(1);
        ulong r5 = a.Reserve(1);

        Assert.True(a.Release(r0, 1));
        Assert.True(a.Release(r2, 1));
        ulong reservedBefore = a.ReservedBytes;

        Assert.True(!a.Release(r4, 1));                    // would need a third table entry
        Assert.True(a.ReservedBytes == reservedBefore);

        Assert.True(a.Release(r5, 1));                     // topmost needs no table space
        Assert.True(a.ReservedBytes == reservedBefore - 2 * 4096);
    }
}

public unsafe partial struct FreeListHeapTests
{
    private const ulong RegionSize = 16384;
    private FreeListHeap _heap;
    private byte* _region;

    public FreeListHeapTests()
    {
        _heap = default;
        _region = (byte*)KernelHeap.Allocate(RegionSize);
        Assert.NotNull(_region);
        Assert.True(_heap.AddRegion(_region, RegionSize));
    }

    public void Dispose()
    {
        KernelHeap.Free(_region);
    }

    private static bool Overlaps(byte* a, ulong aLength, byte* b, ulong bLength) =>
        a < b + bLength && b < a + aLength;

    [Fact]
    public void Allocations_are_aligned_disjoint_and_freeing_everything_restores_one_block()
    {
        byte* a = (byte*)_heap.Allocate(100);
        byte* b = (byte*)_heap.Allocate(100);
        byte* c = (byte*)_heap.Allocate(1);
        Assert.True(a != null && b != null && c != null);
        Assert.True(((ulong)a & 15) == 0 && ((ulong)b & 15) == 0 && ((ulong)c & 15) == 0);
        Assert.True(!Overlaps(a, 100, b, 100) && !Overlaps(a, 100, c, 1) && !Overlaps(b, 100, c, 1));

        for (int i = 0; i < 100; i++) { a[i] = 0xAA; b[i] = 0xBB; }
        c[0] = 0xCC;
        for (int i = 0; i < 100; i++) Assert.True(a[i] == 0xAA && b[i] == 0xBB);
        Assert.True(FreeListHeap.VerifyRegion(_region, RegionSize));

        Assert.True(_heap.Free(b));                         // middle first: no neighbour is free yet
        Assert.True(_heap.Free(a));                         // merges forward into b
        Assert.True(_heap.Free(c));                         // merges backward and forward

        Assert.True(_heap.UsedBytes == 0);
        Assert.True(_heap.FreeBlockCount() == 1);
        Assert.True(_heap.LargestFreeBlock() == RegionSize - 32);
        Assert.True(FreeListHeap.VerifyRegion(_region, RegionSize));
    }

    [Fact]
    public void Exhaustion_returns_null_and_everything_can_be_returned()
    {
        void** blocks = (void**)KernelHeap.AllocateZeroed(64 * 8);
        Assert.NotNull(blocks);

        int count = 0;
        while (count < 64)
        {
            void* p = _heap.Allocate(1000);
            if (p == null) break;
            blocks[count++] = p;
        }

        Assert.True(count >= 10 && count < 64);
        Assert.True(_heap.Allocate(1000) == null);
        Assert.True(_heap.Allocate(0xFFFFFFFFFFFFFFFFUL) == null);
        Assert.True(FreeListHeap.VerifyRegion(_region, RegionSize));

        for (int i = count - 1; i >= 0; i--) Assert.True(_heap.Free(blocks[i]));
        Assert.True(_heap.FreeBlockCount() == 1);
        Assert.True(_heap.LargestFreeBlock() == RegionSize - 32);
        KernelHeap.Free(blocks);
    }

    [Fact]
    public void Zero_size_succeeds_and_double_free_is_rejected()
    {
        void* z = _heap.Allocate(0);
        Assert.True(z != null);
        Assert.True(_heap.Free(z));
        Assert.True(!_heap.Free(z));
        Assert.True(_heap.InvalidFreeCount == 1);
        Assert.True(_heap.Free(null));                      // free(NULL) is a no-op

        void* p = _heap.Allocate(64);
        Assert.True(!_heap.Free((byte*)p + 8));             // misaligned interior pointer
        Assert.True(_heap.Free(p));
        Assert.True(FreeListHeap.VerifyRegion(_region, RegionSize));
    }

    [Fact]
    public void Reallocate_grows_with_data_shrinks_in_place_and_handles_null()
    {
        byte* p = (byte*)_heap.Allocate(40);
        for (int i = 0; i < 40; i++) p[i] = (byte)(i + 1);
        Assert.True(FreeListHeap.GetPayloadSize(p) >= 40);

        byte* q = (byte*)_heap.Reallocate(p, 4000);
        Assert.True(q != null);
        for (int i = 0; i < 40; i++) Assert.True(q[i] == (byte)(i + 1));

        Assert.True(_heap.Reallocate(q, 10) == q);          // shrink keeps the block
        Assert.True(_heap.Reallocate(q, 1000000) == null);  // too big: original must stay valid
        Assert.True(q[0] == 1);

        byte* fresh = (byte*)_heap.Reallocate(null, 16);
        Assert.True(fresh != null);
        Assert.True(_heap.Free(fresh));
        Assert.True(_heap.Free(q));
        Assert.True(_heap.FreeBlockCount() == 1);
    }

    [Fact]
    public void Second_region_serves_requests_the_first_cannot()
    {
        const ulong SecondSize = 8192;
        byte* second = (byte*)KernelHeap.Allocate(SecondSize);
        Assert.NotNull(second);
        Assert.True(_heap.AddRegion(second, SecondSize));
        Assert.True(_heap.RegionCount == 2);

        byte* big = (byte*)_heap.Allocate(15000);           // only fits the first region
        Assert.True(big != null && big >= _region && big < _region + RegionSize);

        byte* other = (byte*)_heap.Allocate(7000);          // first region is nearly full now
        Assert.True(other != null && other >= second && other < second + SecondSize);

        Assert.True(FreeListHeap.VerifyRegion(_region, RegionSize));
        Assert.True(FreeListHeap.VerifyRegion(second, SecondSize));

        Assert.True(_heap.Free(other));
        Assert.True(_heap.Free(big));
        Assert.True(_heap.FreeBlockCount() == 2);           // coalescing never crosses a region boundary
        Assert.True(FreeListHeap.VerifyRegion(_region, RegionSize));
        Assert.True(FreeListHeap.VerifyRegion(second, SecondSize));

        KernelHeap.Free(second);
    }

    [Fact]
    public void Random_alloc_free_churn_keeps_contents_and_invariants()
    {
        const int Slots = 48;
        void** ptr = (void**)KernelHeap.AllocateZeroed(Slots * 8);
        ulong* length = (ulong*)KernelHeap.AllocateZeroed(Slots * 8);
        Assert.True(ptr != null && length != null);

        uint seed = 0xC0FFEE;
        for (int round = 0; round < 2000; round++)
        {
            seed = seed * 1664525u + 1013904223u;
            int slot = (int)((seed >> 8) % Slots);

            if (ptr[slot] != null)
            {
                byte* data = (byte*)ptr[slot];
                for (ulong i = 0; i < length[slot]; i++) Assert.True(data[i] == (byte)(slot + 1));
                Assert.True(_heap.Free(ptr[slot]));
                ptr[slot] = null;
            }
            else
            {
                ulong size = 1 + ((seed >> 16) % 300);
                byte* data = (byte*)_heap.Allocate(size);
                if (data == null) continue;                  // region full: legal
                for (ulong i = 0; i < size; i++) data[i] = (byte)(slot + 1);
                ptr[slot] = data;
                length[slot] = size;
            }

            if ((round & 127) == 0) Assert.True(FreeListHeap.VerifyRegion(_region, RegionSize));
        }

        for (int i = 0; i < Slots; i++) if (ptr[i] != null) Assert.True(_heap.Free(ptr[i]));

        Assert.True(_heap.UsedBytes == 0);
        Assert.True(_heap.FreeBlockCount() == 1);
        Assert.True(FreeListHeap.VerifyRegion(_region, RegionSize));
        KernelHeap.Free(ptr);
        KernelHeap.Free(length);
    }
}

public unsafe partial struct TextBufferTests
{
    private static bool Same(byte* actual, string expected)
    {
        int i = 0;
        for (; i < expected.Length; i++) if (actual[i] != (byte)expected[i]) return false;
        return actual[i] == 0;
    }

    [Fact]
    public void Formats_numbers_hex_padding_and_addresses()
    {
        byte* storage = stackalloc byte[96];
        TextBuffer t = new TextBuffer(storage, 96);

        t.Append("n="); t.AppendInt(-42);
        t.Append(" u="); t.AppendUInt(0);
        t.Append(" m="); t.AppendInt(unchecked((long)0x8000000000000000UL));
        t.Append(" h="); t.AppendHex(0xBEEF);
        t.Append(" p="); t.AppendHex(0x2A, 8);
        t.Append(" ["); t.AppendPadded(7, 4); t.Append("]");
        t.Append(" ip="); t.AppendIPv4(0x0A00020Fu);

        Assert.True(Same(storage, "n=-42 u=0 m=-9223372036854775808 h=0xBEEF p=0x0000002A [   7] ip=10.0.2.15"));
        Assert.True(!t.Truncated);
        Assert.True(t.Length == 74);
    }

    [Fact]
    public void Truncates_instead_of_overflowing_and_stays_terminated()
    {
        byte* storage = stackalloc byte[8];
        TextBuffer t = new TextBuffer(storage, 8);
        t.Append("hello world");

        Assert.True(t.Truncated);
        Assert.True(t.Length == 7);
        Assert.True(Same(storage, "hello w"));

        t.Clear();
        Assert.True(!t.Truncated && t.Length == 0 && storage[0] == 0);

        byte* none = stackalloc byte[1];
        TextBuffer zero = new TextBuffer(none, 0);
        zero.AppendChar((byte)'x');                         // must not write anywhere
        Assert.True(zero.Truncated);
    }
}
