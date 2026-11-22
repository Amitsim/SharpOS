// Sched.cs - preemptive round-robin scheduler, SMP-correct. See KERNEL_CPU_RULES.md.
//
// - One shared run list under SchedLock. Each CPU has an idle thread (not in the list), reached via PerCpu.Idle.
// - A thread is OnCpu = 1 from the moment a CPU picks it until that CPU has switched to another stack
//   (the ISR exit stub clears it through PerCpu.PrevOnCpu). Pick skips OnCpu threads and Reap never frees them,
//   so a woken thread can't run on CPU B while CPU A is still using its stack.
// - Blocked and Sleeping threads stay in the list and are skipped. Dead ones are freed by Reap().
// - The boot thread (id 0) is the list head and never exits.
//
// Waking and killing (user threads run kernel code on their own stack, see Syscall.cs):
//   Park(q)      the current thread queues itself on q and becomes Blocked; the caller then releases whatever
//                lock protects the wake condition and calls Yield().
//   Wake(q, t)   makes t Ready if it is parked on q.
//   Kill(q, t)   t dies. If t is inside the kernel (InKernel != 0, it may hold RingMutex) it is only flagged
//                (KillPending) and dies itself at EndKernelOp; otherwise it is marked Dead on the spot.

enum ThreadState : uint { Ready, Running, Blocked, Sleeping, Dead }

unsafe struct Thread
{
    public ulong Rsp;
    public Thread* Next;
    public Thread* WaitNext;
    public ulong Id;
    public ThreadState State;
    public ulong WakeTick;
    public ulong StackGuard, StackPages;
    public void* Entry;
    public ulong Arg;
    public ulong KernelStackTop;
    public uint IsUser;
    public ulong Pml4;
    public Proc* Proc;
    public ulong FsBase;
    public uint OnCpu;             // see header
    public uint CpuId;             // valid while OnCpu != 0
    public uint IsIdle;
    public uint Pad;
    public uint InKernel;          // 1 between BeginKernelOp and EndKernelOp (under SchedLock)
    public uint KillPending;       // a kill arrived while InKernel
}

static unsafe class Sched
{
    public const ulong StackPages = 8;

    public static bool Ready;
    public static Thread* Current => Cpu.CurrentThread();               // the thread running on THIS cpu
    public static bool NeedResched => Cpu.This()->NeedResched != 0;     // read-only; wakes set the per-CPU flag
    public static ulong Switches, Created;                              // Switches: under SchedLock

    static Thread* list;
    static Thread* boot;
    static ulong nextId;

    // ------------------------------------------------------------ thread bodies

    static void IdleThread(ulong arg)
    {
        while (true) Cpu.Hlt();
    }

    static void ThreadMain()
    {
        Thread* t = Current;
        ((delegate*<ulong, void>)t->Entry)(t->Arg);
        Exit();
    }

    // ------------------------------------------------------------ creation

    static Thread* Make(void* entry, ulong arg)
    {
        Thread* t = (Thread*)Heap.AllocZero((ulong)sizeof(Thread));
        if (t == null) return null;

        ulong guard = 0, top = 0;
        if (!KStack.Alloc(StackPages, &guard, &top)) { Heap.Free(t); return null; }

        ulong sp = top - 40;
        *(ulong*)sp = 0;

        InterruptFrame* fr = (InterruptFrame*)(sp - (ulong)sizeof(InterruptFrame));
        Heap.Fill(fr, 0, (ulong)sizeof(InterruptFrame));
        fr->Rip = (ulong)(void*)(delegate*<void>)&ThreadMain;
        fr->Cs = 0x08;
        fr->Rflags = 0x202;
        fr->Rsp = sp;
        fr->Ss = 0x10;

        ulong fx = ((ulong)fr - 512) & ~15UL;
        Heap.Fill((void*)fx, 0, 512);
        *(ushort*)fx = 0x037F;
        *(uint*)(fx + 24) = 0x1F80;

        t->Rsp = (ulong)fr;
        t->State = ThreadState.Ready;
        t->StackGuard = guard;
        t->StackPages = StackPages;
        t->Entry = entry;
        t->Arg = arg;
        t->KernelStackTop = top;
        t->Pml4 = Paging.Pml4;
        return t;
    }

    // Call once, from the boot thread, after the timer works.
    public static bool Init()
    {
        if (Ready) return true;
        PerCpu* pc = Cpu.Bsp;

        Thread* b = (Thread*)Heap.AllocZero((ulong)sizeof(Thread));
        if (b == null) return false;
        b->Id = 0;
        b->State = ThreadState.Running;
        b->Next = b;
        b->StackGuard = KStack.Guard;
        b->StackPages = KStack.Pages;
        b->KernelStackTop = KStack.Top;
        b->Pml4 = Paging.Pml4;
        b->OnCpu = 1;
        b->CpuId = 0;

        Thread* i = Make((void*)(delegate*<ulong, void>)&IdleThread, 0);
        if (i == null) { Heap.Free(b); return false; }
        i->Id = 1;
        i->IsIdle = 1;

        SpinLock* sl = Locks.SchedLock();
        ulong f = Lock.Acquire(sl);
        boot = b; list = b;
        pc->Current = b; pc->Idle = i; pc->Cr3 = Cpu.Cr3(); pc->Idling = 0;
        nextId = 2;
        Ready = true;
        Lock.Release(sl, f);
        return true;
    }

    public static Thread* Create(void* entry, ulong arg)
    {
        if (!Ready) return null;
        Reap();

        Thread* t = Make(entry, arg);
        if (t == null) return null;

        SpinLock* sl = Locks.SchedLock();
        ulong f = Lock.Acquire(sl);
        t->Id = nextId++;
        t->Next = list->Next;
        list->Next = t;
        Created++;
        Lock.Release(sl, f);
        KickIdle();
        return t;
    }

    static Thread* MakeUser(Proc* p, ulong rip, ulong userRsp, ulong arg, ulong fs)
    {
        Thread* t = (Thread*)Heap.AllocZero((ulong)sizeof(Thread));
        if (t == null) return null;

        ulong guard = 0, top = 0;
        if (!KStack.Alloc(StackPages, &guard, &top)) { Heap.Free(t); return null; }

        InterruptFrame* fr = (InterruptFrame*)(top - (ulong)sizeof(InterruptFrame));
        Heap.Fill(fr, 0, (ulong)sizeof(InterruptFrame));
        fr->Rip = rip;
        fr->Cs = 0x23;
        fr->Rflags = 0x202;
        fr->Rsp = userRsp;
        fr->Ss = 0x1B;
        fr->Rcx = arg;

        ulong fx = ((ulong)fr - 512) & ~15UL;
        Heap.Fill((void*)fx, 0, 512);
        *(ushort*)fx = 0x037F;
        *(uint*)(fx + 24) = 0x1F80;

        t->Rsp = (ulong)fr;
        t->State = ThreadState.Ready;
        t->StackGuard = guard;
        t->StackPages = StackPages;
        t->KernelStackTop = top;
        t->IsUser = 1;
        t->Pml4 = p != null ? p->Pml4 : Paging.Pml4;
        t->Proc = p;
        t->FsBase = fs;
        return t;
    }

    public static Thread* CreateUser(ulong rip, ulong userRsp, ulong arg) => CreateUserIn(null, rip, userRsp, arg, 0);

    public static Thread* CreateUserIn(Proc* p, ulong rip, ulong userRsp, ulong arg) => CreateUserIn(p, rip, userRsp, arg, 0);

    public static Thread* CreateUserIn(Proc* p, ulong rip, ulong userRsp, ulong arg, ulong fs)
    {
        if (!Ready) return null;
        Reap();

        Thread* t = MakeUser(p, rip, userRsp, arg, fs);
        if (t == null) return null;
        if (p != null) p->Main = t;

        SpinLock* sl = Locks.SchedLock();
        ulong f = Lock.Acquire(sl);
        t->Id = nextId++;
        t->Next = list->Next;
        list->Next = t;
        Created++;
        Lock.Release(sl, f);
        KickIdle();
        return t;
    }

    // BSP, thread context. The AP's boot stack becomes its idle thread's stack; the first interrupt saves its frame.
    public static Thread* MakeApIdle(ulong guard, ulong top)
    {
        Thread* t = (Thread*)Heap.AllocZero((ulong)sizeof(Thread));
        if (t == null) return null;
        SpinLock* sl = Locks.SchedLock();
        ulong f = Lock.Acquire(sl);
        t->Id = nextId++;
        Lock.Release(sl, f);
        t->State = ThreadState.Running;
        t->IsIdle = 1;
        t->OnCpu = 1;
        t->StackGuard = guard;
        t->StackPages = StackPages;
        t->KernelStackTop = top;
        t->Pml4 = Paging.Pml4;
        return t;
    }

    public static void Exit()
    {
        Thread* t = Current;
        if (t == boot) Panic("boot thread exited");

        SpinLock* sl = Locks.SchedLock();
        ulong f = Lock.Acquire(sl);
        t->State = ThreadState.Dead;
        Lock.Release(sl, f);

        while (true) Yield();
    }

    // Frees Dead threads (stack + struct). Thread context only. A thread that is still OnCpu (another CPU has
    // not left its stack yet, or it is the caller itself) is skipped and picked up by a later call.
    public static void Reap()
    {
        if (!Ready) return;
        SpinLock* sl = Locks.SchedLock();

        while (true)
        {
            Thread* dead = null;
            ulong f = Lock.Acquire(sl);
            Thread* prev = list;
            Thread* t = list->Next;
            while (t != list)
            {
                if (t->State == ThreadState.Dead && t->OnCpu == 0)
                {
                    prev->Next = t->Next;
                    dead = t;
                    break;
                }
                prev = t;
                t = t->Next;
            }
            Lock.Release(sl, f);

            if (dead == null) return;
            Proc* proc = dead->Proc;
            if (proc != null) { Rings.Unregister(proc); proc->Main = null; }
            KStack.Free(dead->StackGuard, dead->StackPages);
            Heap.Free(dead);
            if (proc != null) Procs.Destroy(proc);
        }
    }

    // ------------------------------------------------------------ IPIs

    // Reschedule IPI to every other CPU that is running its idle thread. Safe from any context.
    public static void KickIdle()
    {
        uint n = Cpu.Count;
        if (n < 2) return;
        ulong fl = Cpu.SaveFlags();
        Cpu.Cli();                                   // stay on this CPU while we read our own id
        uint me = Cpu.This()->Id;
        for (uint i = 0; i < n; i++)
        {
            if (i == me) continue;
            PerCpu* o = Cpu.Table[i];
            if (o->Idling != 0) Apic.SendIpi(o->ApicId, (byte)Cpu.VecResched);
        }
        Cpu.RestoreFlags(fl);
    }

    public static void KickCpu(uint id)
    {
        if (id >= Cpu.Count) return;
        Apic.SendIpi(Cpu.Table[id]->ApicId, (byte)Cpu.VecResched);
    }

    // ------------------------------------------------------------ the scheduler proper

    static Thread* Pick(PerCpu* pc, Thread* cur)
    {
        Thread* t = list;
        do
        {
            if (t->State == ThreadState.Sleeping && Cpu.Ticks >= t->WakeTick) t->State = ThreadState.Ready;
            t = t->Next;
        } while (t != list);

        // first Ready thread after cur (cur itself comes last). A thread another CPU still owns is skipped;
        // cur is ours, so it may be picked again.
        Thread* start = cur->IsIdle != 0 ? list : cur->Next;
        t = start;
        do
        {
            if (t->State == ThreadState.Ready && (t->OnCpu == 0 || t == cur)) return t;
            t = t->Next;
        } while (t != start);

        return pc->Idle;
    }

    // Called from Dispatch with interrupts off. Returns the frame to resume.
    public static ulong Schedule(InterruptFrame* f)
    {
        PerCpu* pc = Cpu.This();
        SpinLock* sl = Locks.SchedLock();
        ulong fl = Lock.Acquire(sl);

        Thread* cur = pc->Current;
        cur->Rsp = (ulong)f;
        if (cur->State == ThreadState.Running) cur->State = ThreadState.Ready;

        Thread* next = Pick(pc, cur);
        next->State = ThreadState.Running;
        bool kick = false;
        if (next != cur)
        {
            pc->PrevOnCpu = &cur->OnCpu;             // stays 1 until the ISR exit has left cur's stack
            next->OnCpu = 1;
            next->CpuId = pc->Id;
            pc->Current = next;
            pc->Idling = next->IsIdle;
            Switches++;
            if (next->IsIdle == 0) pc->Switches++;
            kick = cur->State == ThreadState.Ready;  // cur could run on an idle CPU
        }
        pc->Cr3 = next->Pml4;                                        // BEFORE the reload
        if (next->Pml4 != Cpu.Cr3()) Cpu.WriteCr3(next->Pml4);
        if (next->FsBase != pc->CurFs) { Cpu.Wrmsr(0xC0000100, next->FsBase); pc->CurFs = next->FsBase; }
        Cpu.SetKernelStack(next->KernelStackTop);
        pc->NeedResched = 0;

        Lock.Release(sl, fl);
        if (kick) KickIdle();
        return next->Rsp;
    }

    public static void Yield()
    {
        if (Ready) Cpu.SoftYield();
    }

    // ------------------------------------------------------------ sleeping and waiting

    public static void SleepTicks(uint ticks)
    {
        if (!Ready) return;
        if (Cpu.IrqDepth != 0 || (Cpu.SaveFlags() & 0x200) == 0) Panic("sleep with interrupts off");

        SpinLock* sl = Locks.SchedLock();
        ulong f = Lock.Acquire(sl);
        Current->WakeTick = Cpu.Ticks + ticks;
        Current->State = ThreadState.Sleeping;
        Lock.Release(sl, f);
        Yield();
    }

    public static void Sleep(uint ms)
    {
        if (!Ready)
        {
            ulong n = (Apic.TscKhz != 0 ? Apic.TscKhz : 2000000UL) * ms;
            ulong s = Cpu.Rdtsc();
            while (Cpu.Rdtsc() - s < n) { }
            return;
        }
        SleepTicks((ms + 9) / 10 + 1);
    }

    public static void Wait(WaitQueue* q, ulong flags)
    {
        if (Cpu.IrqDepth != 0 || (flags & 0x200) == 0) Panic("blocking with interrupts off");

        Thread* t = Current;
        SpinLock* sl = Locks.SchedLock();

        ulong sf = Lock.Acquire(sl);
        t->State = ThreadState.Blocked;
        t->WaitNext = null;
        if (q->Tail == null) q->Head = t; else q->Tail->WaitNext = t;
        q->Tail = t;
        Lock.Release(sl, sf);

        Lock.Release(&q->Guard, flags);
        Yield();     // a waker on another CPU may already have made us Ready: Schedule then just keeps us running
    }

    // Both Wake*Locked need q->Guard held. Safe from interrupt context.
    public static void WakeAllLocked(WaitQueue* q)
    {
        Thread* t = q->Head;
        if (t == null) return;

        SpinLock* sl = Locks.SchedLock();
        ulong sf = Lock.Acquire(sl);
        while (t != null)
        {
            Thread* n = t->WaitNext;
            t->WaitNext = null;
            t->State = ThreadState.Ready;
            t = n;
        }
        q->Head = null;
        q->Tail = null;
        if (Cpu.IrqDepth != 0) Cpu.This()->NeedResched = 1;
        Lock.Release(sl, sf);
        KickIdle();
    }

    public static Thread* WakeOneLocked(WaitQueue* q)
    {
        Thread* t = q->Head;
        if (t == null) return null;

        SpinLock* sl = Locks.SchedLock();
        ulong sf = Lock.Acquire(sl);
        q->Head = t->WaitNext;
        if (q->Head == null) q->Tail = null;
        t->WaitNext = null;
        t->State = ThreadState.Ready;
        if (Cpu.IrqDepth != 0) Cpu.This()->NeedResched = 1;
        Lock.Release(sl, sf);
        KickIdle();
        return t;
    }

    // Thread context. Queues the current thread on q and marks it Blocked. The caller then releases the lock that
    // protects the wake condition and calls Yield(). If a waker got there first, Yield returns at once.
    public static void Park(WaitQueue* q)
    {
        SpinLock* sl = Locks.SchedLock();
        ulong f = Lock.Acquire(&q->Guard);
        ulong sf = Lock.Acquire(sl);
        Thread* t = Current;
        t->State = ThreadState.Blocked;
        t->WaitNext = null;
        if (q->Tail == null) q->Head = t; else q->Tail->WaitNext = t;
        q->Tail = t;
        Lock.Release(sl, sf);
        Lock.Release(&q->Guard, f);
    }

    // Removes t from q if it heads it; makes it Ready if it was Blocked. SchedLock and q->Guard held.
    // Returns true if a thread became Ready.
    static bool Unpark(WaitQueue* q, Thread* t)
    {
        if (q->Head != t) return false;
        q->Head = t->WaitNext;
        if (q->Head == null) q->Tail = null;
        t->WaitNext = null;
        if (t->State != ThreadState.Blocked) return false;
        t->State = ThreadState.Ready;
        return true;
    }

    // Makes t Ready if it is parked on q. Any thread context holding the lock that guards the wake condition.
    // Wakes t if it is parked on q. *slot is cleared under q->Guard, so a thread racing into ParkIf
    // either sees 0 and does not sleep, or is already queued and is woken here.
    public static void WakeClear(WaitQueue* q, Thread* t, uint* slot)
    {
        ulong f = Lock.Acquire(&q->Guard);
        *slot = 0;
        SpinLock* sl = Locks.SchedLock();
        ulong sf = Lock.Acquire(sl);
        bool readied = Unpark(q, t);
        Lock.Release(sl, sf);
        Lock.Release(&q->Guard, f);
        if (readied) KickIdle();
    }

    // Queues the current thread on q and marks it Blocked, but only if *slot is still != 0.
    // true = queued: the caller must Yield() (no lock may be held). false = already woken, do not sleep.
    public static bool ParkIf(WaitQueue* q, uint* slot)
    {
        Thread* t = Current;
        ulong f = Lock.Acquire(&q->Guard);
        if (*slot == 0 || t->KillPending != 0) { Lock.Release(&q->Guard, f); return false; }
        SpinLock* sl = Locks.SchedLock();
        ulong sf = Lock.Acquire(sl);
        t->State = ThreadState.Blocked;
        t->WaitNext = null;
        if (q->Tail == null) q->Head = t; else q->Tail->WaitNext = t;
        q->Tail = t;
        Lock.Release(sl, sf);
        Lock.Release(&q->Guard, f);
        return true;
    }
    public static void Wake(WaitQueue* q, Thread* t)
    {
        ulong f = Lock.Acquire(&q->Guard);
        SpinLock* sl = Locks.SchedLock();
        ulong sf = Lock.Acquire(sl);
        bool readied = Unpark(q, t);
        Lock.Release(sl, sf);
        Lock.Release(&q->Guard, f);
        if (readied) KickIdle();
    }

    // Kills t. parkq = the queue t may be parked on (Proc.Done), so a parked thread is pulled out of it.
    // Inside the kernel (it may hold RingMutex): only flagged, it dies itself at EndKernelOp / on its next check.
    // Otherwise Dead at once, and the CPU running it is kicked so it leaves the thread immediately.
    public static void Kill(WaitQueue* parkq, Thread* t)
    {
        uint kickCpu = 0xFFFFFFFF;
        ulong f = Lock.Acquire(&parkq->Guard);
        SpinLock* sl = Locks.SchedLock();
        ulong sf = Lock.Acquire(sl);

        bool readied = Unpark(parkq, t);
        if (t->State != ThreadState.Dead)
        {
            if (t->InKernel != 0) t->KillPending = 1;
            else
            {
                t->State = ThreadState.Dead;
                if (t->OnCpu != 0 && t->CpuId != Cpu.This()->Id) kickCpu = t->CpuId;
            }
        }
        Lock.Release(sl, sf);
        Lock.Release(&parkq->Guard, f);

        if (kickCpu != 0xFFFFFFFF) KickCpu(kickCpu);
        if (readied) KickIdle();
    }

    // The thread is about to run kernel code that may take locks. False if it was killed before it got here.
    public static bool BeginKernelOp(Thread* t)
    {
        SpinLock* sl = Locks.SchedLock();
        ulong f = Lock.Acquire(sl);
        bool ok = t->State != ThreadState.Dead;
        if (ok) t->InKernel = 1;
        Lock.Release(sl, f);
        return ok;
    }

    // Call with NO lock held. True = a kill arrived meanwhile: the thread is Dead now, the caller must Yield forever.
    public static bool EndKernelOp(Thread* t)
    {
        SpinLock* sl = Locks.SchedLock();
        ulong f = Lock.Acquire(sl);
        t->InKernel = 0;
        bool kill = t->KillPending != 0;
        if (kill) t->State = ThreadState.Dead;
        Lock.Release(sl, f);
        return kill;
    }

    // ------------------------------------------------------------ diagnostics

    public static bool Info(uint index, ulong* id, uint* state)
    {
        if (!Ready) return false;
        SpinLock* sl = Locks.SchedLock();
        ulong f = Lock.Acquire(sl);

        Thread* found = null;
        uint i = 0;
        Thread* t = list;
        do
        {
            if (i == index) { found = t; break; }
            i++;
            t = t->Next;
        } while (t != list);
        if (found == null && i == index) found = Cpu.Bsp->Idle;

        if (found != null) { *id = found->Id; *state = (uint)found->State; }
        Lock.Release(sl, f);
        return found != null;
    }

    public static void Panic(string msg)
    {
        Cpu.Cli();
        Cpu.Panicking = true;                    // console lock and mutexes are skipped from here on
        Cpu.IrqEnter();
        Cpu.HaltOthers();
        Gfx.Fg = Gfx.Color(255, 80, 80);
        Efi.Print("\n*** KERNEL PANIC: "); Efi.Print(msg); Efi.Print("\n");
        Efi.Halt();
    }
}
