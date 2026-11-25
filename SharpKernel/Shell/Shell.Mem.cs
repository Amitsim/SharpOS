using SharpKernel.Boot;
using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Memory;

public static unsafe partial class Shell
{
    private static string GetMemoryTypeName(uint type) => type switch
    {
        0 => "Reserved",
        1 => "LoaderCode",
        2 => "LoaderData",
        3 => "BootSvcCode",
        4 => "BootSvcData",
        5 => "RuntimeCode",
        6 => "RuntimeData",
        7 => "Conventional",
        8 => "Unusable",
        9 => "AcpiReclaim",
        10 => "AcpiNvs",
        11 => "MMIO",
        12 => "MMIOPort",
        13 => "PalCode",
        14 => "Persistent",
        _ => "?",
    };

    private static bool TryGetMemoryMap(out EfiMemoryMap map, out bool freePoolOnExit)
    {
        if (BootManager.HasBootServicesExited)
        {
            map = BootManager.MemoryMap;
            freePoolOnExit = false;
            return map.IsValid;
        }

        EfiBootServices* bs = KernelConsole.SystemTable->BootServices;
        ulong size = 0, key = 0, descSize = 0;
        uint version = 0;
        bs->GetMemoryMap(&size, null, &key, &descSize, &version);
        size += descSize * 16;

        EfiMemoryDescriptor* buffer = null;
        if (EfiStatus.IsError(bs->AllocatePool(EfiMemoryType.LoaderData, size, (void**)&buffer)))
        {
            map = default;
            freePoolOnExit = false;
            return false;
        }

        if (EfiStatus.IsError(bs->GetMemoryMap(&size, buffer, &key, &descSize, &version)))
        {
            bs->FreePool(buffer);
            map = default;
            freePoolOnExit = false;
            return false;
        }

        map = new EfiMemoryMap(buffer, size / descSize, descSize);
        freePoolOnExit = true;
        return true;
    }

    private static void PrintMemorySummary()
    {
        if (!TryGetMemoryMap(out EfiMemoryMap map, out bool freePool))
        {
            KernelConsole.Write("  cannot read memory map\n");
            return;
        }

        ulong totalPages = 0, usablePages = 0, highest = 0;
        for (ulong i = 0; i < map.Count; i++)
        {
            EfiMemoryDescriptor* d = map.GetDescriptor(i);
            totalPages += d->NumberOfPages;

            uint t = d->Type;
            if (t == EfiMemoryType.Conventional ||
                t == EfiMemoryType.BootServicesCode ||
                t == EfiMemoryType.BootServicesData ||
                t == EfiMemoryType.LoaderCode ||
                t == EfiMemoryType.LoaderData)
            {
                usablePages += d->NumberOfPages;
            }

            ulong end = d->PhysicalStart + d->NumberOfPages * PhysicalMemoryAllocator.PageSize;
            if (end > highest) highest = end;
        }

        KernelConsole.Write("  regions     : "); KernelConsole.WriteDecimal((uint)map.Count); KernelConsole.Write("\n");
        KernelConsole.Write("  descriptor  : "); KernelConsole.WriteDecimal((uint)map.DescriptorSize); KernelConsole.Write(" bytes\n");
        KernelConsole.Write("  mapped      : "); KernelConsole.WriteDecimal((uint)(totalPages / 256)); KernelConsole.Write(" MiB\n");
        KernelConsole.Write("  reusable    : "); KernelConsole.WriteDecimal((uint)(usablePages / 256)); KernelConsole.Write(" MiB (after ExitBootServices)\n");
        KernelConsole.Write("  highest addr: "); KernelConsole.WriteHex(highest); KernelConsole.Write("\n");

        if (freePool)
        {
            KernelConsole.SystemTable->BootServices->FreePool(map.Entries);
        }
    }

    private static void PrintMemoryMap()
    {
        if (!TryGetMemoryMap(out EfiMemoryMap map, out bool freePool))
        {
            KernelConsole.Write("  cannot read memory map\n");
            return;
        }

        for (ulong i = 0; i < map.Count; i++)
        {
            EfiMemoryDescriptor* d = map.GetDescriptor(i);
            string name = GetMemoryTypeName(d->Type);

            KernelConsole.Write("  ");
            KernelConsole.Write(name);
            for (int pad = name.Length; pad < 14; pad++) KernelConsole.Write(" ");
            KernelConsole.WriteHex(d->PhysicalStart);
            KernelConsole.Write("  ");
            KernelConsole.WriteDecimal((uint)d->NumberOfPages);
            KernelConsole.Write(" pages\n");

            if (i % 20 == 19)
            {
                KernelConsole.Write("  -- press a key --");
                KernelConsole.ReadKeyBlocking();
                KernelConsole.Write("\r                  \r");
            }
        }

        if (freePool)
        {
            KernelConsole.SystemTable->BootServices->FreePool(map.Entries);
        }
    }

    // ------------------------------------------------------------ Page Allocator

    private static void PrintPmmStats()
    {
        KernelConsole.Write("  tracked : "); KernelConsole.WriteDecimal((uint)(PhysicalMemoryAllocator.TotalFrames / 256));
        KernelConsole.Write(" MiB (bitmap "); KernelConsole.WriteDecimal((uint)PhysicalMemoryAllocator.BitmapPageCount);
        KernelConsole.Write(" pages at "); KernelConsole.WriteHex(PhysicalMemoryAllocator.BitmapBase.Value); KernelConsole.Write(")\n");
        KernelConsole.Write("  arena   : "); KernelConsole.WriteHex(PhysicalMemoryAllocator.ArenaBase.Value);
        KernelConsole.Write(", "); KernelConsole.WriteDecimal((uint)PhysicalMemoryAllocator.ArenaFrameCount); KernelConsole.Write(" pages\n");
        KernelConsole.Write("  free    : "); KernelConsole.WriteDecimal((uint)PhysicalMemoryAllocator.FreeFrames);
        KernelConsole.Write(" pages ("); KernelConsole.WriteDecimal((uint)(PhysicalMemoryAllocator.FreeFrames / 256)); KernelConsole.Write(" MiB)\n");
    }

    private static void RunPmmTest()
    {
        ulong before = PhysicalMemoryAllocator.FreeFrames;
        ulong head = 0, got = 0;

        for (ulong i = 0; i < 1000; i++)
        {
            PhysicalAddress page = PhysicalMemoryAllocator.AllocatePage();
            if (page.IsZero) break;

            ulong* q = page.ToPointer<ulong>();
            q[0] = head;
            q[1] = i ^ 0xA5A5A5A5A5A5A5A5UL;
            head = page.Value;
            got++;
        }

        bool ok = true;
        ulong count = 0, cursor = head;
        while (cursor != 0 && count <= got)
        {
            ulong* q = (ulong*)cursor;
            if (q[1] != ((got - 1 - count) ^ 0xA5A5A5A5A5A5A5A5UL)) ok = false;
            cursor = q[0];
            count++;
        }
        if (count != got) ok = false;

        KernelConsole.Write("  allocated "); KernelConsole.WriteDecimal((uint)got);
        KernelConsole.Write(" pages, chain "); KernelConsole.Write(ok ? "OK\n" : "CORRUPT\n");

        cursor = head;
        while (cursor != 0)
        {
            ulong next = ((ulong*)cursor)[0];
            PhysicalMemoryAllocator.Free(new PhysicalAddress(cursor), 1);
            cursor = next;
        }

        PhysicalAddress big = PhysicalMemoryAllocator.AllocateContiguousPages(256);
        KernelConsole.Write("  contiguous 1 MiB at "); KernelConsole.WriteHex(big.Value);
        if (!big.IsZero)
        {
            PhysicalMemoryAllocator.ZeroPages(big, 256);
            PhysicalMemoryAllocator.Free(big, 256);
        }
        KernelConsole.Write("\n");

        ulong after = PhysicalMemoryAllocator.FreeFrames;
        KernelConsole.Write("  free before/after: "); KernelConsole.WriteDecimal((uint)before);
        KernelConsole.Write(" / "); KernelConsole.WriteDecimal((uint)after);
        KernelConsole.Write(after == before ? "  (PASS)\n" : "  (LEAK!)\n");
    }

    // ------------------------------------------------------------ Heap

    private static void PrintHeapStats()
    {
        KernelConsole.Write("  total   : "); KernelConsole.WriteDecimal((uint)(KernelHeap.TotalBytes / 1024)); KernelConsole.Write(" KiB\n");
        KernelConsole.Write("  used    : "); KernelConsole.WriteDecimal((uint)KernelHeap.UsedBytes); KernelConsole.Write(" bytes\n");
        KernelConsole.Write("  largest : "); KernelConsole.WriteDecimal((uint)KernelHeap.LargestFreeBlock()); KernelConsole.Write(" bytes free\n");
        KernelConsole.Write("  allocs  : "); KernelConsole.WriteDecimal((uint)KernelHeap.AllocationCount);
        KernelConsole.Write("  frees: "); KernelConsole.WriteDecimal((uint)KernelHeap.FreeCount);
        KernelConsole.Write("  bad frees: "); KernelConsole.WriteDecimal((uint)KernelHeap.InvalidFreeCount); KernelConsole.Write("\n");
        KernelConsole.Write("  walk    : "); KernelConsole.Write(KernelHeap.VerifyIntegrity() ? "OK" : "CORRUPT");
        KernelConsole.Write(" ("); KernelConsole.WriteDecimal((uint)KernelHeap.BlockCount); KernelConsole.Write(" blocks)\n");
    }

    private static bool VerifyBlocks(void* head)
    {
        byte* p = (byte*)head;
        while (p != null)
        {
            ulong size = ((ulong*)p)[1];
            ulong id = ((ulong*)p)[2];
            if (KernelHeap.GetPayloadSize(p) < size) return false;

            for (ulong j = 24; j < size; j++)
            {
                if (p[j] != (byte)(id + j)) return false;
            }
            p = (byte*)((void**)p)[0];
        }
        return true;
    }

    private static void RunHeapTest()
    {
        bool okBase = KernelHeap.VerifyIntegrity();
        ulong baseUsed = KernelHeap.UsedBytes;
        ulong baseBlocks = KernelHeap.BlockCount;
        ulong baseBad = KernelHeap.InvalidFreeCount;

        void* head = null;
        uint allocated = 0;
        for (uint i = 0; i < 2000; i++)
        {
            ulong size = 32 + (i * 37) % 600;
            byte* p = (byte*)KernelHeap.Allocate(size);
            if (p == null) break;

            ((void**)p)[0] = head;
            ((ulong*)p)[1] = size;
            ((ulong*)p)[2] = i;
            for (ulong j = 24; j < size; j++) p[j] = (byte)(i + j);
            head = p;
            allocated++;
        }

        bool ok = VerifyBlocks(head);
        KernelConsole.Write("  allocated "); KernelConsole.WriteDecimal(allocated);
        KernelConsole.Write(" blocks, patterns "); KernelConsole.Write(ok ? "OK\n" : "CORRUPT\n");

        void* keep = null;
        byte* cursor = (byte*)head;
        while (cursor != null)
        {
            byte* next = (byte*)((void**)cursor)[0];
            if ((((ulong*)cursor)[2] & 1) == 0) KernelHeap.Free(cursor);
            else { ((void**)cursor)[0] = keep; keep = cursor; }
            cursor = next;
        }

        bool ok2 = VerifyBlocks(keep) && KernelHeap.VerifyIntegrity();
        KernelConsole.Write("  after freeing half: "); KernelConsole.Write(ok2 ? "OK\n" : "CORRUPT\n");

        byte* reallocBuf = (byte*)KernelHeap.Allocate(100);
        bool ok3 = reallocBuf != null;
        if (ok3)
        {
            for (int i = 0; i < 100; i++) reallocBuf![i] = (byte)i;
            reallocBuf = (byte*)KernelHeap.Reallocate(reallocBuf, 5000);
            ok3 = reallocBuf != null;
            for (int i = 0; ok3 && i < 100; i++)
            {
                if (reallocBuf![i] != (byte)i) ok3 = false;
            }
        }
        KernelConsole.Write("  realloc 100 -> 5000: "); KernelConsole.Write(ok3 ? "OK\n" : "FAIL\n");
        KernelHeap.Free(reallocBuf);

        void* big = KernelHeap.Allocate(1 << 20);
        bool ok4 = big != null;
        KernelConsole.Write("  1 MiB block: "); KernelConsole.Write(ok4 ? "OK\n" : "FAIL\n");
        KernelHeap.Free(big);

        cursor = (byte*)keep;
        while (cursor != null)
        {
            byte* next = (byte*)((void**)cursor)[0];
            KernelHeap.Free(cursor);
            cursor = next;
        }

        bool ok5 = okBase &&
                   KernelHeap.VerifyIntegrity() &&
                   KernelHeap.UsedBytes == baseUsed &&
                   KernelHeap.BlockCount == baseBlocks &&
                   KernelHeap.InvalidFreeCount == baseBad;

        KernelConsole.Write("  all freed: ");
        if (ok5)
        {
            KernelConsole.Write("OK (back to baseline, ");
            KernelConsole.WriteDecimal((uint)KernelHeap.UsedBytes);
            KernelConsole.Write(" bytes live)\n");
        }
        else
        {
            KernelConsole.Write("LEAK/CORRUPT (used "); KernelConsole.WriteDecimal((uint)KernelHeap.UsedBytes);
            KernelConsole.Write(" want "); KernelConsole.WriteDecimal((uint)baseUsed);
            KernelConsole.Write(", blocks "); KernelConsole.WriteDecimal((uint)KernelHeap.BlockCount);
            KernelConsole.Write(" want "); KernelConsole.WriteDecimal((uint)baseBlocks);
            KernelConsole.Write(")\n");
        }

        KernelConsole.Write(ok && ok2 && ok3 && ok4 && ok5 ? "  heaptest PASS\n" : "  heaptest FAIL\n");
    }

    // ------------------------------------------------------------ Paging

    private static void PrintPagingInfo()
    {
        PageTableManager.GetStats(out ulong large, out ulong pts, out ulong small);
        KernelConsole.Write("  cr3         : "); KernelConsole.WriteHex(Processor.ReadCr3()); KernelConsole.Write("\n");
        KernelConsole.Write("  2 MiB pages : "); KernelConsole.WriteDecimal((uint)large); KernelConsole.Write("\n");
        KernelConsole.Write("  4 KiB tables: "); KernelConsole.WriteDecimal((uint)pts);
        KernelConsole.Write("  ("); KernelConsole.WriteDecimal((uint)small); KernelConsole.Write(" pages present)\n");
        KernelConsole.Write("  splits      : "); KernelConsole.WriteDecimal((uint)PageTableManager.SplitPageCount); KernelConsole.Write("\n");
        KernelConsole.Write("  table pages : "); KernelConsole.WriteDecimal((uint)PageTableManager.TablePageCount); KernelConsole.Write(" allocated\n");
    }

    private static void RunPagingTest()
    {
        var vaA = new VirtualAddress(0x0000400000000000UL);
        var vaB = vaA + 0x10000;

        PhysicalAddress page = PhysicalMemoryAllocator.AllocatePage();
        if (page.IsZero)
        {
            KernelConsole.Write("  out of pages\n");
            return;
        }
        PhysicalMemoryAllocator.ZeroPages(page, 1);

        bool ok1 = PageTableManager.Map(PageTableManager.KernelPml4, vaA, page, PageTableFlags.Ram) == PageResult.Ok &&
                   PageTableManager.Map(PageTableManager.KernelPml4, vaB, page, PageTableFlags.Ram) == PageResult.Ok;
        if (ok1)
        {
            *vaA.ToPointer<ulong>() = 0x1122334455667788UL;
            ok1 = *vaB.ToPointer<ulong>() == 0x1122334455667788UL;
        }

        bool ok2 = PageTableManager.Translate(vaB + 0x123, out PhysicalAddress translated, out _) &&
                   translated == page + 0x123;

        KernelConsole.Write("  alias map/read  : "); KernelConsole.Write(ok1 ? "OK\n" : "FAIL\n");
        KernelConsole.Write("  translate       : "); KernelConsole.Write(ok2 ? "OK\n" : "FAIL\n");

        bool ok3 = PageTableManager.Unmap(PageTableManager.KernelPml4, vaA) == PageResult.Ok &&
                   !PageTableManager.IsMapped(vaA) &&
                   *vaB.ToPointer<ulong>() == 0x1122334455667788UL;
        bool ok4 = PageTableManager.Unmap(PageTableManager.KernelPml4, vaB) == PageResult.Ok &&
                   !PageTableManager.IsMapped(vaB);
        KernelConsole.Write("  unmap           : "); KernelConsole.Write(ok3 && ok4 ? "OK\n" : "FAIL\n");

        ulong splits = PageTableManager.SplitPageCount;
        bool ok5 = PageTableManager.UnmapKernelPage(page) == PageResult.Ok &&
                   !PageTableManager.IsMapped(new VirtualAddress(page.Value)) &&
                   PageTableManager.IsMapped(new VirtualAddress(page.Value + 4096)) &&
                   PageTableManager.IsMapped(new VirtualAddress(page.Value - 4096));
        bool ok6 = PageTableManager.MapKernelPage(page, page, PageTableFlags.Ram) == PageResult.Ok &&
                   PageTableManager.IsMapped(new VirtualAddress(page.Value));
        *page.ToPointer<ulong>() = 42;

        KernelConsole.Write("  identity hole   : "); KernelConsole.Write(ok5 && ok6 ? "OK" : "FAIL");
        KernelConsole.Write(PageTableManager.SplitPageCount != splits ? " (split a 2 MiB page)\n" : " (already 4 KiB)\n");

        PhysicalMemoryAllocator.Free(page, 1);
        KernelConsole.Write(ok1 && ok2 && ok3 && ok4 && ok5 && ok6 ? "  pagetest PASS\n" : "  pagetest FAIL\n");
    }
}