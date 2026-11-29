using System.Runtime.InteropServices;
using SharpKernel.Abi;
using SharpKernel.Cpu;
using SharpKernel.Memory;
using SharpKernel.Synchronization;

namespace SharpKernel.Processes;

[StructLayout(LayoutKind.Sequential)]
internal struct ProcessExitRecord
{
    public ulong ProcessId;
    public ulong ExitCode;
    public ProcessExitKind ExitKind;
    private uint _reserved;
}

/// <summary>
/// Kernel representation of a user-space process (address space, handle table, ring, and main thread).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Process
{
    public const ulong DefaultQuotaPages = 16384; // 64 MiB
    private const uint ExitRecordCapacity = 8;    // Power of two

    private static ProcessExitRecord* s_exitRecords;
    private static uint s_nextExitSlot;
    private static ulong s_nextProcessId = 1;

    public static ulong LiveCount { get; private set; }

    public ulong Id;
    public PhysicalAddress PageMapAddress;
    public ulong ChargedPages;
    public Thread* MainThread;
    public PhysicalAddress RingPhysical;
    public uint SubmissionQueueHead;
    public uint CompletionQueueTail;
    public WaitQueue DoneQueue;
    public Process* NextRegistered;
    public HandleTable Handles;
    public ulong WaitMask;               // Armed wait bits; cleared by the waker under DoneQueue.Guard
    public ulong WaitSet;                // Registered waiter slots; owned by the main thread
    public ulong ExitCode;
    public ProcessExitKind ExitKind;
    public ulong PageQuota;
    public bool AllowAmbientOpen;
    internal ProcessReference* Reference;
    public bool IsTrusted;
    public ulong ParentProcessId;
    public ulong ReservedQuotaForParent;

    /// <summary>Returns whether this process is currently waiting on handle <paramref name="slot"/>.</summary>
    public readonly bool IsWaitingOnSlot(ulong slot) => ((WaitSet >> (int)slot) & 1UL) != 0;

    internal static bool InitializeSubsystem()
    {
        if ((ulong)sizeof(Handle) != HandleTable.HandleSize)
        {
            return false;
        }

        s_exitRecords = KernelHeap.AllocateZeroed<ProcessExitRecord>(ExitRecordCapacity);
        return s_exitRecords != null;
    }

    private static bool TryReserveLiveSlot()
    {
        using (Locks.Registry.Enter())
        {
            if (LiveCount >= ProcessReference.MaxProcesses) return false;
            LiveCount++;
            return true;
        }
    }

    /// <summary>Allocates a new process, initializes its handle table, address space, and ring buffers.</summary>
    public static Process* Create()
    {
        if (!TryReserveLiveSlot()) return null;

        if (!KernelHeap.TryAllocateZeroed(out Process* process))
        {
            AdjustLiveCount(delta: -1);
            return null;
        }

        if (!process->Handles.Initialize())
        {
            KernelHeap.Free(process);
            AdjustLiveCount(delta: -1);
            return null;
        }

        process->PageMapAddress = PageTables.CreateAddressSpace();
        if (process->PageMapAddress.IsZero)
        {
            process->Handles.Dispose();
            KernelHeap.Free(process);
            AdjustLiveCount(delta: -1);
            return null;
        }

        process->PageQuota = DefaultQuotaPages;
        process->AllowAmbientOpen = true;
        process->Id = AllocateProcessId();
        process->Reference = ProcessReference.Create(process);

        if (process->Reference == null)
        {
            process->Handles.Dispose();
            PageTables.FreeAddressSpace(process->PageMapAddress);
            KernelHeap.Free(process);
            AdjustLiveCount(delta: -1);
            return null;
        }

        // (live slot already reserved above; Destroy() releases it)
        if (!RingDispatcher.Attach(process))
        {
            process->Destroy();
            return null;
        }

        return process;
    }

    /// <summary>Unregisters the process, frees its address space and handle table, records exit state, and frees the struct.</summary>
    public void Destroy()
    {
        fixed (Process* self = &this)
        {
            RingDispatcher.Unregister(self);

            if (Processor.IsPml4InUse(PageMapAddress.Value))
            {
                Scheduler.Panic("destroying the live address space");
            }

            PageTables.FreeAddressSpace(PageMapAddress);
            Handles.Dispose();
            RecordExit(self);
            KernelHeap.Free(self);
            AdjustLiveCount(delta: -1);
        }
    }

    internal void Wake()
    {
        Thread* main = MainThread;
        if (main != null)
        {
            fixed (WaitQueue* done = &DoneQueue)
            fixed (ulong* mask = &WaitMask)
            {
                Scheduler.WakeClear(done, main, mask);
            }
        }
        else
        {
            WaitMask = 0;
        }
    }

    internal void UnparkAllWaiters()
    {
        ulong set = WaitSet;
        if (set == 0)
        {
            WaitMask = 0;
            return;
        }

        fixed (Process* self = &this)
        {
            for (uint slot = 0; set != 0; slot++, set >>= 1)
            {
                if ((set & 1UL) == 0 || !Handles.TryGet(slot, out Handle* handle))
                {
                    continue;
                }

                switch (handle->Kind)
                {
                    case HandleKind.Process:
                        handle->AsProcessReference()->CancelWait(self);
                        break;

                    case HandleKind.Irq:
                        handle->AsIrq()->CancelWait(self);
                        break;

                    case HandleKind.Channel:
                        handle->AsChannel()->CancelWait(self, handle->Side);
                        break;

                    case HandleKind.Timer:
                        handle->AsTimer()->CancelWait(self);
                        break;
                }
            }
        }

        WaitSet = 0;
        WaitMask = 0;
    }

    internal void RefundQuota(ulong pageCount)
    {
        if (ChargedPages >= pageCount)
        {
            fixed (ulong* chargedPtr = &ChargedPages)
            {
                Processor.Xadd(chargedPtr, 0UL - pageCount);
            }
        }
    }

    /// <summary>
    /// Allocates and maps one zeroed, process-owned 4 KiB page at <paramref name="virtualAddress"/>.
    /// </summary>
    public PhysicalAddress MapNewPage(VirtualAddress virtualAddress, bool writable, bool executable)
    {
        if (ChargedPages + 1 > PageQuota)
        {
            return PhysicalAddress.Zero;
        }

        PhysicalAddress frame = PhysicalMemoryAllocator.AllocatePage();
        if (frame.IsZero)
        {
            return PhysicalAddress.Zero;
        }

        PhysicalMemoryAllocator.ZeroPages(frame, 1);

        UserMappingFlags flags = UserMappingFlags.Owned;
        if (writable) flags |= UserMappingFlags.Write;
        if (executable) flags |= UserMappingFlags.Executable;

        if (PageTables.MapUser(PageMapAddress, virtualAddress, frame, flags) != PageResult.Ok)
        {
            PhysicalMemoryAllocator.Free(frame, 1);
            return PhysicalAddress.Zero;
        }

        fixed (ulong* chargedPtr = &ChargedPages)
        {
            Processor.Xadd(chargedPtr, 1UL);
        }
        return frame;
    }

    /// <summary>
    /// Finds a currently registered process by ID. Caller must hold <see cref="Locks.Registry"/>.
    /// </summary>
    internal static Process* FindRegistered(ulong processId) =>
        RingDispatcher.FindProcess(processId);

    /// <summary>Consumes and returns the recorded exit state for <paramref name="processId"/>, or <see cref="ProcessExitKind.Running"/> if still live.</summary>
    public static ProcessExitKind TakeExitRecord(ulong processId, out ulong exitCode)
    {
        exitCode = 0;
        if (s_exitRecords == null || processId == 0)
        {
            return ProcessExitKind.Running;
        }

        using (Locks.ExitRecords.Enter())
        {
            for (uint i = 0; i < ExitRecordCapacity; i++)
            {
                ProcessExitRecord* record = s_exitRecords + i;
                if (record->ProcessId != processId)
                {
                    continue;
                }

                exitCode = record->ExitCode;
                ProcessExitKind kind = record->ExitKind;
                record->ProcessId = 0;
                return kind;
            }
        }

        return ProcessExitKind.Running;
    }

    private static void RecordExit(Process* process)
    {
        ProcessReference.Complete(process);
        if (s_exitRecords == null)
        {
            return;
        }

        using (Locks.ExitRecords.Enter())
        {
            ProcessExitRecord* record = s_exitRecords + (s_nextExitSlot & (ExitRecordCapacity - 1));
            s_nextExitSlot++;
            record->ProcessId = process->Id;
            record->ExitCode = process->ExitCode;
            record->ExitKind = process->ExitKind == ProcessExitKind.Running ? ProcessExitKind.Killed : process->ExitKind;
        }
    }

    private static ulong AllocateProcessId()
    {
        using (Locks.Registry.Enter())
        {
            return s_nextProcessId++;
        }
    }

    private static void AdjustLiveCount(int delta)
    {
        using (Locks.Registry.Enter())
        {
            if (delta > 0) LiveCount++;
            else LiveCount--;
        }
    }
}
