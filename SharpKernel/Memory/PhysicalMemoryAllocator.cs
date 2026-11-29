// Physical 4 KiB page-frame bitmap allocator (1 = allocated, 0 = free).
//
// Before ExitBootServices, only an explicit arena claimed via UEFI AllocatePages is marked free so we never
// hand out memory firmware still owns. After ExitBootServices, BootHandoff releases Conventional and
// BootServices* regions into the same bitmap.

using SharpKernel.Boot;
using SharpKernel.Synchronization;

namespace SharpKernel.Memory;

/// <summary>Physical 4 KiB page-frame bitmap allocator.</summary>
internal static unsafe class PhysicalMemoryAllocator
{
    public const ulong PageSize = 4096;
    private const ulong MaxInitialArenaPages = 16384; // 64 MiB claimed from UEFI before ExitBootServices
    private const ulong OneMiB = 0x100000;

    private static ulong* s_bitmap;
    private static ulong s_bitmapWords;
    private static ulong s_searchHintWord;

    public static ulong TotalFrames { get; private set; }
    public static ulong FreeFrames { get; private set; }
    public static PhysicalAddress ArenaBase { get; private set; }
    public static ulong ArenaFrameCount { get; private set; }
    public static PhysicalAddress BitmapBase { get; private set; }
    public static ulong BitmapPageCount { get; private set; }

    /// <summary>
    /// Allocates the frame bitmap from UEFI firmware and claims the initial usable arena.
    /// Must run before <c>ExitBootServices</c>.
    /// </summary>
    public static bool Initialize(EfiBootServices* bootServices)
    {
        // Pass 1: determine the highest reclaimable physical address (ignore 64-bit MMIO windows).
        if (!TryLoadMemoryMap(bootServices, out EfiMemoryMap map))
        {
            return false;
        }

        ulong highestAddress = 0;
        for (ulong i = 0; i < map.Count; i++)
        {
            EfiMemoryDescriptor* desc = map.GetDescriptor(i);
            if (!IsReclaimableType(desc->Type))
            {
                continue;
            }

            ulong end = desc->PhysicalStart + desc->NumberOfPages * PageSize;
            if (end > highestAddress)
            {
                highestAddress = end;
            }
        }
        bootServices->FreePool(map.Entries);

        if (highestAddress == 0)
        {
            return false;
        }

        // Allocate the bitmap itself from UEFI LoaderData (kept permanently).
        TotalFrames = highestAddress / PageSize;
        s_bitmapWords = (TotalFrames + 63) / 64;
        BitmapPageCount = (s_bitmapWords * sizeof(ulong) + PageSize - 1) / PageSize;

        ulong bitmapAddr = 0;
        if (EfiStatus.IsError(
                bootServices->AllocatePages(EfiAllocateType.AnyPages, EfiMemoryType.LoaderData, BitmapPageCount, &bitmapAddr)))
        {
            return false;
        }

        BitmapBase = new PhysicalAddress(bitmapAddr);
        s_bitmap = (ulong*)bitmapAddr;
        for (ulong i = 0; i < s_bitmapWords; i++)
        {
            s_bitmap[i] = 0xFFFFFFFFFFFFFFFFUL; // Everything starts marked allocated
        }
        FreeFrames = 0;

        // Pass 2: reload the map (bitmap allocation mutated it) and claim the largest conventional run above 1 MiB.
        if (!TryLoadMemoryMap(bootServices, out map))
        {
            return false;
        }

        ulong bestStart = 0;
        ulong bestPages = 0;
        for (ulong i = 0; i < map.Count; i++)
        {
            EfiMemoryDescriptor* desc = map.GetDescriptor(i);
            if (desc->Type != EfiMemoryType.Conventional || desc->PhysicalStart < OneMiB)
            {
                continue;
            }

            if (desc->NumberOfPages > bestPages)
            {
                bestStart = desc->PhysicalStart;
                bestPages = desc->NumberOfPages;
            }
        }
        bootServices->FreePool(map.Entries);

        if (bestPages == 0)
        {
            return false;
        }

        if (bestPages > MaxInitialArenaPages)
        {
            bestPages = MaxInitialArenaPages;
        }

        ulong arenaAddr = bestStart;
        if (EfiStatus.IsError(bootServices->AllocatePages(EfiAllocateType.Address, EfiMemoryType.LoaderData, bestPages, &arenaAddr)))
        {
            return false;
        }

        ArenaBase = new PhysicalAddress(bestStart);
        ArenaFrameCount = bestPages;
        s_searchHintWord = (bestStart / PageSize) / 64;
        MarkRangeFree(ArenaBase, bestPages);
        return true;
    }

    /// <summary>
    /// Allocates one 4 KiB physical frame, or returns <see cref="PhysicalAddress.Zero"/> if out of memory.
    /// </summary>
    public static PhysicalAddress AllocatePage()
    {
#if KTEST
        if (SharpOS.TestKit.OomHooks.ShouldFail()) return PhysicalAddress.Zero;
#endif
        using (Locks.PhysicalMemory.Enter())
        {
            return AllocatePageLocked();
        }
    }

    /// <summary>
    /// Allocates <paramref name="pageCount"/> physically contiguous frames, or returns <see cref="PhysicalAddress.Zero"/>.
    /// </summary>
    public static PhysicalAddress AllocateContiguousPages(ulong pageCount)
    {
#if KTEST
        if (SharpOS.TestKit.OomHooks.ShouldFail()) return PhysicalAddress.Zero;
#endif
        using (Locks.PhysicalMemory.Enter())
        {
            if (pageCount == 0 || pageCount > FreeFrames)
            {
                return PhysicalAddress.Zero;
            }

            if (pageCount == 1)
            {
                return AllocatePageLocked();
            }

            ulong runLength = 0;
            for (ulong frame = 0; frame < TotalFrames; frame++)
            {
                if ((frame & 63) == 0 && s_bitmap[frame >> 6] == 0xFFFFFFFFFFFFFFFFUL)
                {
                    runLength = 0;
                    frame += 63;
                    continue;
                }

                if ((s_bitmap[frame >> 6] & (1UL << (int)(frame & 63))) != 0)
                {
                    runLength = 0;
                    continue;
                }

                runLength++;
                if (runLength == pageCount)
                {
                    ulong firstFrame = frame + 1 - pageCount;
                    for (ulong i = 0; i < pageCount; i++)
                    {
                        ulong target = firstFrame + i;
                        s_bitmap[target >> 6] |= 1UL << (int)(target & 63);
                    }

                    FreeFrames -= pageCount;
                    return new PhysicalAddress(firstFrame * PageSize);
                }
            }

            return PhysicalAddress.Zero;
        }
    }

    /// <summary>
    /// Marks <paramref name="pageCount"/> physical frames as free. Frame 0 and out-of-range frames are ignored.
    /// </summary>
    public static void Free(PhysicalAddress address, ulong pageCount)
    {
        using (Locks.PhysicalMemory.Enter())
        {
            MarkRangeFree(address, pageCount);
        }
    }

    /// <summary>
    /// Zeros out the specified number of pages.
    /// </summary>
    /// <param name="address">Base physical address to zero.</param>
    /// <param name="pageCount">Number of 4 KiB pages to zero.</param>
    public static void ZeroPages(PhysicalAddress address, ulong pageCount)
    {
        if (pageCount == 0)
        {
            return;
        }

        MemoryOperations.Zero(address.ToPointer<byte>(), pageCount * PageSize);
    }

    private static PhysicalAddress AllocatePageLocked()
    {
        if (FreeFrames == 0)
        {
            return PhysicalAddress.Zero;
        }

        for (ulong offset = 0; offset < s_bitmapWords; offset++)
        {
            ulong wordIndex = s_searchHintWord + offset;
            if (wordIndex >= s_bitmapWords)
            {
                wordIndex -= s_bitmapWords;
            }

            ulong word = s_bitmap[wordIndex];
            if (word == 0xFFFFFFFFFFFFFFFFUL)
            {
                continue;
            }

            int bit = 0;
            while (((word >> bit) & 1UL) != 0)
            {
                bit++;
            }

            s_bitmap[wordIndex] = word | (1UL << bit);
            FreeFrames--;
            s_searchHintWord = wordIndex;
            return new PhysicalAddress((wordIndex * 64 + (ulong)bit) * PageSize);
        }

        return PhysicalAddress.Zero;
    }

    private static void MarkRangeFree(PhysicalAddress address, ulong pageCount)
    {
        if (address.IsZero || pageCount == 0)
            return;

        ulong startFrame = address.PageNumber;

        if (startFrame >= TotalFrames)
            return;

        ulong maxCount = TotalFrames - startFrame;
        if (pageCount > maxCount)
            pageCount = maxCount;

        const ulong minUsableFrame = OneMiB / PageSize;
        for (ulong i = 0; i < pageCount; i++)
        {
            ulong frame = startFrame + i;
            if (frame < minUsableFrame)
            {
                continue;
            }

            ulong mask = 1UL << (int)(frame & 63);
            if ((s_bitmap[frame >> 6] & mask) != 0)
            {
                s_bitmap[frame >> 6] &= ~mask;
                FreeFrames++;
            }
        }
    }

    private static bool TryLoadMemoryMap(EfiBootServices* bootServices, out EfiMemoryMap map)
    {
        map = default;
        ulong size = 0;
        ulong key = 0;
        ulong descriptorSize = 0;
        uint version = 0;

        bootServices->GetMemoryMap(&size, null, &key, &descriptorSize, &version);
        size += descriptorSize * 16;

        EfiMemoryDescriptor* buffer = null;
        if (EfiStatus.IsError(bootServices->AllocatePool(EfiMemoryType.LoaderData, size, (void**)&buffer)))
        {
            return false;
        }

        if (EfiStatus.IsError(bootServices->GetMemoryMap(&size, buffer, &key, &descriptorSize, &version)))
        {
            bootServices->FreePool(buffer);
            return false;
        }

        map = new EfiMemoryMap(buffer, size / descriptorSize, descriptorSize);
        return true;
    }

    private static bool IsReclaimableType(uint memoryType) =>
        memoryType == EfiMemoryType.Conventional ||
        memoryType == EfiMemoryType.LoaderCode ||
        memoryType == EfiMemoryType.LoaderData ||
        memoryType == EfiMemoryType.BootServicesCode ||
        memoryType == EfiMemoryType.BootServicesData ||
        memoryType == EfiMemoryType.AcpiReclaim;
}
