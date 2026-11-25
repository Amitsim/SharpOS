using System.Runtime.InteropServices;
using SharpKernel.Abi;
using SharpKernel.Cpu;
using SharpKernel.Devices;
using SharpKernel.Interrupts;
using SharpKernel.Ipc;
using SharpKernel.Memory;
using SharpKernel.Processes;

namespace SharpKernel.Handles;

/// <summary>
/// Fixed-capacity per-process handle table (<see cref="MaxHandles"/> entries).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct HandleTable
{
    public const uint MaxHandles = 64;
    public const uint HandleSize = 56;

    private Handle* _slots;

    public readonly bool IsInitialized => _slots != null;

    public readonly ref Handle this[int slot] => ref _slots[slot];
    public readonly ref Handle this[uint slot] => ref _slots[slot];

    public readonly Handle* GetPointer(int slot) => _slots + slot;
    public readonly Handle* GetPointer(uint slot) => _slots + slot;

    public bool Initialize()
    {
        _slots = KernelHeap.AllocateZeroed<Handle>(MaxHandles);
        return _slots != null;
    }

    public void Dispose()
    {
        if (_slots != null)
        {
            KernelHeap.Free(_slots);
            _slots = null;
        }
    }

    public readonly bool TryGet(ulong slot, out Handle* handle) =>
        TryGet(slot, out handle, out _);

    public readonly bool TryGet(ulong slot, out Handle* handle, out KernelStatus error)
    {
        if (_slots == null || slot >= MaxHandles)
        {
            handle = null;
            error = KernelStatus.BadObject;
            return false;
        }

        Handle* entry = _slots + slot;
        if (entry->IsNone)
        {
            handle = null;
            error = KernelStatus.BadObject;
            return false;
        }

        handle = entry;
        error = KernelStatus.Ok;
        return true;
    }

    public readonly bool TryGet(ulong slot, HandleRights requiredRights, out Handle* handle, out KernelStatus error)
    {
        if (!TryGet(slot, out handle, out error))
        {
            return false;
        }

        if (!handle->HasRights(requiredRights))
        {
            handle = null;
            error = KernelStatus.NoCapability;
            return false;
        }

        return true;
    }

    public readonly bool TryGet(ulong slot, HandleKind expectedKind, out Handle* handle, out KernelStatus error)
    {
        if (!TryGet(slot, out handle, out error))
        {
            return false;
        }

        if (!handle->IsKind(expectedKind))
        {
            handle = null;
            error = KernelStatus.WrongType;
            return false;
        }

        return true;
    }

    public readonly bool TryGet(
        ulong slot,
        HandleKind expectedKind,
        HandleRights requiredRights,
        out Handle* handle,
        out KernelStatus error)
    {
        if (!TryGet(slot, expectedKind, out handle, out error))
        {
            return false;
        }

        if (!handle->HasRights(requiredRights))
        {
            handle = null;
            error = KernelStatus.NoCapability;
            return false;
        }

        return true;
    }

    public readonly bool TryAllocateSlot(out int slot)
    {
        if (_slots != null)
        {
            for (uint i = 0; i < MaxHandles; i++)
            {
                if (_slots[i].IsNone)
                {
                    slot = (int)i;
                    return true;
                }
            }
        }

        slot = -1;
        return false;
    }

    public readonly bool TryAllocatePair(out int slot0, out int slot1)
    {
        slot0 = -1;
        slot1 = -1;
        if (_slots == null)
        {
            return false;
        }

        for (uint i = 0; i < MaxHandles; i++)
        {
            if (!_slots[i].IsNone)
            {
                continue;
            }

            if (slot0 < 0)
            {
                slot0 = (int)i;
            }
            else
            {
                slot1 = (int)i;
                return true;
            }
        }

        slot0 = -1;
        return false;
    }

    public readonly bool ContainsChannel(Channel* channel)
    {
        if (_slots == null)
        {
            return false;
        }

        for (uint i = 0; i < MaxHandles; i++)
        {
            if (_slots[i].IsKind(HandleKind.Channel) && _slots[i].AsChannel() == channel)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Releases all open handles during process teardown without page-by-page unmapping.
    /// </summary>
    public readonly void ReleaseAll(Process* owner)
    {
        if (_slots == null)
        {
            return;
        }

        for (uint i = 0; i < MaxHandles; i++)
        {
            if (!_slots[i].IsNone)
            {
                Release(owner, _slots + i, unmapMemory: false);
            }
        }
    }

    /// <summary>
    /// Releases the underlying kernel object referenced by <paramref name="handle"/> and clears the slot.
    /// Pass <paramref name="owner"/> as <c>null</c> for handles sitting in flight inside a channel message.
    /// </summary>
    public static void Release(Process* owner, Handle* handle, bool unmapMemory)
    {
        Handle copy = *handle;
        *handle = default;

        switch (copy.Kind)
        {
            case HandleKind.Channel:
                Channel.CloseEndpoint(owner, copy.AsChannel(), copy.Side);
                break;

            case HandleKind.Memory:
                MemoryObject* memory = copy.AsMemory();
                if (!copy.MappedAddress.IsNull && owner != null && unmapMemory)
                {
                    memory->UnmapFrom(owner, copy.MappedAddress);
                }
                memory->Release();
                break;

            case HandleKind.Process:
                copy.AsProcessReference()->Detach(owner);
                break;

            case HandleKind.Device:
                DeviceManager.Close(copy.AsDevice());
                break;

            case HandleKind.Irq:
                copy.AsIrq()->CancelWait(owner);
                break;
        }
    }

    /// <summary>
    /// Releases an un-installed handle (for example, after a failed spawn).
    /// </summary>
    public static void Drop(Handle* handle)
    {
        if (!handle->IsNone)
        {
            Release(owner: null, handle, unmapMemory: false);
        }
    }

    /// <summary>
    /// Transfers <paramref name="source"/> into <paramref name="destination"/>, narrowing rights by <paramref name="rightsMask"/>.
    /// Memory and Process handles are copied (refcount incremented); Channel and Device handles are moved.
    /// </summary>
    public static void Transfer(Handle* source, Handle* destination, HandleRights rightsMask)
    {
        *destination = *source with
        {
            Rights = source->Rights & rightsMask,
            MappedAddress = VirtualAddress.Zero,
        };

        switch (source->Kind)
        {
            case HandleKind.Memory:
                Processor.Xadd(&source->AsMemory()->RefCount, 1u);
                break;

            case HandleKind.Process:
                Processor.Xadd(&source->AsProcessReference()->RefCount, 1u);
                break;

            case HandleKind.Channel:
            case HandleKind.Device:
                *source = default;
                break;
        }
    }

    // ------------------------------------------------------------ Ring Operations

    public static KernelStatus Close(Process* process, ulong slot)
    {
        if (!process->Handles.TryGet(slot, out Handle* handle, out KernelStatus error))
        {
            return error;
        }

        Release(process, handle, unmapMemory: true);
        return KernelStatus.Ok;
    }

    public static KernelStatus GetInfo(Process* process, ulong slot, VirtualAddress userInfoAddress)
    {
        if (!process->Handles.TryGet(slot, out Handle* handle, out KernelStatus error))
        {
            return error;
        }

        HandleInfoRecord record = default;
        record.Kind = handle->Kind;
        record.Rights = handle->Rights;

        switch (handle->Kind)
        {
            case HandleKind.File:
                record.Data0 = handle->Size;
                break;

            case HandleKind.Memory:
                MemoryObject* memory = handle->AsMemory();
                record.Data0 = memory->PageCount;
                record.Data1 = memory->SurfaceWidth | (memory->SurfaceHeight << 16);
                break;

            case HandleKind.Channel:
                record.Data0 = handle->Side;
                break;

            case HandleKind.Process:
                ProcessReference* processRef = handle->AsProcessReference();
                record.Data0 = (uint)processRef->ExitKind;
                record.Data1 = (uint)processRef->ExitCode;
                break;

            case HandleKind.Device:
                PciDevice* device = handle->AsDevice();
                record.Data0 = device->Address.Packed;
                record.Data1 = device->ClassCode;
                break;

            case HandleKind.Irq:
                InterruptObject* irq = handle->AsIrq();
                record.Data0 = irq->Vector;
                record.Data1 = irq->PendingCount;
                break;
        }

        return UserMemory.CopyToUser(process->PageMapAddress, userInfoAddress, &record, (ulong)sizeof(HandleInfoRecord))
            ? KernelStatus.Ok
            : KernelStatus.Fault;
    }
}
