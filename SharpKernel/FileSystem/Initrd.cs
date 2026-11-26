using SharpKernel.Abi;
using SharpKernel.Boot;
using SharpKernel.Memory;
using SharpKernel.Processes;

namespace SharpKernel.FileSystem;

/// <summary>UEFI Simple File System Protocol interface.</summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
public unsafe struct EfiSimpleFileSystem
{
    public ulong Revision;
    public delegate* unmanaged<EfiSimpleFileSystem*, EfiFile**, ulong> OpenVolume;
}

/// <summary>UEFI <c>EFI_FILE_PROTOCOL</c> handle interface.</summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
public unsafe struct EfiFile
{
    public ulong Revision;
    public delegate* unmanaged<EfiFile*, EfiFile**, char*, ulong, ulong, ulong> Open;
    public delegate* unmanaged<EfiFile*, ulong> Close;
    public void* Delete;
    public delegate* unmanaged<EfiFile*, ulong*, void*, ulong> Read;
    public void* Write;
    public delegate* unmanaged<EfiFile*, ulong*, ulong> GetPosition;
    public delegate* unmanaged<EfiFile*, ulong, ulong> SetPosition;
}

/// <summary>Read-only in-memory initial RAM disk archive loaded from <c>\initrd.bin</c> via UEFI.</summary>
internal static unsafe class Initrd
{
    public const uint RamGeneration = 0xFFFFFFFFu;

    private static byte* s_image;

    public static bool IsReady { get; private set; }
    public static uint FileCount { get; private set; }
    public static ulong TotalSize { get; private set; }

    /// <summary>Searches UEFI simple file systems for <c>\initrd.bin</c> and loads it into memory.</summary>
    public static bool Load(EfiBootServices* bootServices)
    {
        var guid = new EfiGuid(0x964E5B22, 0x6459, 0x11D2, 0x8E, 0x39, 0x00, 0xA0, 0xC9, 0x69, 0x72, 0x3B);
        ulong handleCount = 0;
        void** handles = null;

        if (EfiStatus.IsError(bootServices->LocateHandleBuffer(EfiLocateSearchType.ByProtocol, &guid, null, &handleCount, &handles)))
        {
            return false;
        }

        bool loaded = false;
        for (ulong i = 0; i < handleCount && !loaded; i++)
        {
            loaded = LoadFromVolume(bootServices, handles[i], &guid);
        }

        bootServices->FreePool(handles);
        return loaded;
    }

    /// <summary>Populates <paramref name="handle"/> as a directory capability referencing the initrd root.</summary>
    public static void InitializeRootHandle(Handle* handle)
    {
        *handle = default;
        handle->Kind = HandleKind.Directory;
        handle->Rights = HandleRights.Read | HandleRights.Lookup | HandleRights.Transfer;
        handle->Generation = RamGeneration;
    }

    /// <summary>Opens a file in the initrd archive by exact name and outputs a read-only file handle.</summary>
    public static bool TryOpenByName(string name, out Handle handle)
    {
        handle = default;

        char* buffer = stackalloc char[64];
        int length = name.Length < 63 ? name.Length : 63;
        for (int i = 0; i < length; i++)
            buffer[i] = name[i];

        int index = FindEntry(buffer, length);
        if (index < 0)
            return false;

        Handle h = default;
        PopulateFileHandle(&h, (uint)index, HandleRights.Read | HandleRights.Transfer);
        handle = h;

        return true;
    }

    /// <summary>Resolves <paramref name="path"/> relative to the initrd root and populates <paramref name="handle"/>.</summary>
    public static KernelResult OpenAt(char* path, int length, Handle* handle, HandleRights allowedRights)
    {
        while (length > 0 && (path[0] == '/' || path[0] == '\\'))
        {
            path++;
            length--;
        }

        if (length == 0)
        {
            InitializeRootHandle(handle);
            handle->Rights &= allowedRights;
            return KernelResult.Ok;
        }

        for (int i = 0; i < length; i++)
        {
            if (path[i] == '/' || path[i] == '\\') return KernelResult.NotFound;
        }

        if ((length == 1 && path[0] == '.') || (length == 2 && path[0] == '.' && path[1] == '.'))
        {
            return KernelResult.Invalid;
        }

        int index = FindEntry(path, length);
        if (index < 0) return KernelResult.NotFound;

        PopulateFileHandle(handle, (uint)index, allowedRights);
        return KernelResult.Ok;
    }

    /// <summary>Copies up to <paramref name="count"/> bytes from an initrd file slice into <paramref name="destination"/>.</summary>
    public static int ReadBytes(uint fileStart, uint fileSize, uint position, byte* destination, uint count)
    {
        if (position >= fileSize || count == 0) return 0;
        if (count > fileSize - position)
            count = fileSize - position;

        MemoryOperations.Copy(destination, s_image + fileStart + position, count);
        return (int)count;
    }

    /// <summary>Reads the next initrd directory entry for <paramref name="handle"/> into <paramref name="record"/>; returns 1 on success or 0 at end.</summary>
    public static int ReadDirectoryEntry(Handle* handle, DirectoryEntryRecord* record)
    {
        uint index = handle->Position;
        if (!IsReady || index >= FileCount) return 0;

        byte* entry = s_image + 16 + index * 64;
        uint nameLength = 0;
        while (nameLength < 55 && entry[nameLength] != 0)
        {
            record->Name[nameLength] = entry[nameLength];
            nameLength++;
        }
        record->Name[nameLength] = 0;

        record->Size = *(uint*)(entry + 60);
        record->Attributes = 0x20;
        record->NameLength = nameLength;
        handle->Position = index + 1;
        return 1;
    }

    private static bool LoadFromVolume(EfiBootServices* bootServices, void* controllerHandle, EfiGuid* protocolGuid)
    {
        EfiSimpleFileSystem* fs = null;
        if (EfiStatus.IsError(bootServices->HandleProtocol(controllerHandle, protocolGuid, (void**)&fs)) || fs == null)
        {
            return false;
        }

        EfiFile* root = null;
        if (EfiStatus.IsError(fs->OpenVolume(fs, &root)) || root == null)
        {
            return false;
        }

        char* fileName = stackalloc char[16];
        string name = "\\initrd.bin";
        for (int i = 0; i < name.Length; i++) fileName[i] = name[i];
        fileName[name.Length] = '\0';

        EfiFile* file = null;
        ulong status = root->Open(root, &file, fileName, 1, 0);
        root->Close(root);
        if (EfiStatus.IsError(status) || file == null) return false;

        ulong size = 0;
        file->SetPosition(file, 0xFFFFFFFFFFFFFFFFUL);
        file->GetPosition(file, &size);
        file->SetPosition(file, 0);

        bool success = false;
        if (size >= 16 && size < (256UL << 20))
        {
            ulong pageCount = (size + 4095) / 4096;
            ulong memoryAddress = 0;
            if (!EfiStatus.IsError(bootServices->AllocatePages(EfiAllocateType.AnyPages, EfiMemoryType.LoaderData, pageCount, &memoryAddress)))
            {
                byte* destination = (byte*)memoryAddress;
                ulong bytesRead = 0;
                success = true;

                while (bytesRead < size)
                {
                    ulong chunk = size - bytesRead;
                    if (chunk > (1UL << 20))
                        chunk = 1UL << 20;

                    if (EfiStatus.IsError(file->Read(file, &chunk, destination + bytesRead)) || chunk == 0)
                    {
                        success = false;
                        break;
                    }

                    bytesRead += chunk;
                }

                if (success && !ParseArchive(destination, size))
                {
                    success = false;
                }

                if (!success)
                {
                    bootServices->FreePages(memoryAddress, pageCount);
                }
            }
        }

        file->Close(file);
        return success;
    }

    private static bool ParseArchive(byte* archive, ulong totalBytes)
    {
        if (*(uint*)archive != 0x44524B53u) 
            return false;

        uint count = *(uint*)(archive + 4);
        if (count == 0 || count > 64 || 16UL + (ulong)count * 64 > totalBytes)
            return false;

        for (uint i = 0; i < count; i++)
        {
            byte* entry = archive + 16 + i * 64;
            uint offset = *(uint*)(entry + 56);
            uint length = *(uint*)(entry + 60);

            if (entry[55] != 0 || offset > totalBytes || length > totalBytes - offset) 
                return false;
        }

        s_image = archive;
        TotalSize = totalBytes;
        FileCount = count;
        IsReady = true;
        return true;
    }

    private static int FindEntry(char* name, int length)
    {
        if (!IsReady || length <= 0 || length > 55) return -1;
        for (uint i = 0; i < FileCount; i++)
        {
            byte* entry = s_image + 16 + i * 64;
            int match = 0;
            while (match < length && entry[match] != 0 && entry[match] == (byte)name[match])
            {
                match++;
            }
           
            if (match == length && entry[match] == 0)
                return (int)i;
        }
        return -1;
    }

    private static void PopulateFileHandle(Handle* handle, uint entryIndex, HandleRights allowedRights)
    {
        byte* entry = s_image + 16 + entryIndex * 64;
        *handle = default;
        handle->Kind = HandleKind.File;
        handle->Rights = allowedRights & (HandleRights.Read | HandleRights.Transfer);
        handle->Generation = RamGeneration;
        handle->Start = *(uint*)(entry + 56);
        handle->Size = *(uint*)(entry + 60);
    }
}
