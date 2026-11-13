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
            // does not validate it. Pass the real one if you can get it from zerolib.
            if (!EfiStatus.IsError(bs->ExitBootServices(null, key)))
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

    // Hands every Conventional region of the final map to the page allocator.
    // Deliberately NOT freed yet: Loader* (our image, statics, bitmap), BootServices*
    // (our stack and the firmware's IDT may live there) and AcpiReclaim (until ACPI
    // has been parsed).
    public static ulong ClaimMemory()
    {
        ulong before = Pmm.FreeFrames;

        for (ulong i = 0; i < MapCount; i++)
        {
            EfiMemoryDescriptor* d = (EfiMemoryDescriptor*)((byte*)Map + i * MapDescSize);
            if (d->Type != EfiMemoryType.Conventional) continue;

            ulong start = d->PhysicalStart;
            ulong pages = d->NumberOfPages;

            // keep the first MiB alone (BIOS data, future AP trampoline)
            if (start < OneMiB)
            {
                ulong end = start + pages * Pmm.PageSize;
                if (end <= OneMiB) continue;
                pages = (end - OneMiB) / Pmm.PageSize;
                start = OneMiB;
            }
            Pmm.Free(start, pages);
        }
        return Pmm.FreeFrames - before;
    }
}