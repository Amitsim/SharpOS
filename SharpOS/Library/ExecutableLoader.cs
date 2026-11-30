// Loads an ELF executable from a FileSystemClient into an unmapped MemoryObject handle for SpawnProcess.

using SharpKernel.Abi;

namespace SharpOS;

public static unsafe class ExecutableLoader
{
    public const ulong MaxImageBytes = 16UL << 20;

    public static KernelResult LoadFromFileSystem(ref FileSystemClient fileSystem, byte* path, out int memoryHandle)
    {
        memoryHandle = -1;

        int node = fileSystem.OpenPath(path, out ulong size, out uint attributes);
        if (node < 0) return (KernelResult)node;

        if ((attributes & (uint)FileAttributes.Directory) != 0 || size == 0)
        {
            fileSystem.CloseNode((uint)node);
            return KernelResult.Invalid;
        }
        if (size > MaxImageBytes)
        {
            fileSystem.CloseNode((uint)node);
            return KernelResult.TooBig;
        }

        uint pages = (uint)((size + 4095) / 4096);
        int mapResult = VaSpace.CreateAndMap(pages, writable: true, out int handle, out ulong virtualAddress);
        if (mapResult < 0)
        {
            fileSystem.CloseNode((uint)node);
            return (KernelResult)mapResult;
        }

        int bytesRead = fileSystem.Read((uint)node, 0, (byte*)virtualAddress, (uint)size);
        fileSystem.CloseNode((uint)node);

        Syscall.UnmapMemory(handle);
        VaSpace.Release(virtualAddress, pages);

        if (bytesRead != (int)size)
        {
            Syscall.Close(handle);
            return bytesRead < 0 ? (KernelResult)bytesRead : KernelResult.IoError;
        }

        memoryHandle = handle;
        return KernelResult.Ok;
    }
}
