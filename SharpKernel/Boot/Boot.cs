// Boot.cs - step 6: leave UEFI boot services and take over the machine.
//
// After ExitBootServices succeeds:
//   - no BootServices calls at all (AllocatePool, ConOut, ConIn, WaitForEvent, ...)
//   - RuntimeServices (ResetSystem) still works
//   - the framebuffer stays valid, so Gfx keeps drawing
//   - there is NO keyboard until you can talk to the hardware yourself (step 7)

static unsafe class Boot
{
    const ulong OneMiB = 0x100000;

    // The final memory map, kept after exit (it lives in LoaderData, so it stays valid).
    public static EfiMemoryDescriptor* Map;
    public static ulong MapCount, MapDescSize;

    // Returns true if boot services are gone. Nothing may print between the final
    // GetMemoryMap and ExitBootServices: any boot service call can change the map key.
    public static bool Exit()
    {
        EfiBootServices* bs = Efi.ST->BootServices;
        void* image = FindImageHandle();

        ulong size = 0, key = 0, ds = 0;
        uint ver = 0;

        // Size the buffer once, up front, with slack: allocating inside the retry loop
        // would itself change the map.
        bs->GetMemoryMap(&size, null, &key, &ds, &ver);
        ulong cap = size + ds * 32;

        EfiMemoryDescriptor* map = null;
        if (EfiStatus.IsError(bs->AllocatePool(EfiMemoryType.LoaderData, cap, (void**)&map)))
            return false;

        for (int attempt = 0; attempt < 8; attempt++)
        {
            size = cap;   // GetMemoryMap overwrites this with the used size
            if (EfiStatus.IsError(bs->GetMemoryMap(&size, map, &key, &ds, &ver)))
                return false;

            // The image handle is only used to notify exit-boot-services events; EDK2/OVMF
            // does not validate it.
            if (!EfiStatus.IsError(bs->ExitBootServices(image, key)))
            {
                Efi.Exited = true;       // from here on Efi.Write must not touch ConOut
                Map = map;
                MapCount = size / ds;
                MapDescSize = ds;
                return true;
            }
            // map key was stale: loop and fetch a fresh map
        }
        return false;
    }
    
    static void FreeRegion(ulong start, ulong pages)
    {
        if (start < OneMiB)
        {
            ulong end = start + pages * Pmm.PageSize;
            if (end <= OneMiB) return;
            pages = (end - OneMiB) / Pmm.PageSize;
            start = OneMiB;
        }
        Pmm.Free(start, pages);
    }

    // Returns true if addr is in a region that is RAM or will be reclaimed as RAM.
    public static ulong ClaimMemory()
    {
        ulong before = Pmm.FreeFrames;
        for (ulong i = 0; i < MapCount; i++)
        {
            EfiMemoryDescriptor* d = (EfiMemoryDescriptor*)((byte*)Map + i * MapDescSize);
            if (d->Type == EfiMemoryType.Conventional) FreeRegion(d->PhysicalStart, d->NumberOfPages);
        }
        return Pmm.FreeFrames - before;
    }

    // Only call once RSP is off the firmware stack and our GDT/IDT/page tables are live.
    public static ulong ReclaimBootServices()
    {
        ulong before = Pmm.FreeFrames;
        for (ulong i = 0; i < MapCount; i++)
        {
            EfiMemoryDescriptor* d = (EfiMemoryDescriptor*)((byte*)Map + i * MapDescSize);
            if (d->Type == EfiMemoryType.BootServicesCode || d->Type == EfiMemoryType.BootServicesData)
                FreeRegion(d->PhysicalStart, d->NumberOfPages);
        }
        return Pmm.FreeFrames - before;
    }

    /// <summary>
    /// Finds the UEFI image handle for this running image. This is used to call ExitBootServices.
    /// </summary>
    /// <returns></returns>
    static void* FindImageHandle()
    {
        EfiBootServices* bs = Efi.ST->BootServices;
        EfiGuid g = EfiGuids.LoadedImage();
        ulong n = 0;
        void** handles = null;
        if (EfiStatus.IsError(bs->LocateHandleBuffer(EfiLocateSearchType.ByProtocol, &g, null, &n, &handles)))
            return null;

        ulong me = (ulong)(void*)(delegate*<bool>)&Exit;
        void* found = null;
        for (ulong i = 0; i < n && found == null; i++)
        {
            EfiLoadedImage* li = null;
            if (EfiStatus.IsError(bs->HandleProtocol(handles[i], &g, (void**)&li)) || li == null) continue;
            ulong b = (ulong)li->ImageBase;
            if (me >= b && me < b + li->ImageSize) found = handles[i];
        }
        bs->FreePool(handles);
        return found;
    }
}