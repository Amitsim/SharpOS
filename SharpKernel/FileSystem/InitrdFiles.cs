using SharpKernel.Abi;
using SharpKernel.Processes;
using SharpKernel.Memory;

namespace SharpKernel.FileSystem;

internal static unsafe class InitrdFiles
{
    public const uint MaxReadChunkBytes = 65536;
    public const uint BufferChunkBytes = 4096;
    public const uint MaxPathLength = 255;

    public static int ReadKernelBuffer(Handle* handle, byte* destination, uint count)
    {
        if (handle->Generation != Initrd.RamGeneration)
        {
            return (int)KernelResult.BadObject;
        }

        int bytesRead = Initrd.ReadBytes(handle->Start, handle->Size, handle->Position, destination, count);
        if (bytesRead > 0)
        {
            handle->Position += (uint)bytesRead;
        }
        return bytesRead;
    }

    public static int SeekTo(Handle* handle, long offset, ulong whence)
    {
        long basePosition = whence switch
        {
            0 => 0,
            1 => handle->Position,
            2 => handle->Size,
            _ => -1,
        };

        if (basePosition < 0 || offset < -basePosition || offset > (long)handle->Size - basePosition)
        {
            return (int)KernelResult.OutOfRange;
        }

        long newPos = basePosition + offset;
        if (newPos > 0x7FFFFFFF)
        {
            return (int)KernelResult.OutOfRange;
        }

        handle->Position = (uint)newPos;
        return (int)newPos;
    }

    public static int OpenAt(Process* process, ulong dirSlot, VirtualAddress pathAddress, ulong length, ulong flags)
    {
        if (!process->Handles.TryGet(dirSlot, HandleKind.Directory, HandleRights.Lookup, out Handle* dirHandle, out KernelResult error))
        {
            return (int)error;
        }

        if (dirHandle->Generation != Initrd.RamGeneration) return (int)KernelResult.BadObject;
        if (!process->Handles.IsInitialized || flags > 1) return (int)KernelResult.Invalid;
        if (length > MaxPathLength) return (int)KernelResult.TooBig;

        if (length != 0 && !UserMemory.IsReadable(process->PageMapAddress, pathAddress, length))
        {
            return (int)KernelResult.Fault;
        }

        if (!process->Handles.TryAllocateSlot(out int slot))
        {
            return (int)KernelResult.Busy;
        }

        byte* rawPath = stackalloc byte[256];
        char* sanitizedPath = stackalloc char[256];

        if (length != 0 && !UserMemory.CopyFromUser(process->PageMapAddress, pathAddress, rawPath, length))
        {
            return (int)KernelResult.Fault;
        }

        for (ulong i = 0; i < length; i++)
        {
            sanitizedPath[i] = (rawPath[i] >= 32 && rawPath[i] < 127) ? (char)rawPath[i] : '?';
        }

        HandleRights allowed = (flags & 1) != 0 ? (dirHandle->Rights & ~HandleRights.Write) : dirHandle->Rights;
        KernelResult status = Initrd.OpenAt(sanitizedPath, (int)length, process->Handles.GetPointer(slot), allowed);

        return status == KernelResult.Ok ? slot : (int)status;
    }

    public static int Read(Process* process, ulong slot, VirtualAddress destinationAddress, ulong count)
    {
        if (!process->Handles.TryGet(slot, HandleKind.File, HandleRights.Read, out Handle* handle, out KernelResult error))
        {
            return (int)error;
        }

        if (count > MaxReadChunkBytes) count = MaxReadChunkBytes;
        if (count == 0) return 0;

        if (!UserMemory.IsWritable(process->PageMapAddress, destinationAddress, count))
        {
            return (int)KernelResult.Fault;
        }

        if (!KernelHeap.TryAllocate(BufferChunkBytes, out byte* buffer))
        {
            return (int)KernelResult.OutOfMemory;
        }

        uint completed = 0;
        int result = 0;

        while (completed < count)
        {
            uint request = (uint)count - completed;
            if (request > BufferChunkBytes) request = BufferChunkBytes;

            int read = ReadKernelBuffer(handle, buffer, request);
            if (read < 0) { result = read; break; }
            if (read == 0) break;

            if (!UserMemory.CopyToUser(process->PageMapAddress, destinationAddress + completed, buffer, (ulong)read))
            {
                handle->Position -= (uint)read;
                result = (int)KernelResult.Fault;
                break;
            }

            completed += (uint)read;
        }

        KernelHeap.Free(buffer);
        return completed > 0 ? (int)completed : result;
    }

    public static int Seek(Process* process, ulong slot, long offset, ulong whence)
    {
        if (!process->Handles.TryGet(slot, HandleKind.File, out Handle* handle, out KernelResult error))
        {
            return (int)error;
        }

        return SeekTo(handle, offset, whence);
    }

    public static int ReadDirectory(Process* process, ulong slot, VirtualAddress destinationAddress)
    {
        if (!process->Handles.TryGet(slot, HandleKind.Directory, HandleRights.Read, out Handle* handle, out KernelResult error))
        {
            return (int)error;
        }

        if (handle->Generation != Initrd.RamGeneration) return (int)KernelResult.BadObject;

        if (!UserMemory.IsWritable(process->PageMapAddress, destinationAddress, (ulong)sizeof(DirectoryEntryRecord)))
        {
            return (int)KernelResult.Fault;
        }

        DirectoryEntryRecord record = default;
        int status = Initrd.ReadDirectoryEntry(handle, &record);
        if (status <= 0) return status;

        return UserMemory.CopyToUser(process->PageMapAddress, destinationAddress, &record, (ulong)sizeof(DirectoryEntryRecord))
            ? 1
            : (int)KernelResult.Fault;
    }
}
