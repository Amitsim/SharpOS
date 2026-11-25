// Physically-contiguous shared memory surfaces mapped at slot-derived virtual addresses and presented to the screen.

using SharpKernel.Abi;
using SharpKernel.Handles;
using SharpKernel.Memory;
using SharpKernel.Processes;
using SharpKernel.Synchronization;

namespace SharpKernel.Graphics;

internal static unsafe class SurfaceManager
{
    public const ulong BaseVirtualAddress = KernelMemoryLayout.SystemVa + 0x1000000;
    public const ulong SlotStrideBytes = 0x1000000; // 16 MiB window per slot
    private const ulong MaxSurfacePages = 4096;      // 16 MiB max pixel buffer

    public static VirtualAddress GetSlotAddress(uint slot) =>
        new(BaseVirtualAddress + (ulong)slot * SlotStrideBytes);

    public static int Create(Process* process, ulong width, ulong height)
    {
        if (!process->Handles.IsInitialized || width == 0 || height == 0 || width > 4096 || height > 4096)
        {
            return (int)KernelStatus.Invalid;
        }

        ulong pages = (width * height * 4 + 4095) / 4096;
        if (pages > MaxSurfacePages)
        {
            return (int)KernelStatus.TooBig;
        }

        if (!process->Handles.TryAllocateSlot(out int slot))
        {
            return (int)KernelStatus.Busy;
        }

        if (!MemoryObject.TryAllocate(process, pages, contiguous: true, out MemoryObject* obj, out KernelStatus error))
        {
            return (int)error;
        }

        obj->SurfaceWidth = (uint)width;
        obj->SurfaceHeight = (uint)height;

        VirtualAddress surfaceVa = GetSlotAddress((uint)slot);
        if (!obj->MapInto(process, surfaceVa, writable: true))
        {
            obj->Release();
            return (int)KernelStatus.OutOfMemory;
        }

        process->Handles[slot] = Handle.CreateMemory(
            obj,
            HandleRights.Read | HandleRights.Write | HandleRights.Transfer,
            surfaceVa);

        return slot;
    }

    public static KernelStatus Destroy(Process* process, ulong slot)
    {
        if (!process->Handles.TryGet(slot, HandleKind.Memory, out Handle* handle, out KernelStatus error))
        {
            return error;
        }

        if (!handle->AsMemory()->IsSurface)
        {
            return KernelStatus.WrongType;
        }

        HandleTable.Release(process, handle, unmapMemory: true);
        return KernelStatus.Ok;
    }

    public static KernelStatus Present(Process* process, in SubmissionQueueEntry entry)
    {
        if (!process->Handles.TryGet(entry.Arg0, HandleKind.Memory, HandleRights.Read, out Handle* handle, out KernelStatus error))
        {
            return error;
        }

        MemoryObject* surface = handle->AsMemory();
        if (!surface->IsSurface || !surface->IsContiguous)
        {
            return KernelStatus.WrongType;
        }

        ulong sx = (uint)entry.Arg1;
        ulong sy = entry.Arg1 >> 32;
        ulong w  = (uint)entry.Arg2;
        ulong h  = entry.Arg2 >> 32;
        ulong dx = (uint)entry.Arg3;
        ulong dy = entry.Arg3 >> 32;

        if (sx > surface->SurfaceWidth ||
            sy > surface->SurfaceHeight ||
            w > surface->SurfaceWidth - sx ||
            h > surface->SurfaceHeight - sy)
        {
            return KernelStatus.OutOfRange;
        }

        ulong screenW = FramebufferConsole.Width;
        ulong screenH = FramebufferConsole.Height;
        if (dx >= screenW || dy >= screenH || w == 0 || h == 0)
        {
            return KernelStatus.Ok;
        }

        if (w > screenW - dx) w = screenW - dx;
        if (h > screenH - dy) h = screenH - dy;

        uint* sourcePixels = (uint*)(surface->Frames[0] + sy * surface->SurfaceWidth * 4 + sx * 4);
        FramebufferConsole.Blit((int)dx, (int)dy, (int)w, (int)h, sourcePixels, surface->SurfaceWidth);
        return KernelStatus.Ok;
    }
}
