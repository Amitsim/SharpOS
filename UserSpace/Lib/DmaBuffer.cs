// Physically-contiguous zeroed memory object mapped into user-space and pinned for bus-mastering PCI devices.

using SharpKernel.Abi;

namespace UserSpace;

public unsafe struct DmaBuffer
{
    public const ulong VirtualAddressBase = KernelMemoryLayout.MapRangeStart + (1UL << 32);
    private static ulong s_virtualOffset;

    public int MemoryHandle;
    public uint PageCount;
    public byte* VirtualAddress;
    public ulong PhysicalAddress;

    public static int Allocate(int deviceHandle, uint pageCount, out DmaBuffer buffer)
    {
        buffer = default;
        buffer.MemoryHandle = -1;

        if (pageCount == 0)
        {
            return (int)KernelStatus.Invalid;
        }

        int memHandle = Syscall.MemoryCreate(pageCount, contiguous: true);
        if (memHandle < 0)
        {
            return memHandle;
        }

        ulong va = VirtualAddressBase + s_virtualOffset;
        int rc = Syscall.MemoryMap(memHandle, va, writable: true);
        if (rc < 0)
        {
            Syscall.Close(memHandle);
            return rc;
        }

        ulong busPhys = 0;
        rc = Syscall.DmaMap(deviceHandle, memHandle, &busPhys, 1);
        if (rc < 0)
        {
            Syscall.Close(memHandle);
            return rc;
        }

        if ((uint)rc != pageCount || busPhys == 0)
        {
            Syscall.DmaUnmap(deviceHandle, memHandle);
            Syscall.Close(memHandle);
            return (int)KernelStatus.DeviceError;
        }

        s_virtualOffset += (ulong)pageCount * 4096;
        buffer.MemoryHandle = memHandle;
        buffer.PageCount = pageCount;
        buffer.VirtualAddress = (byte*)va;
        buffer.PhysicalAddress = busPhys;
        return 0;
    }

    public static void Free(int deviceHandle, ref DmaBuffer buffer)
    {
        if (buffer.PageCount == 0) return;

        Syscall.DmaUnmap(deviceHandle, buffer.MemoryHandle);
        Syscall.Close(buffer.MemoryHandle);

        buffer.MemoryHandle = -1;
        buffer.PageCount = 0;
        buffer.VirtualAddress = null;
        buffer.PhysicalAddress = 0;
    }
}
