// Paging.cs - replaces the firmware's page tables with our own identity map.
// 2 MiB pages, covers max(4 GiB, highest RAM, framebuffer end), capped at 512 GiB.
// RAM = write-back, framebuffer = write-through, everything else (MMIO, holes) = uncached.

static unsafe class Paging
{
    public static ulong Pml4;
    static ulong pdpt;

    const ulong AddrMask = 0x000FFFFFFFFFF000UL; // mask for the address bits in a page table entry

    static bool IsRam(ulong addr)
    {
        for (ulong i = 0; i < Boot.MapCount; i++)
        {
            EfiMemoryDescriptor* d = (EfiMemoryDescriptor*)((byte*)Boot.Map + i * Boot.MapDescSize);
            uint t = d->Type;
            bool cacheable = (t >= 1 && t <= 7) || t == 9 || t == 10 || t == 14;
            if (!cacheable) continue;
            ulong s = d->PhysicalStart;
            if (addr >= s && addr < s + d->NumberOfPages * Pmm.PageSize) return true;
        }
        return false;
    }

    static ulong NewTable()
    {
        ulong p = Pmm.AllocPage();
        if (p != 0) Pmm.Zero(p, 1);
        return p;
    }

    public static bool Init()
    {
        ulong top = 4UL << 30;
        for (ulong i = 0; i < Boot.MapCount; i++)
        {
            EfiMemoryDescriptor* d = (EfiMemoryDescriptor*)((byte*)Boot.Map + i * Boot.MapDescSize);
            if (d->Type == EfiMemoryType.MemoryMappedIO || d->Type == EfiMemoryType.MemoryMappedIOPortSpace) continue;
            ulong end = d->PhysicalStart + d->NumberOfPages * Pmm.PageSize;
            if (end > top) top = end;
        }
        ulong fbStart = Gfx.FbBase & ~0x1FFFFFUL;
        ulong fbEnd = Gfx.FbBase + Gfx.FbSize;
        if (fbEnd > top) top = fbEnd;

        ulong gib = (top + (1UL << 30) - 1) >> 30;
        if (gib > 512) gib = 512;

        Pml4 = NewTable();
        pdpt = NewTable();
        if (Pml4 == 0 || pdpt == 0) return false;
        ((ulong*)Pml4)[0] = pdpt | 3;                       // present | writable

        for (ulong g = 0; g < gib; g++)
        {
            ulong pd = NewTable();
            if (pd == 0) return false;
            ((ulong*)pdpt)[g] = pd | 3;

            for (ulong e = 0; e < 512; e++)
            {
                ulong addr = (g << 30) | (e << 21);
                ulong attr = 0;
                if (addr >= fbStart && addr < fbEnd) attr = 0x08;       // PWT
                else if (!IsRam(addr)) attr = 0x18;                     // PCD | PWT
                ((ulong*)pd)[e] = addr | 0x83 | attr;                   // present | writable | 2 MiB page
            }
        }

        Cpu.WriteCr3(Pml4);
        return true;
    }

    // Identity-maps [phys, phys+size) as uncached 2 MiB pages. Only valid after Init().
    // 0 = ok, 1 = not ready, 2 = out of range, 3 = out of pages
    public static int MapMmio(ulong phys, ulong size)
    {
        if (Pml4 == 0) return 1;
        if (phys + size > (1UL << 47)) return 2;          // stay in the canonical lower half

        const ulong Mask = 0x000FFFFFFFFFF000UL;
        ulong* pml = (ulong*)Pml4;

        ulong first = phys & ~0x1FFFFFUL;
        ulong end = (phys + size + 0x1FFFFF) & ~0x1FFFFFUL;

        for (ulong a = first; a < end; a += 0x200000)
        {
            ulong i4 = (a >> 39) & 511;
            if (pml[i4] == 0)
            {
                ulong t = NewTable();
                if (t == 0) return 3;
                pml[i4] = t | 3;
            }
            ulong* pdp = (ulong*)(pml[i4] & Mask);

            ulong i3 = (a >> 30) & 511;
            if (pdp[i3] == 0)
            {
                ulong t = NewTable();
                if (t == 0) return 3;
                pdp[i3] = t | 3;
            }
            ulong* pdt = (ulong*)(pdp[i3] & Mask);

            pdt[(a >> 21) & 511] = a | 0x83 | 0x18;       // present | writable | 2 MiB | PCD | PWT
        }
        Cpu.WriteCr3(Pml4);                               // flush the TLB
        return 0;
    }

    // Returns the page directory entry for addr, or null if not mapped / not ready. Does not split 2 MiB pages.
    static ulong* PdEntry(ulong addr) 
    {
        if (Pml4 == 0) return null;
        ulong e4 = ((ulong*)Pml4)[(addr >> 39) & 511];
        if ((e4 & 1) == 0) return null;
        ulong* pdp = (ulong*)(e4 & AddrMask);
        ulong e3 = pdp[(addr >> 30) & 511];
        if ((e3 & 1) == 0 || (e3 & 0x80) != 0) return null;     // we never use 1 GiB pages
        return (ulong*)(e3 & AddrMask) + ((addr >> 21) & 511);
    }

    // Page table covering addr; splits the 2 MiB page first if needed (same attributes).
    static ulong* PtFor(ulong addr)
    {
        ulong* pde = PdEntry(addr);
        if (pde == null || (*pde & 1) == 0) return null;
        if ((*pde & 0x80) == 0) return (ulong*)(*pde & AddrMask);

        ulong pt = NewTable();
        if (pt == 0) return null;
        ulong b = *pde & 0x000FFFFFFFE00000UL;
        ulong attr = *pde & 0x18;                                // keep PWT/PCD
        for (ulong i = 0; i < 512; i++)
            ((ulong*)pt)[i] = (b + i * 4096) | 3 | attr;
        *pde = pt | 3;                                           // table is complete before it is linked
        return (ulong*)pt;
    }

    // 0 = ok, 1 = not mapped / not ready, 2 = out of pages
    public static int Unmap4K(ulong addr)
    {
        ulong* pde = PdEntry(addr);
        if (pde == null || (*pde & 1) == 0) return 1;
        ulong* pt = PtFor(addr);
        if (pt == null) return 2;
        pt[(addr >> 12) & 511] = 0;
        Cpu.WriteCr3(Pml4);                                      // flush TLB
        return 0;
    }

    // Maps one 4 KiB page of RAM back (write-back, identity). RAM only, not MMIO.
    public static int Map4K(ulong addr)
    {
        ulong* pt = PtFor(addr);
        if (pt == null) return 1;
        pt[(addr >> 12) & 511] = (addr & AddrMask) | 3;
        Cpu.WriteCr3(Pml4);
        return 0;
    }
}