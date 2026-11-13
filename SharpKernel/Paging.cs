// Paging.cs - replaces the firmware's page tables with our own identity map.
// 2 MiB pages, covers max(4 GiB, highest RAM, framebuffer end), capped at 512 GiB.
// RAM = write-back, framebuffer = write-through, everything else (MMIO, holes) = uncached.

static unsafe class Paging
{
    public static ulong Pml4;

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
        ulong pdpt = NewTable();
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
}