using SharpKernel.Abi;

namespace SharpOS;

public unsafe struct DmaBuffer
{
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
            return (int)KernelResult.Invalid;
        }

        int rc = VaSpace.CreateAndMap(pageCount, writable: true, out int memHandle, out ulong va, contiguous: true);
        if (rc < 0)
        {
            return rc;
        }

        ulong busPhys = 0;
        rc = Syscall.MapDma(deviceHandle, memHandle, &busPhys, 1);
        if (rc < 0)
        {
            VaSpace.CloseAndRelease(memHandle, va, pageCount, owned: true);
            return rc;
        }

        if ((uint)rc != pageCount || busPhys == 0)
        {
            Syscall.UnmapDma(deviceHandle, memHandle);
            VaSpace.CloseAndRelease(memHandle, va, pageCount, owned: true);
            return (int)KernelResult.DeviceError;
        }

        buffer.MemoryHandle = memHandle;
        buffer.PageCount = pageCount;
        buffer.VirtualAddress = (byte*)va;
        buffer.PhysicalAddress = busPhys;
        return 0;
    }

    public static void Free(int deviceHandle, ref DmaBuffer buffer)
    {
        if (buffer.PageCount == 0) return;

        Syscall.UnmapDma(deviceHandle, buffer.MemoryHandle);
        VaSpace.CloseAndRelease(buffer.MemoryHandle, (ulong)buffer.VirtualAddress, buffer.PageCount, owned: true);

        buffer.MemoryHandle = -1;
        buffer.PageCount = 0;
        buffer.VirtualAddress = null;
        buffer.PhysicalAddress = 0;
    }
}
