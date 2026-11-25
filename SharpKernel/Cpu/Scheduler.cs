// Preemptive SMP-safe scheduler with per-CPU run queues, sorted sleeper lists, work stealing, and tickless arming.
//
// Lock order: WaitQueue.Guard -> PerCpu.RqLock. IpiLock and Console are leaves.

using System.Runtime.InteropServices;
using SharpKernel.Console;
using SharpKernel.Drivers;
using SharpKernel.Graphics;
using SharpKernel.Ipc;
using SharpKernel.Memory;
using SharpKernel.Processes;
using SharpKernel.Synchronization;

namespace SharpKernel.Cpu;

public enum ThreadState : uint
{
    Ready,
    Running,
    Blocked,
    Sleeping,
    Dead,
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct Thread
{
    public ulong Rsp;
    public Thread* Next;
    public Thread* WaitNext;
    public ulong Id;
    public ThreadState State;
    public ulong WakeTick;
    public ulong StackGuard;
    public ulong StackPages;
    public void* Entry;
    public ulong Arg;
    public ulong KernelStackTop;
    public uint IsUser;
    public ulong Pml4;
    public Process* Process;
    public ulong FsBase;
    public uint OnCpu;
    public uint CpuId;
    public uint IsIdle;
    public uint Pad;
    public uint InKernel;
    public uint KillPending;

    // Guarded by RqLock of Home CPU
    public ulong WakeTsc;
    public Thread* QNext, QPrev;
    public Thread* TNext;
    public uint Home;
    public uint Queued, InTimer, Pad2;
}

public static unsafe class Scheduler
{
    public const ulong StackPages = 8;
    public const ulong SliceMilliseconds = 10;

    private static Thread* s_allThreads;
    private static Thread* s_bootThread;
    private static ulong s_nextId;

    public static bool IsReady { get; private set; }
    public static Thread* Current => Processor.CurrentThread;
    public static bool NeedResched => Processor.Current->NeedResched != 0;
    public static ulong CreatedCount { get; private set; }
    public static uint ServicePending;

    public static ulong Switches
    {
        get
        {
            ulong total = 0;
            for (uint i = 0; i < Processor.Count; i++)
            {
                total += Processor.Table[i]->Switches;
            }
            return total;
        }
    }

    private static void IdleLoop(ulong _)
    {
        while (true) Processor.Hlt();
    }

    private static void ThreadTrampoline()
    {
        Thread* current = Current;
        ((delegate*<ulong, void>)current->Entry)(current->Arg);
        Exit();
    }

    // ------------------------------------------------------------ Queue Helpers (Home RqLock held)

    private static void PushRunQueue(PerCpu* cpu, Thread* t)
    {
        t->QNext = null;
        t->QPrev = cpu->RqTail;
        if (cpu->RqTail != null) cpu->RqTail->QNext = t;
        else cpu->RqHead = t;
        cpu->RqTail = t;
        cpu->RqLen++;
        t->Queued = 1;
    }

    private static void RemoveFromRunQueue(PerCpu* cpu, Thread* t)
    {
        if (t->QPrev != null) t->QPrev->QNext = t->QNext; else cpu->RqHead = t->QNext;
        if (t->QNext != null) t->QNext->QPrev = t->QPrev; else cpu->RqTail = t->QPrev;
        t->QNext = null;
        t->QPrev = null;
        cpu->RqLen--;
        t->Queued = 0;
    }

    private static void InsertSleeper(PerCpu* cpu, Thread* t)
    {
        Thread** cursor = &cpu->TimerHead;
        while (*cursor != null && (*cursor)->WakeTsc <= t->WakeTsc)
        {
            cursor = &(*cursor)->TNext;
        }
        t->TNext = *cursor;
        *cursor = t;
        t->InTimer = 1;
    }

    private static void RemoveSleeper(PerCpu* cpu, Thread* t)
    {
        Thread** cursor = &cpu->TimerHead;
        while (*cursor != null)
        {
            if (*cursor == t)
            {
                *cursor = t->TNext;
                break;
            }
            cursor = &(*cursor)->TNext;
        }
        t->TNext = null;
        t->InTimer = 0;
    }

    private static void MakeReadyLocked(PerCpu* cpu, Thread* t)
    {
        t->State = ThreadState.Ready;
        if (t->Queued == 0 && t->IsIdle == 0)
        {
            PushRunQueue(cpu, t);
        }
    }

    private static PerCpu* LockHomeQueue(Thread* t, out ulong savedFlags)
    {
        while (true)
        {
            uint home = t->Home;
            PerCpu* cpu = Processor.Table[home];
            ulong flags = SpinLock.Acquire(&cpu->RqLock);
            if (t->Home == home)
            {
                savedFlags = flags;
                return cpu;
            }
            SpinLock.Release(&cpu->RqLock, flags);
        }
    }

    private static void SetThreadState(Thread* t, ThreadState state)
    {
        PerCpu* cpu = LockHomeQueue(t, out ulong flags);
        t->State = state;
        SpinLock.Release(&cpu->RqLock, flags);
    }

    // ------------------------------------------------------------ Creation & Teardown

    public static bool Initialize()
    {
        if (IsReady) return true;

        PerCpu* bsp = Processor.Bsp;
        if (!KernelHeap.TryAllocateZeroed(out Thread* boot))
            return false;

        boot->Id = 0;
        boot->State = ThreadState.Running;
        boot->Next = boot;
        boot->StackGuard = KernelStack.BootGuard.Value;
        boot->StackPages = KernelStack.BootStackPages;
        boot->KernelStackTop = KernelStack.BootTop.Value;
        boot->Pml4 = PageTableManager.KernelPml4.Value;
        boot->OnCpu = 1;
        boot->CpuId = 0;
        boot->Home = 0;

        Thread* idle = AllocateKernelThread((void*)(delegate*<ulong, void>)&IdleLoop, 0);
        if (idle == null)
        {
            KernelHeap.Free(boot);
            return false;
        }
        idle->Id = 1;
        idle->IsIdle = 1;
        idle->Home = 0;

        using (Locks.Scheduler.Enter())
        {
            s_bootThread = boot;
            s_allThreads = boot;
            bsp->Current = boot;
            bsp->Idle = idle;
            bsp->Cr3 = Processor.ReadCr3();
            bsp->Idling = 0;
            s_nextId = 2;
            IsReady = true;
        }

        return true;
    }

    public static Thread* Create(void* entry, ulong arg)
    {
        if (!IsReady) return null;
        Reap();

        Thread* t = AllocateKernelThread(entry, arg);
        if (t == null) return null;

        RegisterThread(t);
        StartThread(t);
        return t;
    }

    public static Thread* CreateUserIn(Process* process, ulong rip, ulong userRsp, ulong arg, ulong fsBase)
    {
        if (!IsReady) return null;
        Reap();

        Thread* t = AllocateUserThread(process, rip, userRsp, arg, fsBase);
        if (t == null) return null;

        if (process != null)
        {
            process->MainThread = t;
        }

        RegisterThread(t);
        StartThread(t);
        return t;
    }

    public static Thread* MakeApIdle(PhysicalAddress guard, PhysicalAddress top)
    {
        if (!KernelHeap.TryAllocateZeroed(out Thread* t)) return null;

        using (Locks.Scheduler.Enter())
        {
            t->Id = s_nextId++;
        }

        t->State = ThreadState.Running;
        t->IsIdle = 1;
        t->OnCpu = 1;
        t->StackGuard = guard.Value;
        t->StackPages = StackPages;
        t->KernelStackTop = top.Value;
        t->Pml4 = PageTableManager.KernelPml4.Value;
        return t;
    }

    public static void Exit()
    {
        Thread* current = Current;
        if (current == s_bootThread)
        {
            Panic("boot thread exited");
        }

        SetThreadState(current, ThreadState.Dead);
        while (true) Yield();
    }

    public static bool Reap()
    {
        if (!IsReady) return false;

        while (true)
        {
            Thread* dead = null;
            bool pending = false;

            using (Locks.Scheduler.Enter())
            {
                Thread* prev = s_allThreads;
                Thread* t = s_allThreads->Next;
                while (t != s_allThreads)
                {
                    if (t->State == ThreadState.Dead)
                    {
                        if (t->OnCpu == 0 && t->Queued == 0 && t->InTimer == 0)
                        {
                            prev->Next = t->Next;
                            dead = t;
                            break;
                        }
                        pending = true;
                    }
                    prev = t;
                    t = t->Next;
                }
            }

            if (dead == null) return pending;

            Process* proc = dead->Process;
            if (proc != null)
            {
                RingDispatcher.Unregister(proc);
                proc->MainThread = null;
            }

            KernelStack.Free(new PhysicalAddress(dead->StackGuard), dead->StackPages);
            KernelHeap.Free(dead);

            if (proc != null)
            {
                proc->Destroy();
            }
        }
    }

    private static Thread* AllocateKernelThread(void* entry, ulong arg)
    {
        if (!KernelHeap.TryAllocateZeroed(out Thread* t)) return null;
        if (!KernelStack.TryAllocate(StackPages, out PhysicalAddress guard, out PhysicalAddress top))
        {
            KernelHeap.Free(t);
            return null;
        }

        ulong sp = top.Value - 40;
        *(ulong*)sp = 0;

        InterruptFrame* frame = (InterruptFrame*)(sp - (ulong)sizeof(InterruptFrame));
        MemoryOperations.Zero(frame, (ulong)sizeof(InterruptFrame));
        frame->Rip = (ulong)(void*)(delegate*<void>)&ThreadTrampoline;
        frame->Cs = 0x08;
        frame->Rflags = 0x202;
        frame->Rsp = sp;
        frame->Ss = 0x10;

        ulong fx = ((ulong)frame - 512) & ~15UL;
        MemoryOperations.Zero((void*)fx, 512);
        *(ushort*)fx = 0x037F;
        *(uint*)(fx + 24) = 0x1F80;

        t->Rsp = (ulong)frame;
        t->State = ThreadState.Ready;
        t->StackGuard = guard.Value;
        t->StackPages = StackPages;
        t->Entry = entry;
        t->Arg = arg;
        t->KernelStackTop = top.Value;
        t->Pml4 = PageTableManager.KernelPml4.Value;
        return t;
    }

    private static Thread* AllocateUserThread(Process* process, ulong rip, ulong userRsp, ulong arg, ulong fsBase)
    {
        if (!KernelHeap.TryAllocateZeroed(out Thread* t)) return null;
        if (!KernelStack.TryAllocate(StackPages, out PhysicalAddress guard, out PhysicalAddress top))
        {
            KernelHeap.Free(t);
            return null;
        }

        InterruptFrame* frame = (InterruptFrame*)(top.Value - (ulong)sizeof(InterruptFrame));
        MemoryOperations.Zero(frame, (ulong)sizeof(InterruptFrame));
        frame->Rip = rip;
        frame->Cs = 0x23;
        frame->Rflags = 0x202;
        frame->Rsp = userRsp;
        frame->Ss = 0x1B;
        frame->Rcx = arg;

        ulong fx = ((ulong)frame - 512) & ~15UL;
        MemoryOperations.Zero((void*)fx, 512);
        *(ushort*)fx = 0x037F;
        *(uint*)(fx + 24) = 0x1F80;

        t->Rsp = (ulong)frame;
        t->State = ThreadState.Ready;
        t->StackGuard = guard.Value;
        t->StackPages = StackPages;
        t->KernelStackTop = top.Value;
        t->IsUser = 1;
        t->Pml4 = process != null ? process->PageMapAddress.Value : PageTableManager.KernelPml4.Value;
        t->Process = process;
        t->FsBase = fsBase;
        return t;
    }

    private static void RegisterThread(Thread* t)
    {
        using (Locks.Scheduler.Enter())
        {
            t->Id = s_nextId++;
            t->Next = s_allThreads->Next;
            s_allThreads->Next = t;
            CreatedCount++;
        }
    }

    private static uint PickHomeCpu()
    {
        uint bestCpu = 0;
        uint bestLoad = 0xFFFFFFFFu;
        for (uint i = 0; i < Processor.Count; i++)
        {
            PerCpu* cpu = Processor.Table[i];
            uint load = cpu->RqLen + (cpu->Idling != 0 ? 0u : 1u);
            if (load < bestLoad)
            {
                bestLoad = load;
                bestCpu = i;
            }
        }
        return bestCpu;
    }

    private static void StartThread(Thread* t)
    {
        t->Home = PickHomeCpu();
        PerCpu* cpu = LockHomeQueue(t, out ulong flags);
        uint home = t->Home;
        MakeReadyLocked(cpu, t);
        SpinLock.Release(&cpu->RqLock, flags);
        PokeCpu(home);
    }

    // ------------------------------------------------------------ IPIs & Scheduling

    public static void NotifyService()
    {
        WaitQueue* q = Locks.KeyboardQueue;
        using (SpinLock.Enter(&q->Guard))
        {
            ServicePending = 1;
            WakeAllLocked(q);
        }
    }

    public static void KickIdleCpus()
    {
        uint count = Processor.Count;
        if (count < 2) return;

        ulong flags = Processor.SaveFlags();
        Processor.Cli();
        uint selfId = Processor.Current->Id;
        for (uint i = 0; i < count; i++)
        {
            if (i == selfId) continue;
            PerCpu* other = Processor.Table[i];
            if (other->Idling != 0)
            {
                LocalApic.SendIpi(other->ApicId, (byte)Processor.RescheduleVector);
            }
        }
        Processor.RestoreFlags(flags);
    }

    public static void KickCpu(uint cpuId)
    {
        if (cpuId < Processor.Count)
        {
            LocalApic.SendIpi(Processor.Table[cpuId]->ApicId, (byte)Processor.RescheduleVector);
        }
    }

    private static void PokeCpu(uint home)
    {
        ulong flags = Processor.SaveFlags();
        Processor.Cli();
        PerCpu* self = Processor.Current;
        PerCpu* target = Processor.Table[home];

        if (target == self)
        {
            if (Processor.IrqDepth != 0) self->NeedResched = 1;
            else ArmSelf(self, self->Current);
        }
        else
        {
            LocalApic.SendIpi(target->ApicId, (byte)Processor.RescheduleVector);
            if (target->Idling == 0)
            {
                for (uint i = 0; i < Processor.Count; i++)
                {
                    PerCpu* idle = Processor.Table[i];
                    if (idle != self && idle != target && idle->Idling != 0)
                    {
                        LocalApic.SendIpi(idle->ApicId, (byte)Processor.RescheduleVector);
                        break;
                    }
                }
            }
        }

        Processor.RestoreFlags(flags);
    }

    private static void WakeThread(Thread* t)
    {
        PerCpu* cpu = LockHomeQueue(t, out ulong flags);
        uint home = t->Home;
        bool woke = false;
        if (t->State == ThreadState.Blocked)
        {
            MakeReadyLocked(cpu, t);
            woke = true;
        }
        SpinLock.Release(&cpu->RqLock, flags);
        if (woke) PokeCpu(home);
    }

    private static Thread* PopLocal(PerCpu* cpu, Thread* current)
    {
        Thread* t = cpu->RqHead;
        while (t != null)
        {
            Thread* next = t->QNext;
            if (t->State != ThreadState.Ready)
            {
                RemoveFromRunQueue(cpu, t);
            }
            else if (t->OnCpu == 0 || t == current)
            {
                RemoveFromRunQueue(cpu, t);
                t->State = ThreadState.Running;
                t->OnCpu = 1;
                t->CpuId = cpu->Id;
                t->Home = cpu->Id;
                return t;
            }
            t = next;
        }
        return null;
    }

    private static Thread* StealWork(PerCpu* self)
    {
        uint count = Processor.Count;
        for (uint k = 1; k < count; k++)
        {
            PerCpu* victim = Processor.Table[(self->Id + k) % count];
            if (victim->RqLen == 0) continue;
            if (!SpinLock.TryAcquire(&victim->RqLock, out ulong flags)) continue;

            Thread* stolen = null;
            for (Thread* t = victim->RqTail; t != null; t = t->QPrev)
            {
                if (t->State != ThreadState.Ready || t->OnCpu != 0) continue;
                RemoveFromRunQueue(victim, t);
                t->State = ThreadState.Running;
                t->OnCpu = 1;
                t->CpuId = self->Id;
                t->Home = self->Id;
                stolen = t;
                break;
            }

            SpinLock.Release(&victim->RqLock, flags);
            if (stolen != null) return stolen;
        }
        return null;
    }

    private static void ArmTimerLocked(PerCpu* cpu, Thread* running)
    {
        if (!LocalApic.IsTickless) return;

        ulong deadline = 0;
        if (running->IsIdle == 0 && (cpu->RqLen != 0 || running->IsUser != 0))
        {
            deadline = Processor.Rdtsc() + SliceMilliseconds * SystemClock.TscFrequencyKilohertz;
        }

        Thread* earliestSleeper = cpu->TimerHead;
        if (earliestSleeper != null && (deadline == 0 || earliestSleeper->WakeTsc < deadline))
        {
            deadline = earliestSleeper->WakeTsc;
        }

        cpu->Deadline = deadline;
        if (deadline == 0) LocalApic.Disarm();
        else LocalApic.ArmAt(deadline);
    }

    private static void ArmSelf(PerCpu* cpu, Thread* running)
    {
        using (SpinLock.Enter(&cpu->RqLock))
        {
            ArmTimerLocked(cpu, running);
        }
    }

    public static ulong Schedule(InterruptFrame* frame)
    {
        PerCpu* cpu = Processor.Current;
        Thread* current = cpu->Current;
        current->Rsp = (ulong)frame;

        if (current->State == ThreadState.Dead && current->IsIdle == 0)
        {
            NotifyService();
        }

        ulong flags = SpinLock.Acquire(&cpu->RqLock);
        ulong now = Processor.Rdtsc();

        while (cpu->TimerHead != null && cpu->TimerHead->WakeTsc <= now)
        {
            Thread* sleeper = cpu->TimerHead;
            cpu->TimerHead = sleeper->TNext;
            sleeper->TNext = null;
            sleeper->InTimer = 0;
            if (sleeper->State == ThreadState.Sleeping)
            {
                MakeReadyLocked(cpu, sleeper);
            }
        }

        if (current->State == ThreadState.Running)
        {
            current->State = ThreadState.Ready;
            if (current->IsIdle == 0 && current->Queued == 0)
            {
                PushRunQueue(cpu, current);
            }
        }

        Thread* next = PopLocal(cpu, current);
        SpinLock.Release(&cpu->RqLock, flags);

        if (next == null) next = StealWork(cpu);
        if (next == null)
        {
            next = cpu->Idle;
            next->State = ThreadState.Running;
            next->OnCpu = 1;
            next->CpuId = cpu->Id;
        }

        if (next != current)
        {
            cpu->PrevOnCpu = &current->OnCpu;
            if (next->IsIdle == 0) cpu->Switches++;
        }

        cpu->Current = next;
        cpu->Idling = next->IsIdle;

        if (next->Pml4 != cpu->Cr3)
        {
            PageTableManager.LoadAddressSpace(cpu, new PhysicalAddress(next->Pml4));
        }

        if (next->FsBase != cpu->CurFs)
        {
            Processor.Wrmsr(0xC0000100, next->FsBase);
            cpu->CurFs = next->FsBase;
        }

        Processor.SetKernelStack(next->KernelStackTop);
        cpu->NeedResched = 0;

        if (next->IsUser != 0)
        {
            SystemInfoPage.Update();
        }

        ArmSelf(cpu, next);
        return next->Rsp;
    }

    public static void Yield()
    {
        if (IsReady) Processor.SoftYield();
    }

    // ------------------------------------------------------------ Sleep, Wait & Kill

    public static void Sleep(uint ms)
    {
        if (!IsReady)
        {
            TscDeadline delay = TscDeadline.AfterMilliseconds(ms);
            while (!delay.IsExpired) { }
            return;
        }

        if (Processor.IrqDepth != 0 || (Processor.SaveFlags() & 0x200) == 0)
        {
            Panic("sleep with interrupts off");
        }

        if (ms == 0)
        {
            Yield();
            return;
        }

        Thread* current = Current;
        ulong wakeTsc = Processor.Rdtsc() + (ulong)ms * SystemClock.TscFrequencyKilohertz;
        PerCpu* cpu = LockHomeQueue(current, out ulong flags);
        current->WakeTsc = wakeTsc;
        current->State = ThreadState.Sleeping;
        InsertSleeper(cpu, current);
        SpinLock.Release(&cpu->RqLock, flags);
        Yield();
    }

    public static void Wait(WaitQueue* queue, ulong savedFlags)
    {
        if (Processor.IrqDepth != 0 || (savedFlags & 0x200) == 0)
        {
            Panic("blocking with interrupts off");
        }

        Thread* current = Current;
        SetThreadState(current, ThreadState.Blocked);
        current->WaitNext = null;
        if (queue->Tail == null) queue->Head = current; else queue->Tail->WaitNext = current;
        queue->Tail = current;

        SpinLock.Release(&queue->Guard, savedFlags);
        Yield();
    }

    public static void WakeAllLocked(WaitQueue* queue)
    {
        Thread* t = queue->Head;
        if (t == null) return;
        queue->Head = null;
        queue->Tail = null;

        while (t != null)
        {
            Thread* next = t->WaitNext;
            t->WaitNext = null;
            WakeThread(t);
            t = next;
        }
    }

    public static Thread* WakeOneLocked(WaitQueue* queue)
    {
        Thread* t = queue->Head;
        if (t == null) return null;
        queue->Head = t->WaitNext;
        if (queue->Head == null) queue->Tail = null;
        t->WaitNext = null;
        WakeThread(t);
        return t;
    }

    private static bool DequeueWaiter(WaitQueue* queue, Thread* t)
    {
        if (queue->Head != t) return false;
        queue->Head = t->WaitNext;
        if (queue->Head == null) queue->Tail = null;
        t->WaitNext = null;
        return true;
    }

    public static void WakeClear(WaitQueue* queue, Thread* t, ulong* maskSlot)
    {
        using (SpinLock.Enter(&queue->Guard))
        {
            *maskSlot = 0;
            if (DequeueWaiter(queue, t))
            {
                WakeThread(t);
            }
        }
    }

    public static bool ParkIf(WaitQueue* queue, ulong* maskSlot)
    {
        Thread* current = Current;
        using (SpinLock.Enter(&queue->Guard))
        {
            if (*maskSlot == 0 || current->KillPending != 0)
            {
                return false;
            }

            SetThreadState(current, ThreadState.Blocked);
            current->WaitNext = null;
            if (queue->Tail == null) queue->Head = current; else queue->Tail->WaitNext = current;
            queue->Tail = current;
            return true;
        }
    }

    public static void Kill(WaitQueue* parkQueue, Thread* target)
    {
        uint kickCpu = 0xFFFFFFFFu;
        uint pokeHome = 0xFFFFFFFFu;
        bool diedNow = false;

        using (SpinLock.Enter(&parkQueue->Guard))
        {
            bool removedFromQueue = DequeueWaiter(parkQueue, target);
            PerCpu* cpu = LockHomeQueue(target, out ulong rqFlags);

            if (target->State != ThreadState.Dead)
            {
                if (target->InKernel != 0)
                {
                    target->KillPending = 1;
                    if (removedFromQueue && target->State == ThreadState.Blocked)
                    {
                        MakeReadyLocked(cpu, target);
                        pokeHome = target->Home;
                    }
                }
                else
                {
                    target->State = ThreadState.Dead;
                    if (target->Queued != 0) RemoveFromRunQueue(cpu, target);
                    if (target->InTimer != 0) RemoveSleeper(cpu, target);
                    diedNow = true;
                    if (target->OnCpu != 0 && target->CpuId != Processor.Current->Id)
                    {
                        kickCpu = target->CpuId;
                    }
                }
            }

            SpinLock.Release(&cpu->RqLock, rqFlags);
        }

        if (kickCpu != 0xFFFFFFFFu) KickCpu(kickCpu);
        if (pokeHome != 0xFFFFFFFFu) PokeCpu(pokeHome);
        if (diedNow) NotifyService();
    }

    public static bool BeginKernelOp(Thread* t)
    {
        PerCpu* cpu = LockHomeQueue(t, out ulong flags);
        bool alive = t->State != ThreadState.Dead;
        if (alive) t->InKernel = 1;
        SpinLock.Release(&cpu->RqLock, flags);
        return alive;
    }

    public static bool EndKernelOp(Thread* t)
    {
        PerCpu* cpu = LockHomeQueue(t, out ulong flags);
        t->InKernel = 0;
        bool killed = t->KillPending != 0;
        if (killed) t->State = ThreadState.Dead;
        SpinLock.Release(&cpu->RqLock, flags);
        return killed;
    }

    public static bool TryGetInfo(uint index, out ulong id, out ThreadState state)
    {
        id = 0;
        state = default;
        if (!IsReady) return false;

        using (Locks.Scheduler.Enter())
        {
            Thread* found = null;
            uint currentIdx = 0;
            Thread* cursor = s_allThreads;

            do
            {
                if (currentIdx == index) { found = cursor; break; }
                currentIdx++;
                cursor = cursor->Next;
            } while (cursor != s_allThreads);

            if (found == null && currentIdx == index)
            {
                found = Processor.Bsp->Idle;
            }

            if (found == null) return false;
            id = found->Id;
            state = found->State;
            return true;
        }
    }

    public static void Panic(string message)
    {
        Processor.Cli();
        Processor.IsPanicking = true;
        Processor.IrqEnter();
        Processor.HaltOthers();
        KernelConsole.ForegroundColor = FramebufferConsole.PackColor(255, 80, 80);
        KernelConsole.Write("\n*** KERNEL PANIC: ");
        KernelConsole.Write(message);
        KernelConsole.Write("\n");
        KernelConsole.HaltForever();
    }
}
