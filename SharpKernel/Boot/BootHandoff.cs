// Leaves UEFI boot services and hands ownership of physical memory over to the kernel.
//
// After ExitBootServices succeeds:
//   - BootServices calls are forbidden (AllocatePool, ConOut, ConIn, WaitForEvent, etc.).
//   - RuntimeServices (ResetSystem) remains valid.
//   - The GOP framebuffer remains valid for KernelConsole.

using SharpKernel.Memory;

namespace SharpKernel.Boot;

/// <summary>
/// Safe indexed view over a UEFI memory map whose descriptor stride may exceed <c>sizeof(EfiMemoryDescriptor)</c>.
/// </summary>
internal readonly unsafe struct EfiMemoryMap
{
    public readonly EfiMemoryDescriptor* Entries;
    public readonly ulong Count;
    public readonly ulong DescriptorSize;

    public EfiMemoryMap(EfiMemoryDescriptor* entries, ulong count, ulong descriptorSize)
    {
        Entries = entries;
        Count = count;
        DescriptorSize = descriptorSize;
    }

    public bool IsValid => Entries != null && Count != 0 && DescriptorSize != 0;

    /// <summary>Returns a pointer to the descriptor at <paramref name="index"/> using the firmware stride.</summary>
    public EfiMemoryDescriptor* GetDescriptor(ulong index) =>
        (EfiMemoryDescriptor*)((byte*)Entries + index * DescriptorSize);
}

/// <summary>
/// Coordinates <c>ExitBootServices</c> and physical memory reclamation from the final UEFI memory map.
/// </summary>
internal static unsafe class BootHandoff
{
    private const ulong OneMiB = 0x100000;

    public static EfiMemoryMap MemoryMap { get; private set; }
    public static bool HasBootServicesExited { get; private set; }

    /// <summary>
    /// Obtains the final UEFI memory map and calls <c>ExitBootServices</c>.
    /// Nothing may print between the final <c>GetMemoryMap</c> and <c>ExitBootServices</c>.
    /// </summary>
    public static bool ExitBootServices(EfiSystemTable* systemTable)
    {
        EfiBootServices* bootServices = systemTable->BootServices;
        void* imageHandle = FindImageHandle(bootServices);

        ulong mapSize = 0;
        ulong mapKey = 0;
        ulong descriptorSize = 0;
        uint descriptorVersion = 0;

        // Allocate with slack up front so retries never allocate and invalidate the map key.
        bootServices->GetMemoryMap(&mapSize, null, &mapKey, &descriptorSize, &descriptorVersion);
        ulong capacity = mapSize + descriptorSize * 32;

        EfiMemoryDescriptor* mapBuffer = null;
        if (EfiStatus.IsError(
                bootServices->AllocatePool(EfiMemoryType.LoaderData, capacity, (void**)&mapBuffer)))
        {
            return false;
        }

        for (int attempt = 0; attempt < 8; attempt++)
        {
            mapSize = capacity;
            if (EfiStatus.IsError(
                    bootServices->GetMemoryMap(&mapSize, mapBuffer, &mapKey, &descriptorSize, &descriptorVersion)))
            {
                return false;
            }

            if (!EfiStatus.IsError(bootServices->ExitBootServices(imageHandle, mapKey)))
            {
                HasBootServicesExited = true;
                MemoryMap = new EfiMemoryMap(mapBuffer, mapSize / descriptorSize, descriptorSize);
                return true;
            }
        }

        return false;
    }

    /// <summary>Releases all <c>Conventional</c> memory regions above 1 MiB into the physical allocator and returns the number of frames freed.</summary>
    public static ulong ClaimConventionalMemory() =>
        FreeRegionsByType(EfiMemoryType.Conventional);

    /// <summary>
    /// Reclaims <c>BootServicesCode</c> and <c>BootServicesData</c> regions.
    /// Must only be called once RSP is off the firmware stack and kernel page tables/IDT/GDT are active.
    /// </summary>
    public static ulong ReclaimBootServicesMemory() =>
        FreeRegionsByType(EfiMemoryType.BootServicesCode, EfiMemoryType.BootServicesData);

    private static ulong FreeRegionsByType(uint primaryType, uint secondaryType = 0xFFFFFFFFu)
    {
        ulong before = PhysicalMemoryAllocator.FreeFrames;
        for (ulong i = 0; i < MemoryMap.Count; i++)
        {
            EfiMemoryDescriptor* desc = MemoryMap.GetDescriptor(i);
            if (desc->Type == primaryType || desc->Type == secondaryType)
            {
                FreeRegionAbove1MiB(desc->PhysicalStart, desc->NumberOfPages);
            }
        }

        return PhysicalMemoryAllocator.FreeFrames - before;
    }

    private static void FreeRegionAbove1MiB(ulong startPhysical, ulong pageCount)
    {
        if (startPhysical < OneMiB)
        {
            ulong end = startPhysical + pageCount * PhysicalMemoryAllocator.PageSize;
            if (end <= OneMiB)
            {
                return;
            }

            pageCount = (end - OneMiB) / PhysicalMemoryAllocator.PageSize;
            startPhysical = OneMiB;
        }

        PhysicalMemoryAllocator.Free(new PhysicalAddress(startPhysical), pageCount);
    }

    private static void* FindImageHandle(EfiBootServices* bootServices)
    {
        EfiGuid loadedImageGuid = EfiGuids.LoadedImage();
        ulong handleCount = 0;
        void** handles = null;

        if (EfiStatus.IsError(
                bootServices->LocateHandleBuffer(EfiLocateSearchType.ByProtocol, &loadedImageGuid, null, &handleCount, &handles)))
        {
            return null;
        }

        ulong codeAddress = (ulong)(void*)(delegate*<EfiSystemTable*, bool>)&ExitBootServices;
        void* found = null;

        for (ulong i = 0; i < handleCount && found == null; i++)
        {
            EfiLoadedImage* loadedImage = null;
            if (EfiStatus.IsError(bootServices->HandleProtocol(handles[i], &loadedImageGuid, (void**)&loadedImage)) ||
                loadedImage == null)
            {
                continue;
            }

            ulong imageBase = (ulong)loadedImage->ImageBase;
            if (codeAddress >= imageBase && codeAddress < imageBase + loadedImage->ImageSize)
            {
                found = handles[i];
            }
        }

        bootServices->FreePool(handles);
        return found;
    }
}
