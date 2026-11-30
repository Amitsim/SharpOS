// Reference-counted process exit state that outlives the underlying Process struct.
//
// Refs: 1 owned by the Process itself (released in Process.RecordExit) + 1 per open Process handle.

using System.Runtime.InteropServices;
using SharpKernel.Abi;
using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Processes;
using SharpKernel.Memory;
using SharpKernel.Synchronization;

namespace SharpKernel.Processes;

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ProcessReference
{
    public const uint MaxProcesses = 64;
    public const ulong DefaultChildQuota = 2048;
    public const ulong MinChildQuota = 64;

    private Mutex _mutex;
    private WaiterSlot _waiter;

    public ulong Id;
    public ulong ExitCode;
    public ProcessExitKind ExitKind;
    public uint RefCount;
    public uint ChannelsCharged;   // live channels created by this process (kept alive by Channel._chargedTo)

    private MutexScope EnterLock()
    {
        fixed (Mutex* mutex = &_mutex)
        {
            return Mutex.Enter(mutex);
        }
    }

    public static ProcessReference* Create(Process* process)
    {
        if (!KernelHeap.TryAllocateZeroed(out ProcessReference* reference))
        {
            return null;
        }

        reference->Id = process->Id;
        reference->RefCount = 1;
        return reference;
    }

    public void Release()
    {
        fixed (uint* refCountPtr = &RefCount)
        {
            if (Processor.Xadd(refCountPtr, 0xFFFFFFFFu) != 1)
            {
                return;
            }
        }

        fixed (ProcessReference* self = &this)
        {
            KernelHeap.Free(self);
        }
    }

    public void Detach(Process* owner)
    {
        if (owner != null)
        {
            CancelWait(owner);
        }
        Release();
    }

    public void CancelWait(Process* waiter)
    {
        using (EnterLock())
        {
            _waiter.Cancel(waiter);
        }
    }

    public static void Complete(Process* process)
    {
        ProcessReference* reference = process->Reference;
        if (reference == null)
        {
            return;
        }

        process->Reference = null;
        using (reference->EnterLock())
        {
            // Write ExitCode before ExitKind so lock-free HandleInfo readers observe consistent exit state.
            reference->ExitCode = process->ExitCode;
            reference->ExitKind = process->ExitKind == ProcessExitKind.Running
                ? ProcessExitKind.Killed
                : process->ExitKind;
            reference->_waiter.WakeAndClear();
        }

        reference->Release();
    }

    public int ArmOrCheckReady(Process* waiter)
    {
        using (EnterLock())
        {
            if (ExitKind != ProcessExitKind.Running)
            {
                return 1;
            }

            return _waiter.Arm(waiter) ? 0 : (int)KernelResult.Busy;
        }
    }

    // ------------------------------------------------------------ Ring Operations

    public static int Wait(Process* process, ulong slot)
    {
        if (process->WaitSet != 0)
        {
            return (int)KernelResult.Busy;
        }

        if (!process->Handles.TryGet(slot, HandleKind.Process, HandleRights.Wait, out Handle* handle, out KernelResult error))
        {
            return (int)error;
        }

        ProcessReference* reference = handle->AsProcessReference();
        using (reference->EnterLock())
        {
            if (reference->ExitKind != ProcessExitKind.Running)
            {
                return 0;
            }

            if (!reference->_waiter.Arm(process))
            {
                return (int)KernelResult.Busy;
            }

            ulong slotBit = 1UL << (int)slot;
            process->WaitMask = slotBit;
            process->WaitSet = slotBit;
            return 1;
        }
    }

    public static KernelResult Kill(Process* process, ulong slot)
    {
        if (!process->Handles.TryGet(slot, HandleKind.Process, HandleRights.Kill, out Handle* handle, out KernelResult error))
        {
            return error;
        }

        ProcessReference* reference = handle->AsProcessReference();
        using (Locks.Registry.Enter())
        {
            Process* target = Process.FindRegistered(reference->Id);
            if (target == null || reference->ExitKind != ProcessExitKind.Running)
            {
                return KernelResult.Ok;
            }

            if (target == process)
            {
                return KernelResult.Invalid;
            }

            if (target->MainThread != null && target->MainThread->State != ThreadState.Dead)
            {
                KernelConsole.Write("  [kill] proc ");
                KernelConsole.WriteDecimal((uint)process->Id);
                KernelConsole.Write(" killed proc ");
                KernelConsole.WriteDecimal((uint)target->Id);
                KernelConsole.Write("\n");
                Scheduler.Kill(&target->DoneQueue, target->MainThread);
            }
        }

        return KernelResult.Ok;
    }

    public static int Spawn(Process* process, in SubmissionQueueEntry entry)
    {
        if (!process->Handles.IsInitialized)
        {
            return (int)KernelResult.Invalid;
        }

        if (!process->Handles.TryGet(entry.Arg0, HandleRights.Read, out Handle* executableHandle, out KernelResult error))
        {
            return (int)error;
        }

        bool isMemory = executableHandle->IsKind(HandleKind.Memory);
        if (!isMemory && !executableHandle->IsKind(HandleKind.File)) return (int)KernelResult.WrongType;
        if (isMemory && (executableHandle->AsMemory()->IsMmio || executableHandle->AsMemory()->IsSurface))
        {
            return (int)KernelResult.WrongType;
        }

        ulong argBlockLength = entry.Arg2;
        ulong handleCount = entry.Arg4;

        if (argBlockLength == 0 || handleCount > HandleTable.MaxHandles)
        {
            return (int)KernelResult.Invalid;
        }

        if (argBlockLength > 1024)
        {
            return (int)KernelResult.TooBig;
        }

        if (Process.LiveCount >= MaxProcesses)
        {
            return (int)KernelResult.QuotaExceeded;
        }

        ulong childQuota = entry.Arg5 == 0 ? DefaultChildQuota : entry.Arg5;
        if (childQuota < MinChildQuota)
        {
            return (int)KernelResult.Invalid;
        }

        if (childQuota > process->PageQuota || process->ChargedPages > process->PageQuota - childQuota)
        {
            return (int)KernelResult.QuotaExceeded;
        }

        if (!process->Handles.TryAllocateSlot(out int processSlot))
        {
            return (int)KernelResult.Busy;
        }

        byte* argStrings = stackalloc byte[1024];
        uint* argOffsets = stackalloc uint[16];
        var argSource = new VirtualAddress(entry.Arg1);

        if (!UserMemory.IsReadable(process->PageMapAddress, argSource, argBlockLength) ||
            !UserMemory.CopyFromUser(process->PageMapAddress, argSource, argStrings, argBlockLength))
        {
            return (int)KernelResult.Fault;
        }

        if (argStrings[argBlockLength - 1] != 0)
        {
            return (int)KernelResult.Invalid;
        }

        uint argc = 0;
        bool atWordStart = true;
        for (ulong i = 0; i < argBlockLength; i++)
        {
            if (atWordStart)
            {
                if (argc == 16)
                {
                    return (int)KernelResult.TooBig;
                }
                argOffsets[argc++] = (uint)i;
                atWordStart = false;
            }

            if (argStrings[i] == 0)
            {
                atWordStart = true;
            }
        }

        uint* parentSlots = stackalloc uint[64];
        HandleRights* parentMasks = stackalloc HandleRights[64];
        byte* handleKinds = stackalloc byte[64];

        if (handleCount != 0)
        {
            byte* rawHandleBytes = stackalloc byte[64 * 8];
            var rawHandles = (SpawnHandleEntry*)rawHandleBytes;
            var handleListSource = new VirtualAddress(entry.Arg3);
            ulong handleListBytes = handleCount * (ulong)sizeof(SpawnHandleEntry);

            if (!UserMemory.IsReadable(process->PageMapAddress, handleListSource, handleListBytes) ||
                !UserMemory.CopyFromUser(process->PageMapAddress, handleListSource, rawHandles, handleListBytes))
            {
                return (int)KernelResult.Fault;
            }

            for (uint i = 0; i < handleCount; i++)
            {
                uint sourceSlot = rawHandles[i].Slot;
                if (!process->Handles.TryGet(sourceSlot, HandleRights.Transfer, out _, out error))
                {
                    return (int)error;
                }

                // Reject duplicate source slots so a moved handle cannot vanish mid-transfer.
                for (uint j = 0; j < i; j++)
                {
                    if (parentSlots[j] == sourceSlot)
                    {
                        return (int)KernelResult.Invalid;
                    }
                }

                parentSlots[i] = sourceSlot;
                parentMasks[i] = rawHandles[i].RightsMask == 0 ? HandleRights.All : rawHandles[i].RightsMask;
                handleKinds[i] = 3;
            }
        }

        Handle executableCopy = *executableHandle;
        ElfLaunch launch = new()
        {
            ExecutableHandle = &executableCopy,
            ArgumentStrings = argStrings,
            ArgumentOffsets = argOffsets,
            Argc = argc,
            ArgBytes = (uint)argBlockLength,
            HandleKinds = handleKinds,
            HandleCount = (uint)handleCount,
            InputSlot = -1,
            AllowAmbientOpen = false,
            Parent = process,
            ParentSlots = parentSlots,
            ParentMasks = parentMasks,
            Quota = childQuota,
        };

        ulong childId = ElfLoader.Build(in launch, out _, out ProcessReference* childRef, out ElfError loadError);
        if (childId == 0)
        {
            if (childRef != null)
            {
                childRef->Release();
            }

            return loadError switch
            {
                ElfError.OutOfMemory or ElfError.ThreadCreateFailed => (int)KernelResult.OutOfMemory,
                ElfError.FileReadFailed => (int)KernelResult.IoError,
                _ => (int)KernelResult.Invalid,
            };
        }

        process->Handles[processSlot] = Handle.CreateProcess(
            childRef,
            HandleRights.Wait | HandleRights.Kill | HandleRights.Transfer);

        return processSlot;
    }
}
