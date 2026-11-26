using SharpKernel.Memory;

namespace SharpKernel.Cpu;

/// <summary>
/// Allocates kernel execution stacks backed by contiguous physical frames with an unmapped guard page at the bottom.
/// </summary>
internal static class KernelStack
{
    public const ulong BootStackPages = 16;

    public static PhysicalAddress BootGuard { get; private set; }
    public static PhysicalAddress BootBase { get; private set; }
    public static PhysicalAddress BootTop { get; private set; }

    /// <summary>Allocates the bootstrap processor kernel stack with an unmapped guard page.</summary>
    public static bool SetupBootStack()
    {
        if (!TryAllocate(BootStackPages, out PhysicalAddress guard, out PhysicalAddress top))
        {
            return false;
        }

        BootGuard = guard;
        BootBase = guard + PhysicalMemoryAllocator.PageSize;
        BootTop = top;
        return true;
    }

    /// <summary>
    /// Allocates <paramref name="usablePages"/> + 1 contiguous frames and unmaps the lowest page as a guard.
    /// </summary>
    public static bool TryAllocate(ulong usablePages, out PhysicalAddress guardAddress, out PhysicalAddress topAddress)
    {
        PhysicalAddress allocation = PhysicalMemoryAllocator.AllocateContiguousPages(usablePages + 1);
        if (allocation.IsZero)
        {
            guardAddress = PhysicalAddress.Zero;
            topAddress = PhysicalAddress.Zero;
            return false;
        }

        if (PageTables.UnmapKernelPage(allocation) != PageResult.Ok)
        {
            PhysicalMemoryAllocator.Free(allocation, usablePages + 1);
            guardAddress = PhysicalAddress.Zero;
            topAddress = PhysicalAddress.Zero;
            return false;
        }

        guardAddress = allocation;
        topAddress = allocation + (usablePages + 1) * PhysicalMemoryAllocator.PageSize;
        return true;
    }

    /// <summary>Remaps the guard page and frees a kernel stack allocation back to the physical allocator.</summary>
    public static void Free(PhysicalAddress guardAddress, ulong usablePages)
    {
        // Re-map the guard page before returning its frame, otherwise the next consumer faults on it.
        PageTables.MapKernelPage(guardAddress, guardAddress, PageTableFlags.Ram);
        PhysicalMemoryAllocator.Free(guardAddress, usablePages + 1);
    }
}
