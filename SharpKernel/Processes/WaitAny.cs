using SharpKernel.Abi;
using SharpKernel.Processes;

namespace SharpKernel.Processes;

/// <summary>
/// Implements <see cref="RingOperation.WaitAny"/> across Channel, Process, and Irq handles.
/// </summary>
internal static unsafe class WaitAny
{
    public static int Wait(Process* process, ulong handleMask)
    {
        if (!process->Handles.IsInitialized || handleMask == 0)
        {
            return (int)KernelResult.Invalid;
        }

        if (process->WaitSet != 0)
        {
            return (int)KernelResult.Busy;
        }

        // Validate every handle bit before registering any waiter so errors leave zero side effects.
        for (uint slot = 0; slot < HandleTable.MaxHandles; slot++)
        {
            if (((handleMask >> (int)slot) & 1UL) == 0)
            {
                continue;
            }

            if (!process->Handles.TryGet(slot, out Handle* handle, out KernelResult lookupError))
            {
                return (int)lookupError;
            }

            KernelResult validation = ValidateWaitable(handle);
            if (validation != KernelResult.Ok)
            {
                return (int)validation;
            }
        }

        process->WaitMask = handleMask; // Armed before any object lock registers our waiter pointer

        for (uint slot = 0; slot < HandleTable.MaxHandles; slot++)
        {
            if (((handleMask >> (int)slot) & 1UL) == 0)
            {
                continue;
            }

            process->Handles.TryGet(slot, out Handle* handle);
            int status = ArmOrCheckReady(process, handle);
            if (status != 0)
            {
                process->WaitMask = 0;
                process->UnparkAllWaiters();
                return status < 0 ? status : (int)slot;
            }

            process->WaitSet |= 1UL << (int)slot;
        }

        return MemoryLayout.WaitAnyParked;
    }

    private static KernelResult ValidateWaitable(Handle* handle) => handle->Kind switch
    {
        HandleKind.Channel => handle->HasRights(HandleRights.Receive) ? KernelResult.Ok : KernelResult.NoCapability,
        HandleKind.Process => handle->HasRights(HandleRights.Wait) ? KernelResult.Ok : KernelResult.NoCapability,
        HandleKind.Irq => handle->HasRights(HandleRights.Wait) ? KernelResult.Ok : KernelResult.NoCapability,
        HandleKind.Timer => handle->HasRights(HandleRights.Wait) ? KernelResult.Ok : KernelResult.NoCapability,
        _ => KernelResult.WrongType,
    };

    private static int ArmOrCheckReady(Process* process, Handle* handle) => handle->Kind switch
    {
        HandleKind.Channel => handle->AsChannel()->ArmOrCheckReady(process, handle->Side),
        HandleKind.Process => handle->AsProcessReference()->ArmOrCheckReady(process),
        HandleKind.Irq => handle->AsIrq()->ArmOrCheckReady(process, handle->Generation),
        HandleKind.Timer => handle->AsTimer()->ArmOrCheckReady(process, handle->Generation),
        _ => (int)KernelResult.WrongType,
    };
}
