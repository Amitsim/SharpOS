// Per-process submission and completion rings and doorbell dispatch.
// Handlers run on the calling thread under Locks.Registry.

using SharpKernel.Abi;
using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Devices;
using SharpKernel.FileSystem;
using SharpKernel.Processes;
using SharpKernel.Memory;
using SharpKernel.Synchronization;

namespace SharpKernel.Processes;

internal static unsafe class RingDispatcher
{
    private const uint SubmissionQueueEntries = 64;
    private const uint CompletionQueueEntries = 128;
    private const ulong CompletionQueueOffset = 0x100;
    private const ulong SubmissionQueueOffset = 0x1000;
    private const ulong MaxConsoleWriteLength = 4096;

    private const uint ActionNone = 0;
    private const uint ActionSleep = 1;
    private const uint ActionExit = 2;

    private static ulong* s_stats; // [0] doorbells, [1] operations
    private static PhysicalAddress s_sharedStubPage;
    private static Process* s_registeredHead;

    public static ulong TotalDoorbells => s_stats != null ? s_stats[0] : 0;
    public static ulong TotalOperations => s_stats != null ? s_stats[1] : 0;

    public static bool Initialize()
    {
        s_stats = KernelHeap.AllocateZeroed<ulong>(2);
        if (s_stats == null) return false;

        PhysicalAddress stub = PhysicalMemoryAllocator.AllocatePage();
        if (stub.IsZero) return false;
        PhysicalMemoryAllocator.ZeroPages(stub, 1);

        byte* p = stub.ToPointer<byte>();
        Processor.EmitBytes(p, "0F05 C3");             // syscall ; ret
        Processor.EmitBytes(p + 0x10, "89F8 0F05 C3"); // mov eax,edi ; syscall ; ret
        Processor.EmitBytes(p + 0x20, "C3");           // ret (CompilerBarrier stub)

        s_sharedStubPage = stub;
        return SystemInfoPage.Initialize();
    }

    public static bool Attach(Process* process)
    {
        PhysicalAddress ringPages = PhysicalMemoryAllocator.AllocateContiguousPages(2);
        if (ringPages.IsZero) return false;
        PhysicalMemoryAllocator.ZeroPages(ringPages, 2);

        if (PageTables.MapUser(process->PageMapAddress, new VirtualAddress(MemoryLayout.RingVa), ringPages, UserMappingFlags.Write | UserMappingFlags.Owned) != PageResult.Ok)
        {
            PhysicalMemoryAllocator.Free(ringPages, 2);
            return false;
        }

        if (PageTables.MapUser(process->PageMapAddress, new VirtualAddress(MemoryLayout.RingVa + 0x1000), ringPages + 0x1000, UserMappingFlags.Write | UserMappingFlags.Owned) != PageResult.Ok)
        {
            PhysicalMemoryAllocator.Free(ringPages + 0x1000, 1);
            return false;
        }

        if (PageTables.MapUser(process->PageMapAddress, new VirtualAddress(MemoryLayout.StubVa), s_sharedStubPage, UserMappingFlags.Executable) != PageResult.Ok)
        {
            return false;
        }

        if (PageTables.MapUser(process->PageMapAddress, new VirtualAddress(MemoryLayout.InfoVa), SystemInfoPage.PhysicalFrame, UserMappingFlags.None) != PageResult.Ok)
        {
            return false;
        }

        process->RingPhysical = ringPages;
        ringPages.ToPointer<RingHeader>()->Flags = RingFlags.NeedsWakeup;

        using (Locks.Registry.Enter())
        {
            process->NextRegistered = s_registeredHead;
            s_registeredHead = process;
        }

        return true;
    }

    public static void Unregister(Process* process)
    {
        using (Locks.Registry.Enter())
        {
            if (s_registeredHead == process)
            {
                s_registeredHead = process->NextRegistered;
            }
            else
            {
                for (Process* q = s_registeredHead; q != null; q = q->NextRegistered)
                {
                    if (q->NextRegistered == process)
                    {
                        q->NextRegistered = process->NextRegistered;
                        break;
                    }
                }
            }
            process->NextRegistered = null;
        }

        process->WaitSet = 0;
        process->WaitMask = 0;
        process->Handles.ReleaseAll(process);

        if (process->ReservedQuotaForParent != 0)
        {
            using (Locks.Registry.Enter())
            {
                Process* parent = FindProcess(process->ParentProcessId);
                if (parent != null)
                {
                    parent->RefundQuota(process->ReservedQuotaForParent);
                }
            }
            process->ReservedQuotaForParent = 0;
        }
    }

    public static Process* FindProcess(ulong processId)
    {
        for (Process* p = s_registeredHead; p != null; p = p->NextRegistered)
        {
            if (p->Id == processId) return p;
        }
        return null;
    }

    public static Process* HolderOf(Channel* channel)
    {
        for (Process* p = s_registeredHead; p != null; p = p->NextRegistered)
        {
            if (p->Handles.ContainsChannel(channel)) return p;
        }
        return null;
    }

    public static ulong RingDoorbell(bool wait)
    {
        Thread* currentThread = Scheduler.Current;
        Process* process = currentThread->Process;
        if (process == null || process->RingPhysical.IsZero) return 0xFFFFFFFFFFFFFFFFUL;

        RingHeader* ringHeader = process->RingPhysical.ToPointer<RingHeader>();
        if (process->SubmissionQueueHead == ringHeader->SubmissionQueueTail) return 0; // Nothing queued

        if (!Scheduler.BeginKernelOperation(currentThread))
        {
            while (true) Scheduler.Yield();
        }

        uint action = ActionNone;
        ulong sleepTicks = 0;
        bool selfKill = currentThread->KillPending != 0;
        bool shouldPark = false;

        if (!selfKill)
        {
            Processor.Xadd(s_stats, 1UL);
            uint tail = ringHeader->SubmissionQueueTail;
            uint cqHead = ringHeader->CompletionQueueHead;

            if (tail - process->SubmissionQueueHead > SubmissionQueueEntries)
            {
                KernelConsole.Write("  [ring] proc ");
                KernelConsole.WriteDecimal((uint)process->Id);
                KernelConsole.Write(": corrupt SqTail, killed\n");
                selfKill = true;
            }
            else
            {
                RunBatch(process, tail, cqHead, &action, &sleepTicks);
                ringHeader->SubmissionQueueHead = process->SubmissionQueueHead;
                ringHeader->CompletionQueueTail = process->CompletionQueueTail;
            }
        }

        if (process->WaitSet != 0)
        {
            if (wait && action == ActionNone && !selfKill && currentThread->KillPending == 0 && process->WaitMask != 0)
            {
                shouldPark = Scheduler.ParkIf(&process->DoneQueue, &process->WaitMask);
            }

            if (shouldPark)
            {
                Scheduler.Yield();
            }

            process->UnparkAllWaiters();
        }

        if (action == ActionExit || selfKill)
        {
            Scheduler.Exit();
        }

        if (Scheduler.EndKernelOperation(currentThread))
        {
            while (true) Scheduler.Yield();
        }

        if (action == ActionSleep)
        {
            Scheduler.Sleep((uint)sleepTicks);
        }

        return 0;
    }

    private static void RunBatch(Process* process, uint tail, uint cqHead, uint* action, ulong* sleepTicks)
    {
        SubmissionQueueEntry sqe = default;
        CompletionQueueEntry cqe = default;

        byte* ringBase = process->RingPhysical.ToPointer<byte>();

        while (process->SubmissionQueueHead != tail)
        {
            if (process->CompletionQueueTail - cqHead >= CompletionQueueEntries) break;

            ulong sqeOffset = SubmissionQueueOffset + (ulong)(process->SubmissionQueueHead & (SubmissionQueueEntries - 1)) * 64;
            MemoryOperations.Copy(&sqe, ringBase + sqeOffset, (ulong)sizeof(SubmissionQueueEntry));
            process->SubmissionQueueHead++;

            int result = Execute(process, in sqe, action, sleepTicks);
            Processor.Xadd(s_stats + 1, 1UL);

            if (result < 0)
            {
                KernelConsole.Write("  [ring] proc ");
                KernelConsole.WriteDecimal((uint)process->Id);
                KernelConsole.Write(" ud ");
                KernelConsole.WriteDecimal((uint)sqe.UserData);
                KernelConsole.Write(" op ");
                KernelConsole.WriteDecimal((uint)sqe.Op);
                KernelConsole.Write(" rejected: ");
                KernelConsole.WriteLine(((KernelResult)result).GetDescription());
            }

            cqe.UserData = sqe.UserData;
            cqe.Result = result;
            cqe.Flags = 0;

            ulong cqeOffset = CompletionQueueOffset + (ulong)(process->CompletionQueueTail & (CompletionQueueEntries - 1)) * 16;
            MemoryOperations.Copy(ringBase + cqeOffset, &cqe, (ulong)sizeof(CompletionQueueEntry));
            process->CompletionQueueTail++;

            if (*action == ActionExit || process->WaitSet != 0) break;
        }
    }

    private static int Execute(Process* process, in SubmissionQueueEntry sqe, uint* action, ulong* sleepTicks)
    {
        if (sqe.Flags != 0) return (int)KernelResult.Invalid;

        return sqe.Op switch
        {
            RingOperation.Nop => 0,
            RingOperation.Write => WriteConsole(process, new VirtualAddress(sqe.Arg0), sqe.Arg1),
            RingOperation.Yield => 0,
            RingOperation.Exit => HandleExit(process, sqe.Arg0, action),
            RingOperation.Sleep => HandleSleep(sqe.Arg0, action, sleepTicks),
            RingOperation.WaitForChannel => Channel.Wait(process, sqe.Arg0),
            RingOperation.CreateSurface => Surfaces.Create(process, sqe.Arg0, sqe.Arg1),
            RingOperation.DestroySurface => (int)Surfaces.Destroy(process, sqe.Arg0),
            RingOperation.PresentSurface => (int)Surfaces.Present(process, in sqe),
            RingOperation.Read => InitrdFiles.Read(process, sqe.Arg0, new VirtualAddress(sqe.Arg1), sqe.Arg2),
            RingOperation.Seek => InitrdFiles.Seek(process, sqe.Arg0, (long)sqe.Arg1, sqe.Arg2),
            RingOperation.Close => (int)HandleTable.Close(process, sqe.Arg0),
            RingOperation.ReadDirectory => InitrdFiles.ReadDirectory(process, sqe.Arg0, new VirtualAddress(sqe.Arg1)),
            RingOperation.OpenAt => InitrdFiles.OpenAt(process, sqe.Arg0, new VirtualAddress(sqe.Arg1), sqe.Arg2, sqe.Arg3),
            RingOperation.SendChannel => (int)Channel.Send(process, in sqe),
            RingOperation.ReceiveChannel => Channel.Receive(process, sqe.Arg0, new VirtualAddress(sqe.Arg1)),
            RingOperation.CreateChannel => Channel.Create(process),
            RingOperation.CreateMemory => MemoryObject.Create(process, sqe.Arg0, sqe.Arg1),
            RingOperation.MapMemory => (int)MemoryObject.Map(process, sqe.Arg0, new VirtualAddress(sqe.Arg1), sqe.Arg2),
            RingOperation.UnmapMemory => (int)MemoryObject.Unmap(process, sqe.Arg0),
            RingOperation.MapAnonymous => AnonymousMemory.Map(process, sqe.Arg0, sqe.Arg1, sqe.Arg2),
            RingOperation.UnmapAnonymous => AnonymousMemory.Unmap(process, sqe.Arg0, sqe.Arg1),
            RingOperation.GetHandleInfo => (int)HandleTable.GetInfo(process, sqe.Arg0, new VirtualAddress(sqe.Arg1)),
            RingOperation.SetTls => SetTls(process, new VirtualAddress(sqe.Arg0)),
            RingOperation.SpawnProcess => ProcessReference.Spawn(process, in sqe),
            RingOperation.WaitForProcess => ProcessReference.Wait(process, sqe.Arg0),
            RingOperation.KillProcess => (int)ProcessReference.Kill(process, sqe.Arg0),
            RingOperation.OpenInput => InputRouter.Open(process, sqe.Arg0),
            RingOperation.ClearConsole => ClearConsole(),
            RingOperation.OpenDevice => PciDevices.Open(process, sqe.Arg0, sqe.Arg1, sqe.Arg2),
            RingOperation.GetDeviceInfo => (int)PciDevices.GetInfo(process, sqe.Arg0, new VirtualAddress(sqe.Arg1)),
            RingOperation.GetDeviceConfig => (int)PciDevices.ReadConfig(process, sqe.Arg0, sqe.Arg1, new VirtualAddress(sqe.Arg2)),
            RingOperation.OpenDeviceBar => PciDevices.OpenBar(process, sqe.Arg0, sqe.Arg1),
            RingOperation.SetDeviceControl => (int)PciDevices.Control(process, sqe.Arg0, sqe.Arg1),
            RingOperation.GetDeviceList => PciDevices.List(process, sqe.Arg0, new VirtualAddress(sqe.Arg1)),
            RingOperation.MapDma => PciDevices.MapDma(process, sqe.Arg0, sqe.Arg1, new VirtualAddress(sqe.Arg2), sqe.Arg3),
            RingOperation.UnmapDma => (int)PciDevices.UnmapDma(process, sqe.Arg0, sqe.Arg1),
            RingOperation.WaitAny => WaitAny.Wait(process, sqe.Arg0),
            RingOperation.BindInterrupt => PciDevices.BindIrq(process, sqe.Arg0, sqe.Arg1),
            RingOperation.AcknowledgeInterrupt => InterruptObject.Acknowledge(process, sqe.Arg0),
            RingOperation.OpenInputSink => InputRouter.OpenSink(process),
            RingOperation.PostInputEvent => (int)InputRouter.Post(process, in sqe),
            RingOperation.CreateTimer => TimerObject.Create(process),
            RingOperation.SetTimer => TimerObject.Set(process, sqe.Arg0, sqe.Arg1),
            _ => (int)KernelResult.Invalid,
        };
    }

    private static int ClearConsole()
    {
        FramebufferConsole.Clear();
        return 0;
    }

    private static int HandleExit(Process* process, ulong exitCode, uint* action)
    {
        process->ExitCode = exitCode;
        process->ExitKind = ProcessExitKind.Exited;
        KernelConsole.Write("  [ring] proc ");
        KernelConsole.WriteDecimal((uint)process->Id);
        KernelConsole.Write(" exit, code ");
        KernelConsole.WriteDecimal((uint)exitCode);
        KernelConsole.Write("\n");
        *action = ActionExit;
        return 0;
    }

    private static int HandleSleep(ulong ms, uint* action, ulong* sleepTicks)
    {
        ulong bounded = ms > 60000 ? 60000UL : ms;
        if (*action != ActionExit)
        {
            *action = ActionSleep;
            if (bounded > *sleepTicks) *sleepTicks = bounded;
        }
        return 0;
    }

    private static int SetTls(Process* process, VirtualAddress tlsAddress)
    {
        if (tlsAddress.Value >= MemoryLayout.UserTop) return (int)KernelResult.OutOfRange;
        Thread* main = process->MainThread;
        if (main == null) return (int)KernelResult.Invalid;
        main->FsBase = tlsAddress.Value;
        return 0;
    }

    private static int WriteConsole(Process* process, VirtualAddress address, ulong length)
    {
        if (length > MaxConsoleWriteLength) return (int)KernelResult.TooBig;
        if (!UserMemory.IsReadable(process->PageMapAddress, address, length)) return (int)KernelResult.Fault;

        byte* rawBuffer = stackalloc byte[128];
        char* charBuffer = stackalloc char[129];
        ulong completed = 0;

        while (completed < length)
        {
            ulong chunk = length - completed;
            if (chunk > 128) chunk = 128;

            if (!UserMemory.CopyFromUser(process->PageMapAddress, address + completed, rawBuffer, chunk))
            {
                return (int)KernelResult.Fault;
            }

            for (ulong i = 0; i < chunk; i++)
            {
                byte b = rawBuffer[i];
                charBuffer[i] = (b == (byte)'\n' || b == (byte)'\b') ? (char)b : (b >= 32 && b < 127 ? (char)b : '.');
            }

            charBuffer[chunk] = '\0';
            KernelConsole.WriteRaw(charBuffer);
            completed += chunk;
        }

        return (int)length;
    }
}
