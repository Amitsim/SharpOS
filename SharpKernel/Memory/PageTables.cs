// 4-level x86-64 paging: identity-mapped kernel space (PML4 slot 0) + per-process user address spaces.
//
// Boot identity map uses 2 MiB pages covering max(4 GiB, highest RAM, framebuffer end), capped at 512 GiB:
//   RAM = write-back, framebuffer = write-through (PAT WC), MMIO/holes = uncached (PCD | PWT).
// A 2 MiB entry splits into 512 x 4 KiB pages on demand when a sub-page mapping changes.

using SharpKernel.Boot;
using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Synchronization;

namespace SharpKernel.Memory;

/// <summary>Result codes returned by page-table mapping and unmapping operations.</summary>
internal enum PageResult
{
    Ok,
    NotReady,
    OutOfRange,
    OutOfPages,
    Misaligned,
    NotMapped,
    NotOwned,
}

/// <summary>Hardware cache and write flags for kernel page-table mappings.</summary>
/// <remarks>Bitflag enum; values may be combined with bitwise OR.</remarks>
internal enum PageTableFlags : ulong
{
    None = 0,
    Write = 0x02,
    WriteThrough = 0x08,
    CacheDisable = 0x10,
    Ram = Write,
    Mmio = Write | WriteThrough | CacheDisable,
}

/// <summary>Permission, ownership, and caching flags for user-mode page mappings.</summary>
/// <remarks>Bitflag enum; values may be combined with bitwise OR.</remarks>
internal enum UserMappingFlags : uint
{
    None = 0,
    Write = 1 << 0,
    Owned = 1 << 1,
    Executable = 1 << 2,
    Uncached = 1 << 3,
}

/// <summary>
/// Manages x86-64 page tables, MMIO aliases, PCID tracking, and cross-CPU TLB shootdowns.
/// </summary>
internal static unsafe class PageTables
{
    private const ulong AddressMask4Kb = 0x000FFFFFFFFFF000UL;
    private const ulong AddressMask2Mb = 0x000FFFFFFFE00000UL;
    private const ulong LargePageBit = 0x80UL;
    private const ulong PresentBit = 0x01UL;
    private const ulong WriteBit = 0x02UL;
    private const ulong UserBit = 0x04UL;
    private const ulong OwnedBit = 1UL << 9;      // Software AVL bit: process owns and frees this frame
    private const ulong NoExecuteBit = 1UL << 63;

    // Cache, attribute, and combined page-table entry masks
    private const ulong GlobalBit          = 0x100UL;
    private const ulong WriteThroughBit    = 0x08UL;
    private const ulong CacheDisableBit    = 0x10UL;
    private const ulong UncachedFlags      = WriteThroughBit | CacheDisableBit; // PCD | PWT (0x18)
    private const ulong BootPage2MbFlags   = PresentBit | WriteBit | LargePageBit | GlobalBit; // 0x183
    private const ulong PageAttributeMask  = GlobalBit | UncachedFlags; // 0x118
    private const ulong LargePage1GbMask   = LargePageBit | PresentBit; // 0x81
    private const ulong PteFlagMask        = WriteBit | UncachedFlags;  // 0x1A

    private const uint MaxPcid = 64;

    private struct AddressSpaceInfo
    {
        public ulong TlbGeneration;
        public ulong Generation;
        public uint InUse;
    }

    private static ulong s_pdpt;
    private static AddressSpaceInfo* s_pcidTable;
    private static ulong s_nextPcidGeneration;
    private static ulong s_mmioAliasCursor = 0x7000000000UL; // 448 GiB in PML4 slot 0 (visible in all address spaces)
    private static ulong s_shootdownAddress;

    public static PhysicalAddress KernelPml4 { get; private set; }
    public static ulong TablePageCount { get; private set; }
    public static ulong SplitPageCount { get; private set; }
    public static bool IsPcidEnabled { get; private set; }

    /// <summary>
    /// Builds the initial 2 MiB identity-mapped kernel page tables and loads CR3.
    /// </summary>
    public static bool Initialize()
    {
        ulong highest = 4UL << 30;
        EfiMemoryMap map = BootHandoff.MemoryMap;

        for (ulong i = 0; i < map.Count; i++)
        {
            EfiMemoryDescriptor* desc = map.GetDescriptor(i);
            if (desc->Type == EfiMemoryType.MemoryMappedIO ||
                desc->Type == EfiMemoryType.MemoryMappedIOPortSpace)
            {
                continue;
            }

            ulong end = desc->PhysicalStart + desc->NumberOfPages * PhysicalMemoryAllocator.PageSize;
            if (end > highest)
            {
                highest = end;
            }
        }

        ulong fbStart = FramebufferConsole.FrameBufferBase.Value & ~0x1FFFFFUL;
        ulong fbEnd = FramebufferConsole.FrameBufferBase.Value + FramebufferConsole.FrameBufferSize;
        if (fbEnd > highest)
        {
            highest = fbEnd;
        }

        ulong gibCount = (highest + (1UL << 30) - 1) >> 30;
        if (gibCount > 512)
        {
            gibCount = 512;
        }

        ulong pml4 = AllocateTablePage();
        s_pdpt = AllocateTablePage();
        if (pml4 == 0 || s_pdpt == 0)
        {
            return false;
        }

        ((ulong*)pml4)[0] = s_pdpt | PresentBit | WriteBit;

        for (ulong g = 0; g < gibCount; g++)
        {
            ulong pd = AllocateTablePage();
            if (pd == 0)
            {
                return false;
            }

            ((ulong*)s_pdpt)[g] = pd | PresentBit | WriteBit;

            for (ulong entry = 0; entry < 512; entry++)
            {
                ulong physAddr = (g << 30) | (entry << 21);
                ulong cacheAttr = 0;

                if (physAddr >= fbStart && physAddr < fbEnd)
                {
                    cacheAttr = (ulong)PageTableFlags.WriteThrough;
                }
                else if (!IsCacheableRam(map, physAddr))
                {
                    cacheAttr = (ulong)(PageTableFlags.WriteThrough | PageTableFlags.CacheDisable);
                }

                // Present | Writable | 2 MiB Page | Global
                ((ulong*)pd)[entry] = physAddr | BootPage2MbFlags | cacheAttr;
            }
        }

        KernelPml4 = new PhysicalAddress(pml4);
        Processor.WriteCr3(pml4);
        Processor.WriteCr4(Processor.ReadCr4() | 0x80UL); // Enable PGE
        return true;
    }

    /// <summary>Enables CR4.PCIDE and allocates PCID tracking tables if supported by the CPU.</summary>
    public static bool EnablePcid()
    {
        uint* cpuid = stackalloc uint[4];
        Processor.Cpuid(1, cpuid);
        if ((cpuid[2] & (1u << 17)) == 0)
        {
            return false;
        }

        s_pcidTable = KernelHeap.AllocateZeroed<AddressSpaceInfo>(MaxPcid);
        ulong* seen = KernelHeap.AllocateZeroed<ulong>(MaxPcid * 2);
        if (s_pcidTable == null || seen == null)
        {
            return false;
        }

        Processor.BootstrapProcessor->PcidSeen = seen;
        Processor.WriteCr4(Processor.ReadCr4() | (1UL << 17));
        IsPcidEnabled = true;
        return true;
    }

    /// <summary>
    /// Switches the current CPU's CR3 to <paramref name="pml4"/>, preserving TLB entries via PCID when valid.
    /// Must run with interrupts disabled inside the scheduler.
    /// </summary>
    internal static void LoadAddressSpace(PerCpu* cpu, PhysicalAddress pml4)
    {
        cpu->Cr3 = pml4.Value; // Publish before reading TLB generations so shootdowns target us
        uint pcid = GetPcid(pml4);
        if (pcid == 0)
        {
            Processor.WriteCr3(pml4.Value);
            return;
        }

        uint barrier = 0;
        Processor.Xchg(&barrier, 0);

        AddressSpaceInfo* info = s_pcidTable + pcid;
        ulong tlbGen = info->TlbGeneration;
        ulong gen = info->Generation;
        ulong* seen = cpu->PcidSeen + pcid * 2;
        bool retainTlb = seen[0] == gen && seen[1] == tlbGen;

        Processor.WriteCr3(pml4.Value | pcid | (retainTlb ? 1UL << 63 : 0UL));
        seen[0] = gen;
        seen[1] = tlbGen;
    }

    /// <summary>Creates a new user PML4 sharing kernel slot 0 and assigns a PCID when enabled.</summary>
    public static PhysicalAddress CreateAddressSpace()
    {
        using (Locks.PageTable.Enter())
        {
            ulong pml4 = AllocateTablePage();
            if (pml4 == 0)
            {
                return PhysicalAddress.Zero;
            }

            // Share the kernel identity map (slot 0) across every process.
            ((ulong*)pml4)[0] = ((ulong*)KernelPml4.Value)[0];

            if (IsPcidEnabled)
            {
                for (uint pcid = 1; pcid < MaxPcid; pcid++)
                {
                    if (s_pcidTable[pcid].InUse != 0)
                    {
                        continue;
                    }

                    s_pcidTable[pcid].InUse = 1;
                    s_pcidTable[pcid].Generation = ++s_nextPcidGeneration;
                    // Stash PCID in unused bits of slot 511 (Present = 0, ignored by hardware).
                    ((ulong*)pml4)[511] = (ulong)pcid << 1;
                    break;
                }
            }

            return new PhysicalAddress(pml4);
        }
    }

    /// <summary>
    /// Frees all user page tables (slots 1..511), all frames marked <see cref="OwnedBit"/>, and the PML4 itself.
    /// </summary>
    public static void FreeAddressSpace(PhysicalAddress pml4)
    {
        using (Locks.PageTable.Enter())
        {
            ulong* l4 = pml4.ToPointer<ulong>();
            for (ulong a = 1; a < 512; a++)
            {
                if ((l4[a] & PresentBit) == 0) continue;
                ulong* l3 = (ulong*)(l4[a] & AddressMask4Kb);

                for (ulong b = 0; b < 512; b++)
                {
                    if ((l3[b] & PresentBit) == 0) continue;
                    ulong* l2 = (ulong*)(l3[b] & AddressMask4Kb);

                    for (ulong c = 0; c < 512; c++)
                    {
                        if ((l2[c] & PresentBit) == 0) continue;
                        ulong* l1 = (ulong*)(l2[c] & AddressMask4Kb);

                        for (ulong d = 0; d < 512; d++)
                        {
                            if ((l1[d] & PresentBit) != 0 && (l1[d] & OwnedBit) != 0)
                            {
                                PhysicalMemoryAllocator.Free(new PhysicalAddress(l1[d] & AddressMask4Kb), 1);
                            }
                        }
                        FreeTablePage((ulong)l1);
                    }
                    FreeTablePage((ulong)l2);
                }
                FreeTablePage((ulong)l3);
            }

            uint pcid = GetPcid(pml4);
            if (pcid != 0)
            {
                s_pcidTable[pcid].InUse = 0;
            }

            FreeTablePage(pml4.Value);
        }
    }

    // ------------------------------------------------------------ Translation & Mapping

    /// <summary>Translates a kernel virtual address to its mapped physical address and hardware flags.</summary>
    public static bool TryTranslate(VirtualAddress virtualAddress, out PhysicalAddress physicalAddress, out ulong flags) =>
        TryTranslate(KernelPml4, virtualAddress, out physicalAddress, out flags);

    /// <summary>Translates <paramref name="virtualAddress"/> within <paramref name="pml4"/> to its physical address and PTE/PDE flags.</summary>
    public static bool TryTranslate(
        PhysicalAddress pml4,
        VirtualAddress virtualAddress,
        out PhysicalAddress physicalAddress,
        out ulong flags)
    {
        physicalAddress = PhysicalAddress.Zero;
        flags = 0;

        ulong* pde = GetPageDirectoryEntry(pml4, virtualAddress.Value, createMissing: false);
        if (pde == null)
        {
            return false;
        }

        ulong entry = *pde;
        if ((entry & PresentBit) == 0)
        {
            return false;
        }

        if ((entry & LargePageBit) != 0)
        {
            physicalAddress = new PhysicalAddress((entry & AddressMask2Mb) | (virtualAddress.Value & 0x1FFFFFUL));
            flags = entry & 0x1FUL;
            return true;
        }

        ulong pte = ((ulong*)(entry & AddressMask4Kb))[(virtualAddress.Value >> 12) & 511];
        if ((pte & PresentBit) == 0)
        {
            return false;
        }

        physicalAddress = new PhysicalAddress((pte & AddressMask4Kb) | (virtualAddress.Value & 0xFFFUL));
        flags = pte & 0x1FUL;
        return true;
    }

    /// <summary>Returns whether <paramref name="virtualAddress"/> is mapped in the kernel page tables.</summary>
    public static bool IsMapped(VirtualAddress virtualAddress) =>
        TryTranslate(KernelPml4, virtualAddress, out _, out _);

    /// <summary>Returns whether <paramref name="virtualAddress"/> is mapped in <paramref name="pml4"/>.</summary>
    public static bool IsMapped(PhysicalAddress pml4, VirtualAddress virtualAddress) =>
        TryTranslate(pml4, virtualAddress, out _, out _);

    /// <summary>Maps a 4 KiB identity-mapped kernel page.</summary>
    public static PageResult MapKernelPage(PhysicalAddress virtualIdentityAddress, PhysicalAddress physicalAddress, PageTableFlags flags) =>
        Map(KernelPml4, new VirtualAddress(virtualIdentityAddress.Value), physicalAddress, flags);

    /// <summary>Unmaps a 4 KiB page from the kernel page tables (used for guard pages).</summary>
    public static PageResult UnmapKernelPage(PhysicalAddress virtualIdentityAddress) =>
        Unmap(KernelPml4, new VirtualAddress(virtualIdentityAddress.Value));

    /// <summary>Maps a 4 KiB page in <paramref name="pml4"/> and issues a TLB shootdown if overwriting a present entry.</summary>
    public static PageResult Map(PhysicalAddress pml4, VirtualAddress virtualAddress, PhysicalAddress physicalAddress, PageTableFlags flags)
    {
        using (Locks.PageTable.Enter())
        {
            return MapLocked(pml4, virtualAddress, physicalAddress, flags);
        }
    }

    /// <summary>Unmaps a 4 KiB page from <paramref name="pml4"/> and performs a cross-CPU TLB shootdown.</summary>
    public static PageResult Unmap(PhysicalAddress pml4, VirtualAddress virtualAddress)
    {
        using (Locks.PageTable.Enter())
        {
            if (!IsMapped(pml4, virtualAddress))
                return PageResult.NotMapped;

            ulong* pointer = GetOrSplitPageTable(pml4, virtualAddress.Value);
            if (pointer == null)
                return PageResult.OutOfPages;

            pointer[(virtualAddress.Value >> 12) & 511] = 0;
            Processor.Invlpg(virtualAddress.Value);
            ShootdownTlb(pml4, virtualAddress.Value);
            return PageResult.Ok;
        }
    }

    /// <summary>Identity-maps an MMIO physical range as uncached (PCD | PWT) in the kernel page tables.</summary>
    public static PageResult MapMmio(PhysicalAddress physicalAddress, ulong size)
    {
        using (Locks.PageTable.Enter())
        {
            if (KernelPml4.IsZero)
            {
                return PageResult.NotReady;
            }

            if (size == 0 || physicalAddress.Value + size > (1UL << 47))
            {
                return PageResult.OutOfRange;
            }

            ulong cursor = physicalAddress.Value & ~0xFFFUL;
            ulong end = (physicalAddress.Value + size + 0xFFFUL) & ~0xFFFUL;

            while (cursor < end)
            {
                if ((cursor & 0x1FFFFFUL) == 0 && cursor + 0x200000UL <= end)
                {
                    ulong* pde = GetPageDirectoryEntry(KernelPml4, cursor, createMissing: true);
                    if (pde == null)
                    {
                        return PageResult.OutOfPages;
                    }

                    ulong entry = *pde;
                    if ((entry & PresentBit) == 0)
                    {
                        *pde = cursor | PresentBit | WriteBit | LargePageBit | UncachedFlags;
                        cursor += 0x200000UL;
                        continue;
                    }

                    if ((entry & LargePageBit) != 0 && (entry & UncachedFlags) == UncachedFlags)
                    {
                        cursor += 0x200000UL;
                        continue;
                    }
                }

                var page = new PhysicalAddress(cursor);
                if (!IsAlreadyUncachedIdentity(page))
                {
                    PageResult result = MapLocked(KernelPml4, new VirtualAddress(cursor), page, PageTableFlags.Mmio);
                    if (result != PageResult.Ok)
                    {
                        return result;
                    }
                }

                cursor += PhysicalMemoryAllocator.PageSize;
            }

            Processor.FlushGlobalTlb();
            return PageResult.Ok;
        }
    }

    /// <summary>
    /// Maps <c>[physicalAddress, physicalAddress + size)</c> uncached into kernel virtual space (slot 0)
    /// and returns the resulting virtual pointer address.
    /// </summary>
    public static VirtualAddress MapMmioAlias(PhysicalAddress physicalAddress, ulong size)
    {
        using (Locks.PageTable.Enter())
        {
            ulong alignedPhys = physicalAddress.Value & ~0xFFFUL;
            ulong endPhys = (physicalAddress.Value + size + 0xFFFUL) & ~0xFFFUL;
            ulong span = endPhys - alignedPhys;
            ulong baseVirt = s_mmioAliasCursor;

            for (ulong offset = 0; offset < span; offset += PhysicalMemoryAllocator.PageSize)
            {
                PageResult rc = MapLocked(
                    KernelPml4,
                    new VirtualAddress(baseVirt + offset),
                    new PhysicalAddress(alignedPhys + offset),
                    PageTableFlags.Mmio);

                if (rc != PageResult.Ok)
                {
                    return VirtualAddress.Zero;
                }
            }

            s_mmioAliasCursor = baseVirt + span;
            return new VirtualAddress(baseVirt + (physicalAddress.Value & 0xFFFUL));
        }
    }

    /// <summary>Maps a 4 KiB user-space page in <paramref name="pml4"/> with the specified <paramref name="flags"/>.</summary>
    private static ulong* GetUserPte(PhysicalAddress pml4, ulong addr)
    {
        if (pml4.IsZero || addr < (1UL << 39) || addr >= (1UL << 47)) return null;

        ulong* pde = GetPageDirectoryEntry(pml4, addr, createMissing: false);
        if (pde == null) return null;

        ulong entry = *pde;
        if ((entry & PresentBit) == 0 || (entry & LargePageBit) != 0) return null;
        return (ulong*)(entry & AddressMask4Kb) + ((addr >> 12) & 511);
    }

    /// <summary>True if the user page is present and its frame is owned by the process (anonymous memory, ring, image).</summary>
    public static bool IsUserOwned(PhysicalAddress pml4, VirtualAddress virtualAddress)
    {
        using (Locks.PageTable.Enter())
        {
            const ulong want = PresentBit | UserBit | OwnedBit;
            ulong* pte = GetUserPte(pml4, virtualAddress.Value);
            return pte != null && (*pte & want) == want;
        }
    }

    /// <summary>
    /// Unmaps one owned user page, shoots down remote TLBs, and hands the frame back to the caller to free.
    /// Never touches pages that are not owned (shared memory objects, BARs).
    /// </summary>
    public static PageResult UnmapUserOwned(PhysicalAddress pml4, VirtualAddress virtualAddress, out PhysicalAddress frame)
    {
        frame = PhysicalAddress.Zero;
        using (Locks.PageTable.Enter())
        {
            ulong* pte = GetUserPte(pml4, virtualAddress.Value);
            if (pte == null || (*pte & PresentBit) == 0) return PageResult.NotMapped;
            if ((*pte & OwnedBit) == 0) return PageResult.NotOwned;

            frame = new PhysicalAddress(*pte & AddressMask4Kb);
            *pte = 0;
            Processor.Invlpg(virtualAddress.Value);
            ShootdownTlb(pml4, virtualAddress.Value);
            return PageResult.Ok;
        }
    }

    public static PageResult MapUser(
        PhysicalAddress pml4,
        VirtualAddress virtualAddress,
        PhysicalAddress physicalAddress,
        UserMappingFlags flags)
    {
        using (Locks.PageTable.Enter())
        {
            if (pml4.IsZero)
            {
                return PageResult.NotReady;
            }

            if (!virtualAddress.IsPageAligned || !physicalAddress.IsPageAligned)
            {
                return PageResult.Misaligned;
            }

            if (virtualAddress.Value < (1UL << 39) || virtualAddress.Value >= (1UL << 47))
            {
                return PageResult.OutOfRange;
            }

            ulong* l3 = GetOrCreateUserTable(pml4.ToPointer<ulong>(), (virtualAddress.Value >> 39) & 511);
            if (l3 == null) return PageResult.OutOfPages;

            ulong* l2 = GetOrCreateUserTable(l3, (virtualAddress.Value >> 30) & 511);
            if (l2 == null) return PageResult.OutOfPages;

            ulong* l1 = GetOrCreateUserTable(l2, (virtualAddress.Value >> 21) & 511);
            if (l1 == null) return PageResult.OutOfPages;

            ulong pte = physicalAddress.Value | PresentBit | UserBit;
            if ((flags & UserMappingFlags.Write) != 0) pte |= WriteBit;
            if ((flags & UserMappingFlags.Owned) != 0) pte |= OwnedBit;
            if ((flags & UserMappingFlags.Executable) == 0) pte |= NoExecuteBit;
            if ((flags & UserMappingFlags.Uncached) != 0) pte |= UncachedFlags;

            ulong index = (virtualAddress.Value >> 12) & 511;
            ulong previous = l1[index];
            l1[index] = pte;

            Processor.Invlpg(virtualAddress.Value);
            if ((previous & PresentBit) != 0)
            {
                ShootdownTlb(pml4, virtualAddress.Value);
            }

            return PageResult.Ok;
        }
    }

    /// <summary>
    /// Interrupt-context handler for TLB shootdown IPIs.
    /// </summary>
    internal static void ServiceShootdownIpi()
    {
        ulong addr = s_shootdownAddress;
        if (addr == 0xFFFFFFFFFFFFFFFFUL)
        {
            Processor.FlushGlobalTlb();
        }
        else
        {
            Processor.Invlpg(addr);
        }

        Processor.Xchg(&Processor.Current->TlbShootdownAcknowledged, 1);
    }

    /// <summary>Counts 2 MiB large pages, 4 KiB page tables, and 4 KiB pages in the kernel page tables.</summary>
    public static void GetStatistics(out ulong largePages, out ulong pageTables, out ulong smallPages)
    {
        largePages = 0;
        pageTables = 0;
        smallPages = 0;

        if (KernelPml4.IsZero)
        {
            return;
        }

        ulong* l4 = KernelPml4.ToPointer<ulong>();
        for (ulong a = 0; a < 512; a++)
        {
            if ((l4[a] & PresentBit) == 0) continue;
            ulong* l3 = (ulong*)(l4[a] & AddressMask4Kb);

            for (ulong b = 0; b < 512; b++)
            {
                if ((l3[b] & PresentBit) == 0 || (l3[b] & LargePageBit) != 0) continue;
                ulong* l2 = (ulong*)(l3[b] & AddressMask4Kb);

                for (ulong c = 0; c < 512; c++)
                {
                    ulong entry = l2[c];
                    if ((entry & PresentBit) == 0) continue;
                    if ((entry & LargePageBit) != 0)
                    {
                        largePages++;
                        continue;
                    }

                    pageTables++;
                    ulong* l1 = (ulong*)(entry & AddressMask4Kb);
                    for (ulong d = 0; d < 512; d++)
                    {
                        if ((l1[d] & PresentBit) != 0)
                        {
                            smallPages++;
                        }
                    }
                }
            }
        }
    }

    // ------------------------------------------------------------ Private Helpers

    private static PageResult MapLocked(PhysicalAddress pml4, VirtualAddress virtualAddress, PhysicalAddress physicalAddress, PageTableFlags flags)
    {
        if (pml4.IsZero) return PageResult.NotReady;
        if (!virtualAddress.IsPageAligned || !physicalAddress.IsPageAligned) return PageResult.Misaligned;
        if (virtualAddress.Value >= (1UL << 47) || physicalAddress.Value >= (1UL << 52)) return PageResult.OutOfRange;

        ulong* pt = GetOrSplitPageTable(pml4, virtualAddress.Value);
        if (pt == null) return PageResult.OutOfPages;

        ulong index = (virtualAddress.Value >> 12) & 511;
        ulong previous = pt[index];
        pt[index] = physicalAddress.Value | ((ulong)flags & PteFlagMask) | PresentBit;

        Processor.Invlpg(virtualAddress.Value);
        if ((previous & PresentBit) != 0)
        {
            ShootdownTlb(pml4, virtualAddress.Value);
        }

        return PageResult.Ok;
    }

    private static void ShootdownTlb(PhysicalAddress pml4, ulong virtualAddress)
    {
        bool isKernelSpace = pml4 == KernelPml4;
        if (!isKernelSpace && IsPcidEnabled)
        {
            uint pcid = GetPcid(pml4);
            if (pcid != 0)
            {
                Processor.Xadd(&s_pcidTable[pcid].TlbGeneration, 1UL);
            }
        }

        uint cpuCount = Processor.Count;
        if (cpuCount < 2)
        {
            return;
        }

        ulong flags = Processor.SaveFlags();
        Processor.Cli();

        uint barrier = 0;
        Processor.Xchg(&barrier, 0);

        uint selfId = Processor.Current->Id;
        s_shootdownAddress = virtualAddress;

        uint sentMask = 0;
        for (uint i = 0; i < cpuCount; i++)
        {
            if (i == selfId) continue;
            PerCpu* target = Processor.Table[i];
            if (!isKernelSpace && target->Cr3 != pml4.Value) continue;

            Processor.Xchg(&target->TlbShootdownAcknowledged, 0);
            sentMask |= 1u << (int)i;
            LocalApic.SendIpi(target->ApicId, (byte)Processor.TlbShootdownVector);
        }

        TscDeadline timeout = TscDeadline.AfterMilliseconds(1000);
        for (uint i = 0; i < cpuCount; i++)
        {
            if ((sentMask & (1u << (int)i)) == 0) continue;

            while (Processor.Table[i]->TlbShootdownAcknowledged == 0)
            {
                if (timeout.IsExpired)
                {
                    KernelConsole.Write("  [tlb] cpu ");
                    KernelConsole.WriteDecimal(i);
                    KernelConsole.Write(" did not acknowledge\n");
                    break;
                }
                Processor.Pause();
            }
        }

        Processor.RestoreFlags(flags);
    }

    private static uint GetPcid(PhysicalAddress pml4) =>
        IsPcidEnabled ? (uint)((pml4.ToPointer<ulong>()[511] >> 1) & 0x3FUL) : 0;

    private static ulong AllocateTablePage()
    {
        PhysicalAddress page = PhysicalMemoryAllocator.AllocatePage();
        if (!page.IsZero)
        {
            PhysicalMemoryAllocator.ZeroPages(page, 1);
            TablePageCount++;
        }
        return page.Value;
    }

    private static void FreeTablePage(ulong address)
    {
        PhysicalMemoryAllocator.Free(new PhysicalAddress(address), 1);
        TablePageCount--;
    }

    private static ulong* GetNextTable(ulong* table, ulong index, bool createMissing)
    {
        ulong entry = table[index];
        if ((entry & PresentBit) == 0)
        {
            if (!createMissing) return null;
            ulong child = AllocateTablePage();
            if (child == 0) return null;
            table[index] = child | PresentBit | WriteBit;
            return (ulong*)child;
        }
        return (ulong*)(entry & AddressMask4Kb);
    }

    private static ulong* GetOrCreateUserTable(ulong* table, ulong index)
    {
        ulong entry = table[index];
        if ((entry & PresentBit) == 0)
        {
            ulong child = AllocateTablePage();
            if (child == 0) return null;
            table[index] = child | PresentBit | WriteBit | UserBit;
            return (ulong*)child;
        }

        if ((entry & UserBit) == 0)
        {
            table[index] = entry | WriteBit | UserBit;
        }

        return (ulong*)(entry & AddressMask4Kb);
    }

    private static ulong* GetPageDirectoryEntry(PhysicalAddress pml4, ulong addr, bool createMissing)
    {
        if (pml4.IsZero || addr >= (1UL << 47)) return null;

        ulong* pdpt = GetNextTable(pml4.ToPointer<ulong>(), (addr >> 39) & 511, createMissing);
        if (pdpt == null) return null;

        ulong pdptIndex = (addr >> 30) & 511;
        if ((pdpt[pdptIndex] & LargePage1GbMask) == LargePage1GbMask) return null;

        ulong* pd = GetNextTable(pdpt, pdptIndex, createMissing);
        return pd == null ? null : pd + ((addr >> 21) & 511);
    }

    private static ulong* GetOrSplitPageTable(PhysicalAddress pml4, ulong addr)
    {
        ulong* pde = GetPageDirectoryEntry(pml4, addr, createMissing: true);
        if (pde == null) return null;

        ulong entry = *pde;
        if ((entry & PresentBit) == 0)
        {
            ulong pt = AllocateTablePage();
            if (pt == 0) return null;
            *pde = pt | PresentBit | WriteBit;
            return (ulong*)pt;
        }

        if ((entry & LargePageBit) == 0)
        {
            return (ulong*)(entry & AddressMask4Kb);
        }

        ulong splitPt = AllocateTablePage();
        if (splitPt == 0) return null;

        ulong basePhys = entry & AddressMask2Mb;
        ulong attributes = entry & PageAttributeMask; // Preserve PWT / PCD / Global
        ulong* entries = (ulong*)splitPt;
        for (ulong i = 0; i < 512; i++)
        {
            entries[i] = (basePhys + i * PhysicalMemoryAllocator.PageSize) | PresentBit | WriteBit | attributes;
        }

        *pde = splitPt | PresentBit | WriteBit;
        SplitPageCount++;
        return entries;
    }

    private static bool IsAlreadyUncachedIdentity(PhysicalAddress addr) =>
        TryTranslate(KernelPml4, new VirtualAddress(addr.Value), out PhysicalAddress phys, out ulong flags) &&
        phys.AlignDown(PhysicalMemoryAllocator.PageSize) == addr &&
        (flags & UncachedFlags) == UncachedFlags;

    private static bool IsCacheableRam(EfiMemoryMap map, ulong addr)
    {
        for (ulong i = 0; i < map.Count; i++)
        {
            EfiMemoryDescriptor* desc = map.GetDescriptor(i);
            uint type = desc->Type;
            bool cacheable = (type >= 1 && type <= 7) || type == 9 || type == 10 || type == 14;
            if (!cacheable) continue;

            if (addr >= desc->PhysicalStart &&
                addr < desc->PhysicalStart + desc->NumberOfPages * PhysicalMemoryAllocator.PageSize)
            {
                return true;
            }
        }
        return false;
    }
}
