// Byte source for the ELF loader: an initrd file, or a Memory object a user process filled (e.g. read from fatd).
//
// A Memory image has no byte length, only a page count, so Size is page-rounded. That is safe: the tail is
// zero-filled and every segment is still validated against Size, so a short file just reads zeros.

using SharpKernel.Abi;
using SharpKernel.FileSystem;
using SharpKernel.Memory;

namespace SharpKernel.Processes;

internal unsafe struct ElfImage
{
    private Handle* _file;
    private MemoryObject* _memory;
    public ulong Size;

    public static bool TryCreate(Handle* handle, out ElfImage image)
    {
        image = default;

        if (handle->IsKind(HandleKind.File))
        {
            image._file = handle;
            image.Size = handle->Size;
            return true;
        }

        if (handle->IsKind(HandleKind.Memory))
        {
            MemoryObject* memory = handle->AsMemory();
            if (memory->IsMmio || memory->IsSurface) return false;   // BAR/surface frames are not plain RAM

            image._memory = memory;
            image.Size = (ulong)memory->PageCount * PhysicalMemoryAllocator.PageSize;
            return true;
        }

        return false;
    }

    public bool Read(ulong offset, byte* destination, uint length)
    {
        if (_file != null)
        {
            if (length == 0) return true;
            if (offset > 0x7FFFFFFF) return false;
            if (InitrdFiles.SeekTo(_file, (long)offset, 0) < 0) return false;

            uint done = 0;
            while (done < length)
            {
                int got = InitrdFiles.ReadKernelBuffer(_file, destination + done, length - done);
                if (got <= 0) return false;
                done += (uint)got;
            }
            return true;
        }

        if (offset > Size || length > Size - offset) return false;

        while (length != 0)
        {
            uint inPage = (uint)(offset & 0xFFF);
            uint take = 4096 - inPage;
            if (take > length) take = length;

            // The kernel identity-maps RAM, so a frame address is directly readable.
            MemoryOperations.Copy(destination, (byte*)_memory->Frames[offset >> 12] + inPage, take);
            destination += take;
            offset += take;
            length -= take;
        }
        return true;
    }
}
