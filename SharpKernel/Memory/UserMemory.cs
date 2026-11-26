namespace SharpKernel.Memory;

/// <summary>
/// Safe user-mode virtual address validation and page-by-page copy helpers.
/// Unifies read/write range validation and CopyIn/CopyOut across ring operations.
/// </summary>
internal static unsafe class UserMemory
{
    /// <summary>Validates that the entire user range is within user space and mapped readable.</summary>
    public static bool IsReadable(PhysicalAddress pml4, VirtualAddress address, ulong byteLength) =>
        IsRangeValid(pml4, address, byteLength, requireWrite: false);

    /// <summary>Validates that the entire user range is within user space and mapped user-writable.</summary>
    public static bool IsWritable(PhysicalAddress pml4, VirtualAddress address, ulong byteLength) =>
        IsRangeValid(pml4, address, byteLength, requireWrite: true);

    /// <summary>Copies <paramref name="byteLength"/> bytes from user virtual memory into a kernel buffer.</summary>
    public static bool CopyFromUser(
        PhysicalAddress pml4,
        VirtualAddress userSource,
        void* kernelDestination,
        ulong byteLength) =>
        CopyPages(pml4, userSource, (byte*)kernelDestination, byteLength, copyToUser: false);

    /// <summary>Copies <paramref name="byteLength"/> bytes from a kernel buffer into writable user virtual memory.</summary>
    public static bool CopyToUser(
        PhysicalAddress pml4,
        VirtualAddress userDestination,
        void* kernelSource,
        ulong byteLength) =>
        CopyPages(pml4, userDestination, (byte*)kernelSource, byteLength, copyToUser: true);

    private static bool IsRangeValid(PhysicalAddress pml4, VirtualAddress address, ulong byteLength, bool requireWrite)
    {
        if (!address.IsInUserRange(byteLength))
        {
            return false;
        }

        ulong requiredFlags = requireWrite ? 6UL : 4UL; // Bit 2 = User, Bit 1 = Write
        ulong end = address.Value + byteLength;
        for (ulong page = address.Value & ~0xFFFUL; page < end; page += PhysicalMemoryAllocator.PageSize)
        {
            if (!PageTables.TryTranslate(pml4, new VirtualAddress(page), out _, out ulong flags) ||
                (flags & requiredFlags) != requiredFlags)
            {
                return false;
            }
        }

        return true;
    }

    private static bool CopyPages(
        PhysicalAddress pml4,
        VirtualAddress userAddress,
        byte* kernelBuffer,
        ulong byteLength,
        bool copyToUser)
    {
        if (byteLength == 0)
        {
            return true;
        }

        if (!userAddress.IsInUserRange(byteLength))
        {
            return false;
        }

        ulong requiredFlags = copyToUser ? 6UL : 4UL;
        ulong offset = 0;

        while (offset < byteLength)
        {
            VirtualAddress currentVa = userAddress + offset;
            if (!PageTables.TryTranslate(pml4, currentVa, out PhysicalAddress phys, out ulong flags) ||
                (flags & requiredFlags) != requiredFlags)
            {
                return false;
            }

            ulong chunk = PhysicalMemoryAllocator.PageSize - (currentVa.Value & 0xFFFUL);
            if (chunk > byteLength - offset)
            {
                chunk = byteLength - offset;
            }

            if (copyToUser)
            {
                MemoryOperations.Copy(phys.ToPointer<byte>(), kernelBuffer + offset, chunk);
            }
            else
            {
                MemoryOperations.Copy(kernelBuffer + offset, phys.ToPointer<byte>(), chunk);
            }

            offset += chunk;
        }

        return true;
    }
}
