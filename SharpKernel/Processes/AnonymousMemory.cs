// Handle-less anonymous memory: fresh zeroed, process-owned pages mapped RW + NX inside the user map range.
//
// Frames are charged to Process.PageQuota on map and refunded on unmap; anything left is freed with the
// address space (the pages carry the Owned bit). Only Owned pages can be unmapped here, so the ELF image, ring,
// stack and shared MemoryObject mappings can never be torn down through this path.

using SharpKernel.Abi;
using SharpKernel.Memory;

namespace SharpKernel.Processes;

internal static unsafe class AnonymousMemory
{
    public const ulong MaxPagesPerCall = 8192; // 32 MiB, same ceiling as a MemoryObject
    private const ulong PageSize = PhysicalMemoryAllocator.PageSize;

    private static KernelResult ValidateRange(ulong address, ulong pageCount)
    {
        if (pageCount == 0) return KernelResult.Invalid;
        if (pageCount > MaxPagesPerCall) return KernelResult.TooBig;
        if ((address & 0xFFF) != 0) return KernelResult.OutOfRange;

        ulong length = pageCount * PageSize;
        if (address < MemoryLayout.MapRangeStart || address >= MemoryLayout.MapRangeEnd ||
            length > MemoryLayout.MapRangeEnd - address)
        {
            return KernelResult.OutOfRange;
        }

        return KernelResult.Ok;
    }

    /// <summary>Maps <paramref name="pageCount"/> zeroed pages at <paramref name="address"/>. flags: bit0 = writable.</summary>
    public static int Map(Process* process, ulong address, ulong pageCount, ulong flags)
    {
        if (!process->Handles.IsInitialized || (flags & ~1UL) != 0) return (int)KernelResult.Invalid;

        KernelResult check = ValidateRange(address, pageCount);
        if (check != KernelResult.Ok) return (int)check;

        if (process->ChargedPages + pageCount > process->PageQuota) return (int)KernelResult.QuotaExceeded;

        for (ulong i = 0; i < pageCount; i++)
        {
            if (PageTables.IsMapped(process->PageMapAddress, new VirtualAddress(address + i * PageSize)))
            {
                return (int)KernelResult.Busy;
            }
        }

        bool writable = (flags & 1) != 0;
        for (ulong i = 0; i < pageCount; i++)
        {
            PhysicalAddress frame = process->MapNewPage(new VirtualAddress(address + i * PageSize), writable, executable: false);
            if (frame.IsZero)
            {
                ReleasePages(process, address, i);
                return (int)KernelResult.OutOfMemory;
            }
        }

        return 0;
    }

    /// <summary>Unmaps and frees pages previously mapped with <see cref="Map"/>. All-or-nothing: validated before any page is touched.</summary>
    public static int Unmap(Process* process, ulong address, ulong pageCount)
    {
        if (!process->Handles.IsInitialized) return (int)KernelResult.Invalid;

        KernelResult check = ValidateRange(address, pageCount);
        if (check != KernelResult.Ok) return (int)check;

        for (ulong i = 0; i < pageCount; i++)
        {
            var va = new VirtualAddress(address + i * PageSize);
            if (!PageTables.IsMapped(process->PageMapAddress, va)) return (int)KernelResult.NotFound;
            if (!PageTables.IsUserOwned(process->PageMapAddress, va)) return (int)KernelResult.WrongType;
        }

        ReleasePages(process, address, pageCount);
        return 0;
    }

    private static void ReleasePages(Process* process, ulong address, ulong pageCount)
    {
        ulong freed = 0;
        for (ulong i = 0; i < pageCount; i++)
        {
            var va = new VirtualAddress(address + i * PageSize);
            if (PageTables.UnmapUserOwned(process->PageMapAddress, va, out PhysicalAddress frame) == PageResult.Ok)
            {
                PhysicalMemoryAllocator.Free(frame, 1);
                freed++;
            }
        }

        process->RefundQuota(freed);
    }
}
