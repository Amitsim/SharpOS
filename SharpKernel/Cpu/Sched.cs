// Sched.cs - preemptive scheduler, SMP-correct. per-CPU run queues, per-CPU sleeper lists, tickless.
// See KERNEL_CPU_RULES.md.
//
// Model
//  - Every CPU has a run queue (PerCpu.RqHead/RqTail) and a list of sleepers sorted by wake time
//    (PerCpu.TimerHead). Both are protected by that CPU's PerCpu.RqLock. The same lock protects State, Queued
//    and InTimer of every thread whose Home is that CPU. A Running thread always has Home = the CPU it runs on.
//  - LockHome(t) takes the lock of t's Home and re-checks it: a thief may move a thread between the read and the lock.
//  - Lock order: WaitQueue.Guard -> PerCpu.RqLock. Schedule() holds only its own RqLock and never takes a Guard
//    (NotifyService, which does, is called before it locks). IpiLock and ConsoleLock are leaves.
//  - A thread is OnCpu = 1 from the moment a CPU picks it until that CPU has left its stack (the ISR exit stub
//    clears it through PerCpu.PrevOnCpu). Pickers skip OnCpu threads that are not "cur"; Reap never frees them.
//  - A CPU with an empty queue steals from the others (TrySteal: trylock, one victim lock at a time, so no lock
//    ordering problem). Stealing turns Ready straight into Running under the victim's lock.
//  - Waking a thread puts it on its Home queue and pokes (IPI) the Home CPU, plus one idle CPU to steal it.
//
// Timer (Apic.Tickless): a CPU's one-shot timer is armed only when that CPU must be woken: for its next sleeper,
// or for a preemption slice when it has another thread queued or runs a user thread (Info page refresh).
// An idle CPU without sleepers has its timer off and sleeps in hlt until an IPI or a device interrupt.
// Before Apic.StartTickless() the LAPIC still ticks at 100 Hz and Apic.ArmAt/Disarm do nothing: same code, coarser wakeups.
//
// Sleepers are a sorted intrusive list per CPU, not a heap: n is the number of sleepers homed on one CPU
// (a handful), insertion is O(n), there is no allocation and no capacity limit.
//
// Dead threads: Exit/UserFault/EndKernelOp leave the thread Dead while it still runs; Schedule notices (cur Dead)
// and wakes the service thread (Keyboard.InputThread), which calls Reap. Kill of a thread that is not running
// does the same after it has unlinked the thread from its run queue / sleeper list.
//
// Waking and killing (user threads run kernel code on their own stack, see Syscall.cs):
//   Park(q)      the current thread queues itself on q and becomes Blocked; the caller then releases whatever
//                lock protects the wake condition and calls Yield().
//   Wake(q, t)   makes t Ready if it is parked on q.
//   Kill(q, t)   t dies. If t is inside the kernel (InKernel != 0, it may hold a lock) it is only flagged
//                (KillPending) and dies itself at EndKernelOp; otherwise it is marked Dead on the spot.

enum ThreadState : uint { Ready, Running, Blocked, Sleeping, Dead }

unsafe struct Thread
{
    public ulong Rsp;
    public Thread* Next;           // list of all threads (Reap, Info)
    public Thread* WaitNext;
    public ulong Id;
    public ThreadState State;
    public ulong WakeTick;         // unused, kept for old callers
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
    public uint InKernel;          // 1 between BeginKernelOp and EndKernelOp
    public uint KillPending;       // a kill arrived while InKernel

    // all guarded by the RqLock of Home
    public ulong WakeTsc;          // Sleeping: TSC value at which to wake
    public Thread* QNext, QPrev;   // run queue of Home
    public Thread* TNext;          // sleeper list of Home
    public uint Home;              // CPU whose queues and lock own this thread
    public uint Queued, InTimer, Pad2;
}

static unsafe class Sched
{
    public const ulong StackPages = 8;
    public const ulong SliceMs = 10;                                     // preemption quantum

    public static bool Ready;
    public static Thread* Current => Cpu.CurrentThread();               // the thread running on THIS cpu
    public static bool NeedResched => Cpu.This()->NeedResched != 0;     // read-only; wakes set the per-CPU flag
    public static ulong Created;                                         // under SchedLock
    public static uint ServicePending;                                   // under KeyboardQueue()->Guard

    // Context switches to non-idle threads, summed over the CPUs.
    public static ulong Switches
    {
        get
        {
            ulong n = 0;
            for (uint i = 0; i < Cpu.Count; i++) n += Cpu.Table[i]->Switches;
            return n;
        }
    }

    static Thread* list;                                                 // all threads, under SchedLock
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

    // ------------------------------------------------------------ per-CPU queues (RqLock of the CPU held)

    static void QPush(PerCpu* c, Thread* t)
    {
        t->QNext = null;
        t->QPrev = c->RqTail;
        if (c->RqTail != null) c->RqTail->QNext = t; else c->RqHead = t;
        c->RqTail = t;
        c->RqLen++;
        t->Queued = 1;
    }

    static void QRemove(PerCpu* c, Thread* t)
    {
        if (t->QPrev != null) t->QPrev->QNext = t->QNext; else c->RqHead = t->QNext;
        if (t->QNext != null) t->QNext->QPrev = t->QPrev; else c->RqTail = t->QPrev;
        t->QNext = null;
        t->QPrev = null;
        c->RqLen--;
        t->Queued = 0;
    }

    static void TInsert(PerCpu* c, Thread* t)
    {
        Thread** pp = &c->TimerHead;
        while (*pp != null && (*pp)->WakeTsc <= t->WakeTsc) pp = &(*pp)->TNext;
        t->TNext = *pp;
        *pp = t;
        t->InTimer = 1;
    }

    static void TRemove(PerCpu* c, Thread* t)
    {
        Thread** pp = &c->TimerHead;
        while (*pp != null)
        {
            if (*pp == t) { *pp = t->TNext; break; }
            pp = &(*pp)->TNext;
        }
        t->TNext = null;
        t->InTimer = 0;
    }

    // c = the locked queue of t->Home. t becomes Ready and queued (idle threads are never queued).
    static void MakeReadyLocked(PerCpu* c, Thread* t)
    {
        t->State = ThreadState.Ready;
        if (t->Queued == 0 && t->IsIdle == 0) QPush(c, t);
    }

    // Locks the queue of t's Home CPU. The returned CPU is the one whose RqLock is held (flags in *f).
    static PerCpu* LockHome(Thread* t, ulong* f)
    {
        while (true)
        {
            uint h = t->Home;
            PerCpu* c = Cpu.Table[h];
            ulong fl = Lock.Acquire(&c->RqLock);
            if (t->Home == h) { *f = fl; return c; }
            Lock.Release(&c->RqLock, fl);
        }
    }

    static void SetState(Thread* t, ThreadState s)
    {
        ulong f = 0;
        PerCpu* c = LockHome(t, &f);
        t->State = s;
        Lock.Release(&c->RqLock, f);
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
        b->Home = 0;

        Thread* i = Make((void*)(delegate*<ulong, void>)&IdleThread, 0);
        if (i == null) { Heap.Free(b); return false; }
        i->Id = 1;
        i->IsIdle = 1;
        i->Home = 0;

        SpinLock* sl = Locks.SchedLock();
        ulong f = Lock.Acquire(sl);
        boot = b; list = b;
        pc->Current = b; pc->Idle = i; pc->Cr3 = Cpu.Cr3(); pc->Idling = 0;
        nextId = 2;
        Ready = true;
        Lock.Release(sl, f);
        return true;
    }

    static void Register(Thread* t)
    {
        SpinLock* sl = Locks.SchedLock();
        ulong f = Lock.Acquire(sl);
        t->Id = nextId++;
        t->Next = list->Next;
        list->Next = t;
        Created++;
        Lock.Release(sl, f);
    }

    // The CPU with the least work: an idle one, else the shortest queue (a running thread counts as one).
    static uint PickHome()
    {
        uint best = 0, bestLoad = 0xFFFFFFFF;
        for (uint i = 0; i < Cpu.Count; i++)
        {
            PerCpu* c = Cpu.Table[i];
            uint load = c->RqLen + (c->Idling != 0 ? 0u : 1u);
            if (load < bestLoad) { bestLoad = load; best = i; }
        }
        return best;
    }

    // A new thread (already in the all-threads list) becomes runnable on the least loaded CPU.
    static void StartThread(Thread* t)
    {
        t->Home = PickHome();
        ulong f = 0;
        PerCpu* c = LockHome(t, &f);
        uint home = t->Home;
        MakeReadyLocked(c, t);
        Lock.Release(&c->RqLock, f);
        Poke(home);
    }

    public static Thread* Create(void* entry, ulong arg)
    {
        if (!Ready) return null;
        Reap();

        Thread* t = Make(entry, arg);
        if (t == null) return null;

        Register(t);
        StartThread(t);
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

        Register(t);
        StartThread(t);
        return t;
    }

    // BSP, thread context. The AP's boot stack becomes its idle thread's stack; the first interrupt saves its frame.
    // The caller sets Home to the AP's CPU id.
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

        SetState(t, ThreadState.Dead);
        while (true) Yield();                          // Schedule sees "cur is Dead" and wakes the reaper
    }

    // Frees Dead threads (stack + struct). Thread context only. A thread that is still OnCpu (another CPU has
    // not left its stack yet, or it is the caller itself) is skipped and picked up by a later call.
    // Returns true if a Dead thread is still draining (its CPU has not left its stack yet): the caller must look
    // again soon, because nobody will notify it when OnCpu drops to 0.
    public static bool Reap()
    {
        if (!Ready) return false;
        SpinLock* sl = Locks.SchedLock();

        while (true)
        {
            Thread* dead = null;
            bool pending = false;
            ulong f = Lock.Acquire(sl);
            Thread* prev = list;
            Thread* t = list->Next;
            while (t != list)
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
            Lock.Release(sl, f);

            if (dead == null) return pending;
            Proc* proc = dead->Proc;
            if (proc != null) { Rings.Unregister(proc); proc->Main = null; }
            KStack.Free(dead->StackGuard, dead->StackPages);
            Heap.Free(dead);
            if (proc != null) Procs.Destroy(proc);
        }
    }

    // ------------------------------------------------------------ the service thread

    // A thread died (or a key event arrived, see Keyboard.Emit): wake Keyboard.InputThread. Any context.
    public static void NotifyService()
    {
        WaitQueue* q = Locks.KeyboardQueue();
        ulong f = Lock.Acquire(&q->Guard);
        ServicePending = 1;
        WakeAllLocked(q);
        Lock.Release(&q->Guard, f);
    }

    // ------------------------------------------------------------ IPIs and wake-ups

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

    // A thread homed on `home` just became Ready (no RqLock held; a wait queue Guard may be). Make sure a CPU runs
    // it soon: the home CPU re-evaluates (an idle one runs it, a busy one arms its slice timer / switches), and one
    // idle CPU is asked to steal it. Any context.
    static void Poke(uint home)
    {
        ulong fl = Cpu.SaveFlags();
        Cpu.Cli();                                   // our CPU id must not change under us
        PerCpu* me = Cpu.This();
        PerCpu* h = Cpu.Table[home];
        if (h == me)
        {
            if (Cpu.IrqDepth != 0) me->NeedResched = 1;      // Schedule runs when this interrupt returns
            else ArmSelf(me, me->Current);                    // thread context: make sure a slice timer is running
        }
        else
        {
            Apic.SendIpi(h->ApicId, (byte)Cpu.VecResched);
            if (h->Idling == 0)
            {
                for (uint i = 0; i < Cpu.Count; i++)
                {
                    PerCpu* o = Cpu.Table[i];
                    if (o != me && o != h && o->Idling != 0) { Apic.SendIpi(o->ApicId, (byte)Cpu.VecResched); break; }
                }
            }
        }
        Cpu.RestoreFlags(fl);
    }

    // The thread is parked on a wait queue whose Guard the caller holds. Blocked -> Ready, queued on its Home.
    static void WakeThread(Thread* t)
    {
        ulong f = 0;
        PerCpu* c = LockHome(t, &f);
        uint home = t->Home;
        bool did = false;
        if (t->State == ThreadState.Blocked) { MakeReadyLocked(c, t); did = true; }
        Lock.Release(&c->RqLock, f);
        if (did) Poke(home);
    }

    // ------------------------------------------------------------ the scheduler proper

    // RqLock held. First Ready thread in the queue that no other CPU is still running ("cur" is ours: may be picked again).
    static Thread* PopLocal(PerCpu* pc, Thread* cur)
    {
        Thread* t = pc->RqHead;
        while (t != null)
        {
            Thread* n = t->QNext;
            if (t->State != ThreadState.Ready) QRemove(pc, t);                  // stale entry: drop it
            else if (t->OnCpu == 0 || t == cur)
            {
                QRemove(pc, t);
                t->State = ThreadState.Running;
                t->OnCpu = 1; t->CpuId = pc->Id; t->Home = pc->Id;              // all under the lock a killer would take
                return t;
            }
            t = n;
        }
        return null;
    }

    // No lock held. Takes a Ready thread from another CPU's queue (the newest one, so the victim keeps its order).
    static Thread* TrySteal(PerCpu* me)
    {
        uint n = Cpu.Count;
        for (uint k = 1; k < n; k++)
        {
            PerCpu* v = Cpu.Table[(me->Id + k) % n];
            if (v->RqLen == 0) continue;
            ulong f = 0;
            if (!Lock.TryAcquire(&v->RqLock, &f)) continue;

            Thread* got = null;
            for (Thread* t = v->RqTail; t != null; t = t->QPrev)
            {
                if (t->State != ThreadState.Ready || t->OnCpu != 0) continue;
                QRemove(v, t);
                t->State = ThreadState.Running;
                t->OnCpu = 1; t->CpuId = me->Id; t->Home = me->Id;
                got = t;
                break;
            }
            Lock.Release(&v->RqLock, f);
            if (got != null) return got;
        }
        return null;
    }

    // RqLock of pc held, running on pc. Programs this CPU's timer for whatever needs it next, or switches it off.
    static void ArmLocked(PerCpu* pc, Thread* running)
    {
        if (!Apic.Tickless) return;
        ulong dl = 0;
        if (running->IsIdle == 0 && (pc->RqLen != 0 || running->IsUser != 0))
            dl = Cpu.Rdtsc() + SliceMs * Clock.Khz;                             // preemption slice / Info page refresh
        Thread* s = pc->TimerHead;
        if (s != null && (dl == 0 || s->WakeTsc < dl)) dl = s->WakeTsc;
        pc->Deadline = dl;
        if (dl == 0) Apic.Disarm(); else Apic.ArmAt(dl);
    }

    static void ArmSelf(PerCpu* pc, Thread* running)
    {
        ulong f = Lock.Acquire(&pc->RqLock);
        ArmLocked(pc, running);
        Lock.Release(&pc->RqLock, f);
    }

    // Called from Dispatch with interrupts off. Returns the frame to resume.
    public static ulong Schedule(InterruptFrame* f)
    {
        PerCpu* pc = Cpu.This();
        Thread* cur = pc->Current;
        cur->Rsp = (ulong)f;

        if (cur->State == ThreadState.Dead && cur->IsIdle == 0) NotifyService();    // somebody has to reap it

        ulong fl = Lock.Acquire(&pc->RqLock);
        ulong now = Cpu.Rdtsc();

        while (pc->TimerHead != null && pc->TimerHead->WakeTsc <= now)              // sleepers whose time has come
        {
            Thread* s = pc->TimerHead;
            pc->TimerHead = s->TNext;
            s->TNext = null;
            s->InTimer = 0;
            if (s->State == ThreadState.Sleeping) MakeReadyLocked(pc, s);
        }

        if (cur->State == ThreadState.Running)
        {
            cur->State = ThreadState.Ready;
            if (cur->IsIdle == 0 && cur->Queued == 0) QPush(pc, cur);              // back of the line
        }

        Thread* next = PopLocal(pc, cur);
        Lock.Release(&pc->RqLock, fl);

        if (next == null) next = TrySteal(pc);
        if (next == null)
        {
            next = pc->Idle;
            next->State = ThreadState.Running;
            next->OnCpu = 1;
            next->CpuId = pc->Id;
        }

        if (next != cur)
        {
            pc->PrevOnCpu = &cur->OnCpu;             // stays 1 until the ISR exit has left cur's stack
            if (next->IsIdle == 0) pc->Switches++;
        }
        pc->Current = next;
        pc->Idling = next->IsIdle;

        if (next->Pml4 != pc->Cr3) Paging.Load(pc, next->Pml4);
        if (next->FsBase != pc->CurFs) { Cpu.Wrmsr(0xC0000100, next->FsBase); pc->CurFs = next->FsBase; }
        Cpu.SetKernelStack(next->KernelStackTop);
        pc->NeedResched = 0;

        if (next->IsUser != 0) global::Info.Update();        // a user thread reading the info page sees fresh time
        ArmSelf(pc, next);
        return next->Rsp;
    }

    public static void Yield()
    {
        if (Ready) Cpu.SoftYield();
    }

    // ------------------------------------------------------------ sleeping and waiting

    // Sleeps at least ms milliseconds (tick-granular until Apic.StartTickless()).
    public static void SleepMs(uint ms)
    {
        if (!Ready) return;
        if (Cpu.IrqDepth != 0 || (Cpu.SaveFlags() & 0x200) == 0) Panic("sleep with interrupts off");
        if (ms == 0) { Yield(); return; }

        Thread* t = Current;
        ulong wake = Cpu.Rdtsc() + (ulong)ms * Clock.Khz;
        ulong f = 0;
        PerCpu* c = LockHome(t, &f);
        t->WakeTsc = wake;
        t->State = ThreadState.Sleeping;
        TInsert(c, t);
        Lock.Release(&c->RqLock, f);
        Yield();                                     // Schedule runs on this CPU and arms the timer for the new sleeper
    }

    public static void SleepTicks(uint ticks) => SleepMs(ticks * 10);

    public static void Sleep(uint ms)
    {
        if (!Ready)
        {
            ulong n = Clock.Khz * ms;
            ulong s = Cpu.Rdtsc();
            while (Cpu.Rdtsc() - s < n) { }
            return;
        }
        SleepMs(ms);
    }

    // Enqueues the current thread on q (q->Guard held, flags = what Lock.Acquire returned) and sleeps.
    public static void Wait(WaitQueue* q, ulong flags)
    {
        if (Cpu.IrqDepth != 0 || (flags & 0x200) == 0) Panic("blocking with interrupts off");

        Thread* t = Current;
        SetState(t, ThreadState.Blocked);
        t->WaitNext = null;
        if (q->Tail == null) q->Head = t; else q->Tail->WaitNext = t;
        q->Tail = t;

        Lock.Release(&q->Guard, flags);
        Yield();     // a waker on another CPU may already have made us Ready: Schedule then just keeps us running
    }

    // Both Wake*Locked need q->Guard held. Safe from interrupt context.
    public static void WakeAllLocked(WaitQueue* q)
    {
        Thread* t = q->Head;
        if (t == null) return;
        q->Head = null;
        q->Tail = null;
        while (t != null)
        {
            Thread* n = t->WaitNext;
            t->WaitNext = null;
            WakeThread(t);
            t = n;
        }
    }

    public static Thread* WakeOneLocked(WaitQueue* q)
    {
        Thread* t = q->Head;
        if (t == null) return null;
        q->Head = t->WaitNext;
        if (q->Head == null) q->Tail = null;
        t->WaitNext = null;
        WakeThread(t);
        return t;
    }

    // Thread context. Queues the current thread on q and marks it Blocked. The caller then releases the lock that
    // protects the wake condition and calls Yield(). If a waker got there first, Yield returns at once.
    public static void Park(WaitQueue* q)
    {
        ulong f = Lock.Acquire(&q->Guard);
        Thread* t = Current;
        SetState(t, ThreadState.Blocked);
        t->WaitNext = null;
        if (q->Tail == null) q->Head = t; else q->Tail->WaitNext = t;
        q->Tail = t;
        Lock.Release(&q->Guard, f);
    }

    // q->Guard held. Removes t from q if it heads it.
    static bool Dequeue(WaitQueue* q, Thread* t)
    {
        if (q->Head != t) return false;
        q->Head = t->WaitNext;
        if (q->Head == null) q->Tail = null;
        t->WaitNext = null;
        return true;
    }

    // Wakes t if it is parked on q. *slot is cleared under q->Guard, so a thread racing into ParkIf
    // either sees 0 and does not sleep, or is already queued and is woken here.
    public static void WakeClear(WaitQueue* q, Thread* t, ulong* slot)
    {
        ulong f = Lock.Acquire(&q->Guard);
        *slot = 0;
        if (Dequeue(q, t)) WakeThread(t);
        Lock.Release(&q->Guard, f);
    }

    // Queues the current thread on q and marks it Blocked, but only if *slot is still != 0.
    // true = queued: the caller must Yield() (no lock may be held). false = already woken, do not sleep.
    public static bool ParkIf(WaitQueue* q, ulong* slot)
    {
        Thread* t = Current;
        ulong f = Lock.Acquire(&q->Guard);
        if (*slot == 0 || t->KillPending != 0) { Lock.Release(&q->Guard, f); return false; }
        SetState(t, ThreadState.Blocked);
        t->WaitNext = null;
        if (q->Tail == null) q->Head = t; else q->Tail->WaitNext = t;
        q->Tail = t;
        Lock.Release(&q->Guard, f);
        return true;
    }

    public static void Wake(WaitQueue* q, Thread* t)
    {
        ulong f = Lock.Acquire(&q->Guard);
        if (Dequeue(q, t)) WakeThread(t);
        Lock.Release(&q->Guard, f);
    }

    // Kills t. parkq = the queue t may be parked on (Proc.Done), so a parked thread is pulled out of it.
    // Inside the kernel (it may hold a lock): only flagged, it dies itself at EndKernelOp / on its next check.
    // Otherwise Dead at once (unlinked from its queue / sleeper list), and the CPU running it is kicked so it
    // leaves the thread immediately.
    public static void Kill(WaitQueue* parkq, Thread* t)
    {
        uint kickCpu = 0xFFFFFFFF, pokeHome = 0xFFFFFFFF;
        bool died = false;

        ulong f = Lock.Acquire(&parkq->Guard);
        bool removed = Dequeue(parkq, t);

        ulong rf = 0;
        PerCpu* c = LockHome(t, &rf);
        if (t->State != ThreadState.Dead)
        {
            if (t->InKernel != 0)
            {
                t->KillPending = 1;
                if (removed && t->State == ThreadState.Blocked) { MakeReadyLocked(c, t); pokeHome = t->Home; }
            }
            else
            {
                t->State = ThreadState.Dead;
                if (t->Queued != 0) QRemove(c, t);
                if (t->InTimer != 0) TRemove(c, t);
                died = true;
                if (t->OnCpu != 0 && t->CpuId != Cpu.This()->Id) kickCpu = t->CpuId;
            }
        }
        Lock.Release(&c->RqLock, rf);
        Lock.Release(&parkq->Guard, f);

        if (kickCpu != 0xFFFFFFFF) KickCpu(kickCpu);
        if (pokeHome != 0xFFFFFFFF) Poke(pokeHome);
        if (died) NotifyService();
    }

    // The thread is about to run kernel code that may take locks. False if it was killed before it got here.
    public static bool BeginKernelOp(Thread* t)
    {
        ulong f = 0;
        PerCpu* c = LockHome(t, &f);
        bool ok = t->State != ThreadState.Dead;
        if (ok) t->InKernel = 1;
        Lock.Release(&c->RqLock, f);
        return ok;
    }

    // Call with NO lock held. True = a kill arrived meanwhile: the thread is Dead now, the caller must Yield forever.
    public static bool EndKernelOp(Thread* t)
    {
        ulong f = 0;
        PerCpu* c = LockHome(t, &f);
        t->InKernel = 0;
        bool kill = t->KillPending != 0;
        if (kill) t->State = ThreadState.Dead;
        Lock.Release(&c->RqLock, f);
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