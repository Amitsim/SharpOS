// Paging.cs - identity map, plus 4 KiB map / unmap / translate.
//
// Boot map: 2 MiB pages, covers max(4 GiB, highest RAM, framebuffer end), capped at 512 GiB.
// RAM = write-back, framebuffer = write-through, everything else (MMIO, holes) = uncached.
//
// A 2 MiB page is split into 512 x 4 KiB pages (same attributes) the first time one of its
// 4 KiB pages needs to change. Nothing is ever merged back; that is fine for now.
//
// Not multi-CPU safe, and Map/Unmap allocate (Pmm), so never call them from an IRQ handler.

enum PageResult { Ok, NotReady, OutOfRange, OutOfPages, Misaligned }

enum PageFlags : ulong
{
    None = 0,
    Write = 0x02,
    Pwt = 0x08,
    Pcd = 0x10,
    Ram = Write,                    // write-back
    Mmio = Write | Pwt | Pcd,       // uncached
}

enum UserMap : uint
{
    None = 0,
    Write = 1,
    Owned = 2,
    Exec = 4,
    Uncached = 8,
}

static unsafe class Paging
{
    public static ulong Pml4;
    public static ulong Tables;      // page-table pages allocated so far
    public static ulong Splits;      // 2 MiB pages split into 4 KiB pages
    static ulong pdpt;
    public static bool PcidOn;
    struct AsInfo { public ulong TlbGen, Gen; public uint InUse, Pad; }
    const uint MaxPcid = 64;
    static AsInfo* asTab;
    static ulong asGen;
    static uint PcidOf(ulong pml4) => PcidOn ? (uint)((((ulong*)pml4)[511] >> 1) & 0x3F) : 0;

    const ulong Mask = 0x000FFFFFFFFFF000UL;      // physical address bits of a 4 KiB entry
    const ulong Mask2M = 0x000FFFFFFFE00000UL;    // physical address bits of a 2 MiB entry
    const ulong Large = 0x80;                     // PS bit in a PDE

    // Flags for Map(). Present is always added.
    public const ulong Write = 0x02;
    public const ulong Pwt = 0x08;
    public const ulong Pcd = 0x10;
    public const ulong Ram = Write;               // write-back
    public const ulong Mmio = Write | Pwt | Pcd;  // uncached

    // ------------------------------------------------------------ boot map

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
        if (p != 0) { Pmm.Zero(p, 1); Tables++; }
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
                ((ulong*)pd)[e] = addr | 0x183 | attr;                  // present | writable | 2 MiB page | global
            }
        }

        Cpu.WriteCr3(Pml4);
        Cpu.WriteCr4(Cpu.Cr4() | 0x80);                               // PGE
        return true;
    }

    // ------------------------------------------------------------ table walking

    // Entry `index` of `table` as a pointer to the next-level table. Builds it if asked.
    static ulong* Next(ulong* table, ulong index, bool create)
    {
        ulong e = table[index];
        if ((e & 1) == 0)
        {
            if (!create) return null;
            ulong t = NewTable();
            if (t == 0) return null;
            table[index] = t | 3;
            return (ulong*)t;
        }
        return (ulong*)(e & Mask);
    }

    // Pointer to the page-directory entry (2 MiB granularity) covering addr, or null.
    static ulong* Pde(ulong pml4, ulong addr, bool create)
    {
        if (pml4 == 0 || addr >= (1UL << 47)) return null;

        ulong* pdp = Next((ulong*)pml4, (addr >> 39) & 511, create);
        if (pdp == null) return null;

        ulong i3 = (addr >> 30) & 511;
        if ((pdp[i3] & 0x81) == 0x81) return null;          // 1 GiB page: we never create these
        ulong* pd = Next(pdp, i3, create);
        if (pd == null) return null;

        return pd + ((addr >> 21) & 511);
    }

    // The 4 KiB page table covering addr. Builds missing levels and splits a 2 MiB page
    // (same attributes) as needed, so only call it when you are about to change an entry.
    static ulong* Pt(ulong pml4, ulong addr)
    {
        ulong* pde = Pde(pml4, addr, true);
        if (pde == null) return null;

        ulong e = *pde;
        if ((e & 1) == 0)
        {
            ulong t = NewTable();
            if (t == 0) return null;
            *pde = t | 3;
            return (ulong*)t;
        }
        if ((e & Large) == 0) return (ulong*)(e & Mask);

        // split: build the complete table first, link it last
        ulong pt = NewTable();
        if (pt == 0) return null;
        ulong b = e & Mask2M;
        ulong attr = e & 0x118;                                       // keep PWT / PCD / G
        ulong* p = (ulong*)pt;
        for (ulong i = 0; i < 512; i++) p[i] = (b + i * 4096) | 3 | attr;
        *pde = pt | 3;
        Splits++;
        return p;
    }

    static ulong mmioNext = 0x7000000000UL;     // 448 GiB: inside slot 0, above the boot identity map

    // Maps [phys, phys+size) uncached at a kernel address in slot 0 (visible in every address space).
    // Returns the virtual address corresponding to phys, or 0 on failure.
    public static ulong MapMmioAlias(ulong phys, ulong size)
    {
        Mutex* m = Locks.PagingMutex();
        Mutex.Acquire(m);
        ulong a = phys & ~0xFFFUL;
        ulong end = (phys + size + 0xFFF) & ~0xFFFUL;
        ulong v = mmioNext;
        ulong res = v + (phys & 0xFFF);
        for (ulong o = 0; o < end - a; o += 4096)
            if (MapLocked(Pml4, v + o, a + o, PageFlags.Mmio) != PageResult.Ok) { Mutex.Release(m); return 0; }
        mmioNext = v + (end - a);
        Mutex.Release(m);
        return res;
    }

    static ulong shootAddr;                          // ulong.MaxValue = flush everything

    // Interrupt context (vector 50): invalidate, then acknowledge.
    public static void ShootService()
    {
        ulong a = shootAddr;
        if (a == ~0UL) Cpu.FlushAll(); else Cpu.Invlpg(a);
        Cpu.Xchg(&Cpu.This()->TlbAck, 1);
    }

    // PagingMutex held (so only one shootdown is ever in flight). The caller already invalidated locally.
    // Kernel space (pml4 == Pml4): every CPU. A user space: only CPUs that have it loaded.
    static void Shoot(ulong pml4, ulong addr)
    {
        bool all = pml4 == Pml4;
        if (!all && PcidOn)
        {
            uint pcid = PcidOf(pml4);
            if (pcid != 0) Cpu.Xadd(&asTab[pcid].TlbGen, 1UL);        // CPUs that already switched away compare this at switch-in
        }
        uint n = Cpu.Count;
        if (n < 2) return;

        ulong fl = Cpu.SaveFlags();
        Cpu.Cli();                                   // our CPU id must not change under us
        uint bar = 0;
        Cpu.Xchg(&bar, 0);                           // full barrier: the PTE store is visible before we read their Cr3
        uint me = Cpu.This()->Id;
        shootAddr = addr;

        uint sent = 0;
        for (uint i = 0; i < n; i++)
        {
            if (i == me) continue;
            PerCpu* o = Cpu.Table[i];
            if (!all && o->Cr3 != pml4) continue;
            Cpu.Xchg(&o->TlbAck, 0);
            sent |= 1u << (int)i;
            Apic.SendIpi(o->ApicId, (byte)Cpu.VecTlb);
        }

        ulong s = Cpu.Rdtsc(), lim = (Apic.TscKhz != 0 ? Apic.TscKhz : 2000000UL) * 1000;
        for (uint i = 0; i < n; i++)
        {
            if ((sent & (1u << (int)i)) == 0) continue;
            while (Cpu.Table[i]->TlbAck == 0)
            {
                if (Cpu.Rdtsc() - s > lim) { Efi.Print("  [tlb] cpu "); Efi.PrintDec(i); Efi.Print(" did not acknowledge\n"); break; }
                Cpu.Pause();
            }
        }
        Cpu.RestoreFlags(fl);
    }

    // ------------------------------------------------------------ public API

    // Looks addr up. phys gets the physical address (with the page offset), flags the
    // Write / Pwt / Pcd bits. False if not mapped.
    public static bool Translate(ulong virt, ulong* phys, ulong* flags) => Translate(Pml4, virt, phys, flags);
    public static bool IsMapped(ulong virt) => IsMapped(Pml4, virt);
    public static PageResult Map(ulong virt, ulong phys, PageFlags flags) => Map(Pml4, virt, phys, flags);
    public static PageResult Unmap(ulong virt) => Unmap(Pml4, virt);

    public static bool Translate(ulong pml4, ulong virt, ulong* phys, ulong* flags)
    {
        ulong* pde = Pde(pml4, virt, false);
        if (pde == null) return false;
        ulong e = *pde;
        if ((e & 1) == 0) return false;

        if ((e & Large) != 0)
        {
            *phys = (e & Mask2M) | (virt & 0x1FFFFF);
            *flags = e & 0x1F;
            return true;
        }

        ulong t = ((ulong*)(e & Mask))[(virt >> 12) & 511];
        if ((t & 1) == 0) return false;
        *phys = (t & Mask) | (virt & 0xFFF);
        *flags = t & 0x1F;
        return true;
    }

    public static bool IsMapped(ulong pml4, ulong virt)
    {
        ulong p = 0, f = 0;
        return Translate(pml4, virt, &p, &f);
    }

    public static PageResult Map(ulong pml4, ulong virt, ulong phys, PageFlags flags)
    {
        Mutex* m = Locks.PagingMutex();
        Mutex.Acquire(m);
        PageResult r = MapLocked(pml4, virt, phys, flags);
        Mutex.Release(m);
        return r;
    }

    public static PageResult Unmap(ulong pml4, ulong virt)
    {
        Mutex* m = Locks.PagingMutex();
        Mutex.Acquire(m);
        PageResult r = UnmapLocked(pml4, virt);
        Mutex.Release(m);
        return r;
    }

    public static PageResult MapMmio(ulong phys, ulong size)
    {
        Mutex* m = Locks.PagingMutex();
        Mutex.Acquire(m);
        PageResult r = MapMmioLocked(phys, size);
        Mutex.Release(m);
        return r;
    }

    // Maps one 4 KiB page. phys must be page-aligned. Returns false if out of pages or not ready.
    private static PageResult MapLocked(ulong pml4, ulong virt, ulong phys, PageFlags flags)
    {
        if (pml4 == 0) return PageResult.NotReady;
        if (((virt | phys) & 0xFFF) != 0) return PageResult.Misaligned;
        if (virt >= (1UL << 47) || phys >= (1UL << 52)) return PageResult.OutOfRange;

        ulong* pt = Pt(pml4, virt);
        if (pt == null) return PageResult.OutOfPages;
        ulong old = pt[(virt >> 12) & 511];
        pt[(virt >> 12) & 511] = phys | ((ulong)flags & 0x1A) | 1;
        Cpu.Invlpg(virt);
        if ((old & 1) != 0) Shoot(pml4, virt);
        return PageResult.Ok;
    }

    // Unmaps one 4 KiB page. The frame is NOT freed. NotReady also covers "was not mapped".
    private static PageResult UnmapLocked(ulong pml4, ulong virt)
    {
        if (!IsMapped(pml4, virt)) return PageResult.NotReady;
        ulong* pt = Pt(pml4, virt);
        if (pt == null) return PageResult.OutOfPages;
        pt[(virt >> 12) & 511] = 0;
        Cpu.Invlpg(virt);
        Shoot(pml4, virt);
        return PageResult.Ok;
    }

    // Maps MMIO range (kernel-only).
    private static PageResult MapMmioLocked(ulong phys, ulong size)
    {
        if (Pml4 == 0) return PageResult.NotReady;
        if (size == 0 || phys + size > (1UL << 47)) return PageResult.OutOfRange;

        ulong a = phys & ~0xFFFUL;
        ulong end = (phys + size + 0xFFF) & ~0xFFFUL;

        while (a < end)
        {
            if ((a & 0x1FFFFF) == 0 && a + 0x200000 <= end)
            {
                ulong* pde = Pde(Pml4, a, true);
                if (pde == null) return PageResult.OutOfPages;
                ulong e = *pde;
                if ((e & 1) == 0) { *pde = a | 0x83 | 0x18; a += 0x200000; continue; }
                if ((e & Large) != 0 && (e & 0x18) == 0x18) { a += 0x200000; continue; }
            }

            if (!AlreadyMmio(a))
            {
                PageResult rc = MapLocked(Pml4, a, a, PageFlags.Mmio);
                if (rc != PageResult.Ok) return rc;
            }
            a += 4096;
        }
        Cpu.FlushAll();
        return PageResult.Ok;
    }

    static bool AlreadyMmio(ulong a)
    {
        ulong p = 0, f = 0;
        return Translate(a, &p, &f) && (p & ~0xFFFUL) == a && (f & 0x18) == 0x18;
    }

    public const ulong Owned = 1UL << 9;      // software bit (AVL): the process owns this frame
    public const ulong Nx = 1UL << 63;

    public static PageResult MapUser(ulong virt, ulong phys, bool write)
    {
        UserMap flags = UserMap.Exec;
        if (write)
            flags |= UserMap.Write;

        return MapUser(Pml4, virt, phys, flags);
    }

    public static PageResult MapUser(ulong pml4, ulong virt, ulong phys, bool write, bool owned)
    {
        UserMap flags = UserMap.Exec;
        if (write)
            flags |= UserMap.Write;
        if (owned)
            flags |= UserMap.Owned;

        return MapUser(pml4, virt, phys, flags);
    }

    public static PageResult MapUser(ulong pml4, ulong virt, ulong phys, UserMap flags)
    {
        Mutex* m = Locks.PagingMutex();
        Mutex.Acquire(m);
        PageResult r = MapUserLocked(pml4, virt, phys, flags);
        Mutex.Release(m);
        return r;
    }

    // U/S must be set at EVERY level. Slot 0 is the supervisor-only identity map, so user
    // addresses must live in PML4 slot 1 or higher.
    static PageResult MapUserLocked(ulong pml4, ulong virt, ulong phys, UserMap flags)
    {
        if (pml4 == 0)
            return PageResult.NotReady;

        if (((virt | phys) & 0xFFF) != 0)
            return PageResult.Misaligned;

        if (virt < (1UL << 39) || virt >= (1UL << 47))
            return PageResult.OutOfRange;

        ulong* l3 = NextUser((ulong*)pml4, (virt >> 39) & 511);
        if (l3 == null)
            return PageResult.OutOfPages;

        ulong* l2 = NextUser(l3, (virt >> 30) & 511);
        if (l2 == null)
            return PageResult.OutOfPages;

        ulong* l1 = NextUser(l2, (virt >> 21) & 511);
        if (l1 == null)
            return PageResult.OutOfPages;

        ulong pte = phys | 0x5;
        if ((flags & UserMap.Write) != 0)
            pte |= 0x2UL;
        if ((flags & UserMap.Owned) != 0)
            pte |= Owned;
        if ((flags & UserMap.Exec) == 0)
            pte |= Nx;
        if ((flags & UserMap.Uncached) != 0)
            pte |= 0x18;          // PWT | PCD

        ulong old = l1[(virt >> 12) & 511];
        l1[(virt >> 12) & 511] = pte;
        Cpu.Invlpg(virt);
        if ((old & 1) != 0)
            Shoot(pml4, virt);

        return PageResult.Ok;
    }

    public static bool EnablePcid()                               // BSP, thread context, before Smp.Start
    {
        uint* r = stackalloc uint[4];
        Cpu.Cpuid(1, r);
        if ((r[2] & (1u << 17)) == 0) return false;
        asTab = (AsInfo*)Heap.AllocZero((ulong)sizeof(AsInfo) * MaxPcid);
        ulong* seen = (ulong*)Heap.AllocZero(MaxPcid * 16);
        if (asTab == null || seen == null) return false;
        Cpu.Bsp->PcidSeen = seen;
        Cpu.WriteCr4(Cpu.Cr4() | (1UL << 17));                    // CR3[11:0] is 0 here
        PcidOn = true;
        return true;
    }

    public static void Load(PerCpu* pc, ulong pml4)               // Schedule(), IF off
    {
        pc->Cr3 = pml4;                                           // publish first: shootdowns for this space now come to us
        uint pcid = PcidOf(pml4);
        if (pcid == 0) { Cpu.WriteCr3(pml4); return; }            // flushes PCID 0 (kernel mappings are global, they stay)
        uint bar = 0; Cpu.Xchg(&bar, 0);                          // publish visible before we read the generation
        AsInfo* ai = asTab + pcid;
        ulong tg = ai->TlbGen, g = ai->Gen;
        ulong* seen = pc->PcidSeen + pcid * 2;
        bool keep = seen[0] == g && seen[1] == tg;
        Cpu.WriteCr3(pml4 | pcid | (keep ? 1UL << 63 : 0UL));
        seen[0] = g; seen[1] = tg;
    }

    // New address space: empty user half, kernel half shared by copying PML4 entry 0.
    public static ulong NewAddressSpace()
    {
        Mutex* m = Locks.PagingMutex();
        Mutex.Acquire(m);
        ulong p = NewTable();
        if (p != 0)
        {
            ((ulong*)p)[0] = ((ulong*)Pml4)[0];
            if (PcidOn)
                for (uint i = 1; i < MaxPcid; i++)
                    if (asTab[i].InUse == 0)
                    {
                        asTab[i].InUse = 1; asTab[i].Gen = ++asGen;
                        ((ulong*)p)[511] = (ulong)i << 1;                 // P = 0, hardware ignores it; FreeAddressSpace skips it too
                        break;
                    }
        }
        Mutex.Release(m);
        return p;
    }

    static void FreeTable(ulong p) { Pmm.Free(p, 1); Tables--; }

    // Frees all user tables (slots 1..511), every leaf frame marked Owned, then the PML4 itself.
    // Slot 0 is shared with the kernel and is never touched. Thread context only,
    // and the space must not be the live CR3.
    public static void FreeAddressSpace(ulong pml4)
    {
        Mutex* m = Locks.PagingMutex();
        Mutex.Acquire(m);
        ulong* l4 = (ulong*)pml4;
        for (ulong a = 1; a < 512; a++)
        {
            if ((l4[a] & 1) == 0) continue;
            ulong* l3 = (ulong*)(l4[a] & Mask);
            for (ulong b = 0; b < 512; b++)
            {
                if ((l3[b] & 1) == 0) continue;
                ulong* l2 = (ulong*)(l3[b] & Mask);
                for (ulong c = 0; c < 512; c++)
                {
                    if ((l2[c] & 1) == 0) continue;
                    ulong* l1 = (ulong*)(l2[c] & Mask);
                    for (ulong d = 0; d < 512; d++)
                        if ((l1[d] & 1) != 0 && (l1[d] & Owned) != 0) Pmm.Free(l1[d] & Mask, 1);
                    FreeTable((ulong)l1);
                }
                FreeTable((ulong)l2);
            }
            FreeTable((ulong)l3);
        }
        uint fp = PcidOf(pml4);
        if (fp != 0) asTab[fp].InUse = 0;
        FreeTable(pml4);
        Mutex.Release(m);
    }

    static ulong* NextUser(ulong* table, ulong idx)
    {
        ulong e = table[idx];
        if ((e & 1) == 0)
        {
            ulong t = NewTable();
            if (t == 0) return null;
            table[idx] = t | 7;                    // present | write | user
            return (ulong*)t;
        }
        if ((e & 4) == 0) table[idx] = e | 7;      // existing entry: add write + user
        return (ulong*)(e & Mask);
    }

    public static void DumpWalk(ulong v)
    {
        ulong e4 = ((ulong*)Pml4)[(v >> 39) & 511];
        Efi.Print("  pml4e "); Efi.PrintHex(e4); Efi.Print("\n");
        if ((e4 & 1) == 0) return;
        ulong e3 = ((ulong*)(e4 & Mask))[(v >> 30) & 511];
        Efi.Print("  pdpte "); Efi.PrintHex(e3); Efi.Print("\n");
        if ((e3 & 1) == 0 || (e3 & Large) != 0) return;
        ulong e2 = ((ulong*)(e3 & Mask))[(v >> 21) & 511];
        Efi.Print("  pde   "); Efi.PrintHex(e2); Efi.Print("\n");
        if ((e2 & 1) == 0 || (e2 & Large) != 0) return;
        ulong e1 = ((ulong*)(e2 & Mask))[(v >> 12) & 511];
        Efi.Print("  pte   "); Efi.PrintHex(e1); Efi.Print("\n");
        Efi.Print("  cr3 "); Efi.PrintHex(Cpu.Cr3()); Efi.Print(" pml4 "); Efi.PrintHex(Pml4); Efi.Print("\n");
    }

    // Counts what is mapped: 2 MiB pages, 4 KiB page tables, and present 4 KiB pages in them.
    public static void Stats(ulong* large, ulong* pts, ulong* small)
    {
        *large = 0; *pts = 0; *small = 0;
        if (Pml4 == 0) return;

        ulong* l4 = (ulong*)Pml4;
        for (ulong a = 0; a < 512; a++)
        {
            if ((l4[a] & 1) == 0) continue;
            ulong* l3 = (ulong*)(l4[a] & Mask);
            for (ulong b = 0; b < 512; b++)
            {
                if ((l3[b] & 1) == 0 || (l3[b] & Large) != 0) continue;
                ulong* l2 = (ulong*)(l3[b] & Mask);
                for (ulong c = 0; c < 512; c++)
                {
                    ulong e = l2[c];
                    if ((e & 1) == 0) continue;
                    if ((e & Large) != 0) { (*large)++; continue; }
                    (*pts)++;
                    ulong* l1 = (ulong*)(e & Mask);
                    for (ulong d = 0; d < 512; d++)
                        if ((l1[d] & 1) != 0) (*small)++;
                }
            }
        }
    }
}