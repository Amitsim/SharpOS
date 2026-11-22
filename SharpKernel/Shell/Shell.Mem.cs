static unsafe partial class Shell
{
    // ------------------------------------------------------------ memory map

    static string TypeName(uint t)
    {
        if (t == 0) return "Reserved";
        if (t == 1) return "LoaderCode";
        if (t == 2) return "LoaderData";
        if (t == 3) return "BootSvcCode";
        if (t == 4) return "BootSvcData";
        if (t == 5) return "RuntimeCode";
        if (t == 6) return "RuntimeData";
        if (t == 7) return "Conventional";
        if (t == 8) return "Unusable";
        if (t == 9) return "AcpiReclaim";
        if (t == 10) return "AcpiNvs";
        if (t == 11) return "MMIO";
        if (t == 12) return "MMIOPort";
        if (t == 13) return "PalCode";
        if (t == 14) return "Persistent";
        return "?";
    }

    static void Mem()
    {
        ulong count = 0, descSize = 0;
        EfiMemoryDescriptor* map;
        if (Efi.Exited) { map = Boot.Map; count = Boot.MapCount; descSize = Boot.MapDescSize; }
        else map = Pmm.LoadMap(&count, &descSize);

        ulong totalPages = 0, usablePages = 0, highest = 0;

        for (ulong i = 0; i < count; i++)
        {
            // MUST step by descSize, not sizeof(EfiMemoryDescriptor)
            EfiMemoryDescriptor* d = (EfiMemoryDescriptor*)((byte*)map + i * descSize);

            totalPages += d->NumberOfPages;

            uint t = d->Type;
            if (t == EfiMemoryType.Conventional ||
                t == EfiMemoryType.BootServicesCode ||
                t == EfiMemoryType.BootServicesData ||
                t == EfiMemoryType.LoaderCode ||
                t == EfiMemoryType.LoaderData)
                usablePages += d->NumberOfPages;

            ulong end = d->PhysicalStart + d->NumberOfPages * 4096;
            if (end > highest) highest = end;
        }

        Efi.Print("  regions     : "); Efi.PrintDec((uint)count); Efi.Print("\n");
        Efi.Print("  descriptor  : "); Efi.PrintDec((uint)descSize); Efi.Print(" bytes\n");
        Efi.Print("  mapped      : "); Efi.PrintDec((uint)(totalPages / 256)); Efi.Print(" MiB\n");
        Efi.Print("  reusable    : "); Efi.PrintDec((uint)(usablePages / 256)); Efi.Print(" MiB (after ExitBootServices)\n");
        Efi.Print("  highest addr: "); Efi.PrintHex(highest); Efi.Print("\n");

        if (!Efi.Exited)
            Efi.ST->BootServices->FreePool(map);
    }

    static void MemMap()
    {
        ulong count = 0, descSize = 0;
        EfiMemoryDescriptor* map;
        if (Efi.Exited) { map = Boot.Map; count = Boot.MapCount; descSize = Boot.MapDescSize; }
        else map = Pmm.LoadMap(&count, &descSize);

        for (ulong i = 0; i < count; i++)
        {
            EfiMemoryDescriptor* d = (EfiMemoryDescriptor*)((byte*)map + i * descSize);
            string name = TypeName(d->Type);

            Efi.Print("  "); Efi.Print(name);
            for (int p = name.Length; p < 14; p++) Efi.Print(" ");
            Efi.PrintHex(d->PhysicalStart);
            Efi.Print("  "); Efi.PrintDec((uint)d->NumberOfPages); Efi.Print(" pages\n");

            if (i % 20 == 19)   // pause so it doesn't scroll away
            {
                Efi.Print("  -- press a key --");
                Efi.WaitKey();
                Efi.Print("\r                  \r");
            }
        }

        if (!Efi.Exited)
            Efi.ST->BootServices->FreePool(map);
    }

    // ------------------------------------------------------------ page allocator

    static void PmmStats()
    {
        Efi.Print("  tracked : "); Efi.PrintDec((uint)(Pmm.TotalFrames / 256)); Efi.Print(" MiB (bitmap ");
        Efi.PrintDec((uint)Pmm.BitmapPages); Efi.Print(" pages at "); Efi.PrintHex(Pmm.BitmapBase); Efi.Print(")\n");
        Efi.Print("  arena   : "); Efi.PrintHex(Pmm.ArenaBase); Efi.Print(", ");
        Efi.PrintDec((uint)Pmm.ArenaFrames); Efi.Print(" pages\n");
        Efi.Print("  free    : "); Efi.PrintDec((uint)Pmm.FreeFrames); Efi.Print(" pages (");
        Efi.PrintDec((uint)(Pmm.FreeFrames / 256)); Efi.Print(" MiB)\n");
    }

    static void PmmTest()
    {
        ulong before = Pmm.FreeFrames;

        // 1) allocate pages, chaining them through their own first 8 bytes (no array needed)
        ulong head = 0, got = 0;
        for (ulong i = 0; i < 1000; i++)
        {
            ulong p = Pmm.AllocPage();
            if (p == 0) break;
            ulong* q = (ulong*)p;
            q[0] = head;
            q[1] = i ^ 0xA5A5A5A5A5A5A5A5UL;
            head = p;
            got++;
        }

        // 2) walk the chain: wrong data or a loop means two allocations got the same page
        bool ok = true;
        ulong cnt = 0, cur = head;
        while (cur != 0 && cnt <= got)
        {
            ulong* q = (ulong*)cur;
            if (q[1] != ((got - 1 - cnt) ^ 0xA5A5A5A5A5A5A5A5UL)) ok = false;
            cur = q[0];
            cnt++;
        }
        if (cnt != got) ok = false;

        Efi.Print("  allocated "); Efi.PrintDec((uint)got); Efi.Print(" pages, chain ");
        Efi.Print(ok ? "OK\n" : "CORRUPT\n");

        // 3) free them all
        cur = head;
        while (cur != 0)
        {
            ulong next = ((ulong*)cur)[0];
            Pmm.Free(cur, 1);
            cur = next;
        }

        // 4) contiguous allocation: 256 pages = 1 MiB
        ulong big = Pmm.AllocPages(256);
        Efi.Print("  contiguous 1 MiB at "); Efi.PrintHex(big);
        if (big != 0)
        {
            Pmm.Zero(big, 256);
            Pmm.Free(big, 256);
        }
        Efi.Print("\n");

        ulong after = Pmm.FreeFrames;
        Efi.Print("  free before/after: "); Efi.PrintDec((uint)before); Efi.Print(" / ");
        Efi.PrintDec((uint)after); Efi.Print(after == before ? "  (PASS)\n" : "  (LEAK!)\n");
    }

    // ------------------------------------------------------------ heap

    static void HeapStats()
    {
        Efi.Print("  total   : "); Efi.PrintDec((uint)(Heap.Total / 1024)); Efi.Print(" KiB\n");
        Efi.Print("  used    : "); Efi.PrintDec((uint)Heap.Used); Efi.Print(" bytes\n");
        Efi.Print("  largest : "); Efi.PrintDec((uint)Heap.LargestFree()); Efi.Print(" bytes free\n");
        Efi.Print("  allocs  : "); Efi.PrintDec((uint)Heap.Allocs);
        Efi.Print("  frees: "); Efi.PrintDec((uint)Heap.Frees);
        Efi.Print("  bad frees: "); Efi.PrintDec((uint)Heap.BadFrees); Efi.Print("\n");
        Efi.Print("  walk    : "); Efi.Print(Heap.Check() ? "OK" : "CORRUPT");
        Efi.Print(" ("); Efi.PrintDec((uint)Heap.Blocks); Efi.Print(" blocks)\n");
    }

    // Each test block: [0]=next, [1]=size, [2]=id, then a byte pattern. Lists are chained
    // through the blocks themselves (no arrays).
    static bool VerifyBlocks(void* head)
    {
        bool ok = true;
        byte* p = (byte*)head;
        while (p != null)
        {
            ulong sz = ((ulong*)p)[1];
            ulong id = ((ulong*)p)[2];
            if (Heap.SizeOf(p) < sz) ok = false;
            for (ulong j = 24; j < sz; j++)
                if (p[j] != (byte)(id + j)) { ok = false; break; }
            p = (byte*)((void**)p)[0];
        }
        return ok;
    }

    static void HeapTest()
    {
        // Baseline: other threads (boot, idle, input) own a few live blocks, so "everything
        // freed" means "back to how the heap looked before the test", not "empty".
        bool okBase = Heap.Check();                 // also sets Heap.Blocks
        ulong baseUsed = Heap.Used;
        ulong baseBlocks = Heap.Blocks;
        ulong baseBad = Heap.BadFrees;

        // 1) many allocations of varied sizes, each filled with a pattern
        void* head = null;
        uint n = 0;
        for (uint i = 0; i < 2000; i++)
        {
            ulong sz = 32 + (i * 37) % 600;
            byte* p = (byte*)Heap.Alloc(sz);
            if (p == null) break;
            ((void**)p)[0] = head;
            ((ulong*)p)[1] = sz;
            ((ulong*)p)[2] = i;
            for (ulong j = 24; j < sz; j++) p[j] = (byte)(i + j);
            head = p;
            n++;
        }
        bool ok = VerifyBlocks(head);
        Efi.Print("  allocated "); Efi.PrintDec(n); Efi.Print(" blocks, patterns ");
        Efi.Print(ok ? "OK\n" : "CORRUPT\n");

        // 2) free every other block (fragmentation), keep the rest
        void* keep = null;
        byte* c = (byte*)head;
        while (c != null)
        {
            byte* next = (byte*)((void**)c)[0];
            if ((((ulong*)c)[2] & 1) == 0) Heap.Free(c);
            else { ((void**)c)[0] = keep; keep = c; }
            c = next;
        }
        bool ok2 = VerifyBlocks(keep) && Heap.Check();
        Efi.Print("  after freeing half: "); Efi.Print(ok2 ? "OK\n" : "CORRUPT\n");

        // 3) allocate into the holes, realloc grows and preserves data
        byte* r = (byte*)Heap.Alloc(100);
        bool ok3 = r != null;
        if (ok3)
        {
            for (int i = 0; i < 100; i++) r[i] = (byte)i;
            r = (byte*)Heap.Realloc(r, 5000);
            ok3 = r != null;
            for (int i = 0; ok3 && i < 100; i++) if (r[i] != (byte)i) ok3 = false;
        }
        Efi.Print("  realloc 100 -> 5000: "); Efi.Print(ok3 ? "OK\n" : "FAIL\n");
        Heap.Free(r);

        // 4) a 1 MiB block
        void* big = Heap.Alloc(1 << 20);
        bool ok4 = big != null;
        Efi.Print("  1 MiB block: "); Efi.Print(ok4 ? "OK\n" : "FAIL\n");
        Heap.Free(big);

        // free everything that is left
        c = (byte*)keep;
        while (c != null)
        {
            byte* next = (byte*)((void**)c)[0];
            Heap.Free(c);
            c = next;
        }

        // 5) back to the baseline: same used bytes, same block layout, no new bad frees
        bool ok5 = okBase && Heap.Check() && Heap.Used == baseUsed
                && Heap.Blocks == baseBlocks && Heap.BadFrees == baseBad;
        Efi.Print("  all freed: ");
        if (ok5) { Efi.Print("OK (back to baseline, "); Efi.PrintDec((uint)Heap.Used); Efi.Print(" bytes live)\n"); }
        else
        {
            Efi.Print("LEAK/CORRUPT (used "); Efi.PrintDec((uint)Heap.Used);
            Efi.Print(" want "); Efi.PrintDec((uint)baseUsed);
            Efi.Print(", blocks "); Efi.PrintDec((uint)Heap.Blocks);
            Efi.Print(" want "); Efi.PrintDec((uint)baseBlocks); Efi.Print(")\n");
        }
        Efi.Print(ok && ok2 && ok3 && ok4 && ok5 ? "  heaptest PASS\n" : "  heaptest FAIL\n");
    }

    // ------------------------------------------------------------ paging

    static void PagingInfo()
    {
        ulong large = 0, pts = 0, small = 0;
        Paging.Stats(&large, &pts, &small);
        Efi.Print("  cr3         : "); Efi.PrintHex(Cpu.Cr3()); Efi.Print("\n");
        Efi.Print("  2 MiB pages : "); Efi.PrintDec((uint)large); Efi.Print("\n");
        Efi.Print("  4 KiB tables: "); Efi.PrintDec((uint)pts);
        Efi.Print("  ("); Efi.PrintDec((uint)small); Efi.Print(" pages present)\n");
        Efi.Print("  splits      : "); Efi.PrintDec((uint)Paging.Splits); Efi.Print("\n");
        Efi.Print("  table pages : "); Efi.PrintDec((uint)Paging.Tables); Efi.Print(" allocated\n");
    }

    static void PagingTest()
    {
        const ulong A = 0x0000400000000000UL;          // far outside the identity map
        const ulong B = A + 0x10000;

        ulong p = Pmm.AllocPage();
        if (p == 0) { Efi.Print("  out of pages\n"); return; }
        Pmm.Zero(p, 1);

        // 1) one frame, two non-identity addresses
        bool ok1 = Paging.Map(A, p, PageFlags.Ram) == PageResult.Ok && Paging.Map(B, p, PageFlags.Ram) == PageResult.Ok;
        if (ok1)
        {
            *(ulong*)A = 0x1122334455667788UL;
            ok1 = *(ulong*)B == 0x1122334455667788UL;
        }
        ulong ph = 0, fl = 0;
        bool ok2 = Paging.Translate(B + 0x123, &ph, &fl) && ph == p + 0x123;
        Efi.Print("  alias map/read  : "); Efi.Print(ok1 ? "OK\n" : "FAIL\n");
        Efi.Print("  translate       : "); Efi.Print(ok2 ? "OK\n" : "FAIL\n");

        // 2) unmap one alias, the other must survive
        bool ok3 = Paging.Unmap(A) == PageResult.Ok && !Paging.IsMapped(A) && *(ulong*)B == 0x1122334455667788UL;
        bool ok4 = Paging.Unmap(B) == PageResult.Ok && !Paging.IsMapped(B);
        Efi.Print("  unmap           : "); Efi.Print(ok3 && ok4 ? "OK\n" : "FAIL\n");

        // 3) punch a hole in the identity map (forces a 2 MiB split if there still is one), then restore it
        ulong splits = Paging.Splits;
        bool ok5 = Paging.Unmap(p) == PageResult.Ok && !Paging.IsMapped(p)
          && Paging.IsMapped(p + 4096) && Paging.IsMapped(p - 4096);
        bool ok6 = Paging.Map(p, p, PageFlags.Ram) == PageResult.Ok && Paging.IsMapped(p);
        *(ulong*)p = 42;                                // must not fault
        Efi.Print("  identity hole   : "); Efi.Print(ok5 && ok6 ? "OK" : "FAIL");
        Efi.Print(Paging.Splits != splits ? " (split a 2 MiB page)\n" : " (already 4 KiB)\n");

        Pmm.Free(p, 1);
        Efi.Print(ok1 && ok2 && ok3 && ok4 && ok5 && ok6 ? "  pagetest PASS\n" : "  pagetest FAIL\n");
    }
}