// Reference-counted physical memory objects for shared memory, DMA buffers, BAR mappings, and surfaces.
//
// Creating an object charges its page count against the creator's Process.PageQuota; releasing the
// final reference frees the frames and refunds the creator (if still alive).

using System.Runtime.InteropServices;
using SharpKernel.Abi;
using SharpKernel.Cpu;
using SharpKernel.Devices;
using SharpKernel.Processes;
using SharpKernel.Synchronization;

namespace SharpKernel.Memory;

/// <summary>Reference-counted physical frame collection used for shared memory, DMA buffers, BAR mappings, and surfaces.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct MemoryObject
{
    public const ulong MaxPagesPerObject = 8192; // 32 MiB

    public ulong* Frames;
    public uint PageCount;
    public uint RefCount;
    public uint SurfaceWidth;
    public uint SurfaceHeight;
    public bool IsContiguous;
    public bool IsMmio;           // Device BAR frames: never returned to PMM, not charged to quota
    public ulong OwnerProcessId;
    internal PciDevice* OwnerDevice;

    public readonly bool IsSurface => SurfaceWidth != 0;

    /// <summary>
    /// Allocates physical frames and charges <paramref name="pageCount"/> to <paramref name="creator"/>'s quota.
    /// </summary>
    public static bool TryAllocate(
        Process* creator,
        ulong pageCount,
        bool contiguous,
        out MemoryObject* memoryObject,
        out KernelResult error)
    {
        memoryObject = null;
        if (pageCount == 0)
        {
            error = KernelResult.Invalid;
            return false;
        }

        if (pageCount > MaxPagesPerObject)
        {
            error = KernelResult.TooBig;
            return false;
        }

        if (creator->ChargedPages + pageCount > creator->PageQuota)
        {
            error = KernelResult.QuotaExceeded;
            return false;
        }

        if (!KernelHeap.TryAllocateZeroed(out MemoryObject* obj))
        {
            error = KernelResult.OutOfMemory;
            return false;
        }

        if (!KernelHeap.TryAllocate(pageCount, out obj->Frames))
        {
            KernelHeap.Free(obj);
            error = KernelResult.OutOfMemory;
            return false;
        }

        if (contiguous)
        {
            PhysicalAddress baseFrame = PhysicalMemoryAllocator.AllocateContiguousPages(pageCount);
            if (baseFrame.IsZero)
            {
                KernelHeap.Free(obj->Frames);
                KernelHeap.Free(obj);
                error = KernelResult.OutOfMemory;
                return false;
            }

            PhysicalMemoryAllocator.ZeroPages(baseFrame, pageCount);
            for (ulong i = 0; i < pageCount; i++)
            {
                obj->Frames[i] = (baseFrame + i * PhysicalMemoryAllocator.PageSize).Value;
            }

            obj->IsContiguous = true;
        }
        else
        {
            for (ulong i = 0; i < pageCount; i++)
            {
                PhysicalAddress frame = PhysicalMemoryAllocator.AllocatePage();
                if (frame.IsZero)
                {
                    for (ulong j = 0; j < i; j++)
                    {
                        PhysicalMemoryAllocator.Free(new PhysicalAddress(obj->Frames[j]), 1);
                    }

                    KernelHeap.Free(obj->Frames);
                    KernelHeap.Free(obj);
                    error = KernelResult.OutOfMemory;
                    return false;
                }

                PhysicalMemoryAllocator.ZeroPages(frame, 1);
                obj->Frames[i] = frame.Value;
            }
        }

        obj->PageCount = (uint)pageCount;
        obj->RefCount = 1;
        obj->OwnerProcessId = creator->Id;
        Processor.Xadd(&creator->ChargedPages, pageCount);

        memoryObject = obj;
        error = KernelResult.Ok;
        return true;
    }

    /// <summary>
    /// Decrements the reference count; on the last reference, frees physical frames and refunds quota.
    /// </summary>
    public void Release()
    {
        fixed (uint* refCountPtr = &RefCount)
        {
            if (Processor.Xadd(refCountPtr, 0xFFFFFFFFu) != 1)
            {
                return;
            }
        }

        if (IsMmio)
        {
            PciDevice* device = OwnerDevice;
            KernelHeap.Free(Frames);
            fixed (MemoryObject* self = &this)
            {
                KernelHeap.Free(self);
            }

            PciDevices.ReleaseBarReference(device);
            return;
        }

        if (IsContiguous)
        {
            PhysicalMemoryAllocator.Free(new PhysicalAddress(Frames[0]), PageCount);
        }
        else
        {
            for (uint i = 0; i < PageCount; i++)
            {
                PhysicalMemoryAllocator.Free(new PhysicalAddress(Frames[i]), 1);
            }
        }

        using (Locks.Registry.Enter())
        {
            Process* owner = Process.FindRegistered(OwnerProcessId);
            if (owner != null)
            {
                owner->RefundQuota(PageCount);
            }
        }

        KernelHeap.Free(Frames);
        fixed (MemoryObject* self = &this)
        {
            KernelHeap.Free(self);
        }
    }

    /// <summary>
    /// Maps every non-hole frame into <paramref name="process"/> starting at <paramref name="baseAddress"/>.
    /// Rolls back all partial mappings on failure.
    /// </summary>
    public bool MapInto(Process* process, VirtualAddress baseAddress, bool writable)
    {
        UserMappingFlags flags = writable ? UserMappingFlags.Write : UserMappingFlags.None;
        if (IsMmio)
        {
            flags |= UserMappingFlags.Uncached;
        }

        for (ulong i = 0; i < PageCount; i++)
        {
            if (Frames[i] == 0)
            {
                continue; // Unmappable hole (e.g., hidden MSI-X table/PBA page)
            }

            VirtualAddress pageVa = baseAddress + i * PhysicalMemoryAllocator.PageSize;
            if (PageTables.MapUser(process->PageMapAddress, pageVa, new PhysicalAddress(Frames[i]), flags) == PageResult.Ok)
            {
                continue;
            }

            for (ulong j = 0; j < i; j++)
            {
                PageTables.Unmap(process->PageMapAddress, baseAddress + j * PhysicalMemoryAllocator.PageSize);
            }

            return false;
        }

        return true;
    }

    /// <summary>Unmaps all pages of this object from <paramref name="process"/> starting at <paramref name="baseAddress"/>.</summary>
    public void UnmapFrom(Process* process, VirtualAddress baseAddress)
    {
        for (ulong i = 0; i < PageCount; i++)
        {
            PageTables.Unmap(process->PageMapAddress, baseAddress + i * PhysicalMemoryAllocator.PageSize);
        }
    }

    // ------------------------------------------------------------ Ring Operations

    /// <summary>Allocates a new memory object and installs a handle in <paramref name="process"/>.</summary>
    public static int Create(Process* process, ulong pageCount, ulong flags)
    {
        if (!process->Handles.IsInitialized || flags > 1)
        {
            return (int)KernelResult.Invalid;
        }

        if (!process->Handles.TryAllocateSlot(out int slot))
        {
            return (int)KernelResult.Busy;
        }

        if (!TryAllocate(process, pageCount, contiguous: (flags & 1) != 0, out MemoryObject* obj, out KernelResult error))
        {
            return (int)error;
        }

        process->Handles[slot] = Handle.CreateMemory(
            obj,
            HandleRights.Read | HandleRights.Write | HandleRights.Transfer);

        return slot;
    }

    /// <summary>Maps a memory handle into the user address space of <paramref name="process"/> at <paramref name="address"/>.</summary>
    public static KernelResult Map(Process* process, ulong slot, VirtualAddress address, ulong flags)
    {
        if (!process->Handles.TryGet(slot, HandleKind.Memory, out Handle* handle, out KernelResult error))
        {
            return error;
        }

        if (flags > 1)
        {
            return KernelResult.Invalid;
        }

        bool writable = flags == 1;
        HandleRights required = writable ? (HandleRights.Read | HandleRights.Write) : HandleRights.Read;
        if (!handle->HasRights(required))
        {
            return KernelResult.NoCapability;
        }

        if (!handle->MappedAddress.IsZero)
        {
            return KernelResult.Busy; // One active mapping per handle
        }

        MemoryObject* obj = handle->AsMemory();
        ulong byteLength = (ulong)obj->PageCount * PhysicalMemoryAllocator.PageSize;

        if (!address.IsPageAligned ||
            address.Value < MemoryLayout.MapRangeStart ||
            address.Value >= MemoryLayout.MapRangeEnd ||
            byteLength > MemoryLayout.MapRangeEnd - address.Value)
        {
            return KernelResult.OutOfRange;
        }

        for (ulong va = address.Value; va < address.Value + byteLength; va += PhysicalMemoryAllocator.PageSize)
        {
            if (PageTables.IsMapped(process->PageMapAddress, new VirtualAddress(va)))
            {
                return KernelResult.Busy;
            }
        }

        if (!obj->MapInto(process, address, writable))
        {
            return KernelResult.OutOfMemory;
        }

        handle->MappedAddress = address;
        return KernelResult.Ok;
    }

    /// <summary>Unmaps a previously mapped memory handle from <paramref name="process"/>.</summary>
    public static KernelResult Unmap(Process* process, ulong slot)
    {
        if (!process->Handles.TryGet(slot, HandleKind.Memory, out Handle* handle, out KernelResult error))
        {
            return error;
        }

        if (handle->MappedAddress.IsZero)
        {
            return KernelResult.Invalid;
        }

        handle->AsMemory()->UnmapFrom(process, handle->MappedAddress);
        handle->MappedAddress = VirtualAddress.Zero;
        return KernelResult.Ok;
    }
}
