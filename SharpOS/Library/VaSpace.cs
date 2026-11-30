// Process-wide virtual address manager for the user map range.

using SharpKernel.Abi;

namespace SharpOS;

public static unsafe class VaSpace
{
    public const ulong ArenaStart = MemoryLayout.MapRangeStart + (1UL << 40);
    public const ulong ArenaEnd = MemoryLayout.MapRangeEnd;
    private const uint TableCapacity = 4096 / 16;   // one page of VaRange

    private static VirtualAddressAllocator s_allocator;
    private static bool s_ready;

    private static bool EnsureReady()
    {
        if (s_ready) return true;
        if (Syscall.MapAnonymous(ArenaStart, 1, writable: true) < 0) return false;

        s_allocator.Initialize(ArenaStart + 4096, ArenaEnd, (VirtualAddressRange*)ArenaStart, TableCapacity);
        s_ready = true;
        return true;
    }

    public static ulong ReservedBytes => s_ready ? s_allocator.ReservedBytes : 0;

    /// <summary>Reserves address space only (nothing is mapped). Returns 0 on failure. A guard page follows the range.</summary>
    public static ulong Reserve(uint pages) => EnsureReady() ? s_allocator.Reserve(pages) : 0;

    public static bool Release(ulong virtualAddress, uint pages) => s_ready && s_allocator.Release(virtualAddress, pages);

    /// <summary>Creates a memory object and maps it at a freshly reserved address. Returns 0 or a negative status.</summary>
    public static int CreateAndMap(uint pages, bool writable, out int handle, out ulong virtualAddress, bool contiguous = false)
    {
        handle = -1;
        virtualAddress = Reserve(pages);
        if (virtualAddress == 0) return (int)KernelResult.OutOfMemory;

        int memory = Syscall.CreateMemory(pages, contiguous);
        if (memory < 0)
        {
            Release(virtualAddress, pages);
            virtualAddress = 0;
            return memory;
        }

        int rc = Syscall.MapMemory(memory, virtualAddress, writable);
        if (rc < 0)
        {
            Syscall.Close(memory);
            Release(virtualAddress, pages);
            virtualAddress = 0;
            return rc;
        }

        handle = memory;
        return 0;
    }

    /// <summary>Closes the handle (which unmaps it) and returns the address range if <paramref name="owned"/> came from <see cref="Reserve"/>.</summary>
    public static void CloseAndRelease(int handle, ulong virtualAddress, uint pages, bool owned)
    {
        if (handle >= 0) Syscall.Close(handle);
        if (owned && virtualAddress != 0) Release(virtualAddress, pages);
    }
}
