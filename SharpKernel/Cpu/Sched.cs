// Sched.cs - preemptive round-robin scheduler. See KERNEL_CPU_RULES.md.
//
// - One CPU. Every thread, including idle, is switched in Dispatch via the frame it returns.
// - Blocked and Sleeping threads stay in the list and are skipped. Dead ones are freed by Reap().
// - The boot thread (id 0) is the list head and never exits. The idle thread is not in the list.

enum ThreadState : uint { Ready, Running, Blocked, Sleeping, Dead }

unsafe struct Thread
{
    public ulong Rsp;              // saved InterruptFrame* while not running
    public Thread* Next;           // circular list of all threads
    public Thread* WaitNext;       // link inside a WaitQueue
    public ulong Id;
    public ThreadState State;
    public ulong WakeTick;
    public ulong StackGuard, StackPages;
    public void* Entry;
    public ulong Arg;
    public ulong KernelStackTop;   // RSP0 / syscall stack while this thread runs
    public uint IsUser;
    public ulong Pml4;             // address space this thread runs in
    public Proc* Proc;             // owning process, null for kernel threads
    public ulong FsBase;           // FS_BASE (TLS pointer) written on switch-in; 0 for kernel threads
}

static unsafe class Sched
{
    public const ulong StackPages = 8;           // 32 KiB per thread, plus a guard page

    public static bool Ready;
    public static bool NeedResched;              // set by a wake-up inside an interrupt
    public static Thread* Current;
    public static ulong Switches, Created;

    static Thread* list;                         // head of the circular list = boot thread
    static Thread* boot;
    static Thread* idle;
    static ulong nextId;
    static ulong curFs;                          // what is currently in MSR 0xC0000100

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

    // Builds a thread whose first "interrupt return" lands in ThreadMain. NOT linked yet.
    static Thread* Make(void* entry, ulong arg)
    {
        Thread* t = (Thread*)Heap.AllocZero((ulong)sizeof(Thread));
        if (t == null) return null;

        ulong guard = 0, top = 0;
        if (!KStack.Alloc(StackPages, &guard, &top)) { Heap.Free(t); return null; }

        // Looks like a call just happened: [sp] = fake return address, 32 bytes shadow space,
        // sp % 16 == 8 as the ABI wants at function entry.
        ulong sp = top - 40;
        *(ulong*)sp = 0;

        InterruptFrame* fr = (InterruptFrame*)(sp - (ulong)sizeof(InterruptFrame));
        Heap.Fill(fr, 0, (ulong)sizeof(InterruptFrame));
        fr->Rip = (ulong)(void*)(delegate*<void>)&ThreadMain;
        fr->Cs = 0x08;
        fr->Rflags = 0x202;                      // interrupts on
        fr->Rsp = sp;
        fr->Ss = 0x10;

        // FPU/SSE image the common stub will restore on the first switch to this thread.
        ulong fx = ((ulong)fr - 512) & ~15UL;
        Heap.Fill((void*)fx, 0, 512);
        *(ushort*)fx = 0x037F;                   // FCW default
        *(uint*)(fx + 24) = 0x1F80;              // MXCSR default (all exceptions masked)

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

        Thread* b = (Thread*)Heap.AllocZero((ulong)sizeof(Thread));
        if (b == null) return false;
        b->Id = 0;
        b->State = ThreadState.Running;
        b->Next = b;
        b->StackGuard = KStack.Guard;
        b->StackPages = KStack.Pages;
        b->KernelStackTop = KStack.Top;
        b->Pml4 = Paging.Pml4;

        Thread* i = Make((void*)(delegate*<ulong, void>)&IdleThread, 0);
        if (i == null) { Heap.Free(b); return false; }
        i->Id = 1;

        SpinLock* sl = Locks.SchedLock();
        ulong f = Lock.Acquire(sl);
        boot = b; list = b; Current = b; idle = i;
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
        t->Next = list->Next;                    // insert right after the head
        list->Next = t;
        Created++;
        Lock.Release(sl, f);
        return t;
    }

    // Thread whose first "interrupt return" lands in ring 3 at rip with the given user stack.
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
        fr->Rcx = arg;                            // first argument, MS x64 convention

        ulong fx = ((ulong)fr - 512) & ~15UL;     // FPU image the common stub restores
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

        while (true) Yield();                    // never scheduled again
    }

    // Frees Dead threads (stack + struct). Thread context only. Create() calls it too.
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
                if (t->State == ThreadState.Dead && t != Current)
                {
                    prev->Next = t->Next;        // t->Next stays valid for anyone still walking from t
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

    // ------------------------------------------------------------ the scheduler proper

    static Thread* Pick(Thread* cur)
    {
        // wake sleepers whose time has come
        Thread* t = list;
        do
        {
            if (t->State == ThreadState.Sleeping && Cpu.Ticks >= t->WakeTick) t->State = ThreadState.Ready;
            t = t->Next;
        } while (t != list);

        // round robin: first Ready thread after cur (cur itself comes last)
        Thread* start = cur == idle ? list : cur->Next;
        t = start;
        do
        {
            if (t->State == ThreadState.Ready) return t;
            t = t->Next;
        } while (t != start);

        return idle;
    }

    // Called from Dispatch with interrupts off. Returns the frame to resume.
    public static ulong Schedule(InterruptFrame* f)
    {
        SpinLock* sl = Locks.SchedLock();
        ulong fl = Lock.Acquire(sl);

        Thread* cur = Current;
        cur->Rsp = (ulong)f;
        if (cur->State == ThreadState.Running) cur->State = ThreadState.Ready;   // preempted/yielded

        Thread* next = Pick(cur);
        next->State = ThreadState.Running;
        if (next != cur) { Current = next; Switches++; }
        if (next->Pml4 != cur->Pml4) Cpu.WriteCr3(next->Pml4);
        if (next->FsBase != curFs) { Cpu.Wrmsr(0xC0000100, next->FsBase); curFs = next->FsBase; }
        Cpu.SetKernelStack(next->KernelStackTop);
        NeedResched = false;

        Lock.Release(sl, fl);
        return next->Rsp;
    }

    public static void Yield()
    {
        if (Ready) Cpu.SoftYield();
    }

    // ------------------------------------------------------------ sleeping and waiting

    // Wakes at the start of tick (Cpu.Ticks + ticks). One tick = 10 ms.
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

    // Sleeps at least ms milliseconds (resolution 10 ms).
    public static void Sleep(uint ms)
    {
        if (!Ready)                              // early boot: nothing else to run
        {
            ulong n = (Apic.TscKhz != 0 ? Apic.TscKhz : 2000000UL) * ms;
            ulong s = Cpu.Rdtsc();
            while (Cpu.Rdtsc() - s < n) { }
            return;
        }
        SleepTicks((ms + 9) / 10 + 1);
    }

    // q->Guard must be held; flags is what Lock.Acquire returned for it. Queues the current
    // thread, drops the guard and sleeps until WakeAllLocked/WakeOneLocked. No lost wake-ups:
    // the waker needs the same guard, so it can only run after we are queued.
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
        Yield();
    }

    // Both Wake* need q->Guard held. Safe from interrupt context (the guard is a spinlock).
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
        if (Cpu.IrqDepth != 0) NeedResched = true;
        Lock.Release(sl, sf);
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
        if (Cpu.IrqDepth != 0) NeedResched = true;
        Lock.Release(sl, sf);
        return t;
    }

    // Syscall/interrupt context: queue the current thread and mark it Blocked. The caller must return
    // true so Dispatch calls Schedule. No Yield here: the switch happens when Dispatch returns.
    public static void BlockCurrentIrq(WaitQueue* q)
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

    // Worker, thread context. Ends a batch: wakes `app` if it waits in q, then applies at most one
    // post-action (kill, or sleep). One CPU: while the worker runs, app is never Running.
    public static void Complete(WaitQueue* q, Thread* app, bool kill, ulong sleepTicks)
    {
        ulong f = Lock.Acquire(&q->Guard);
        SpinLock* sl = Locks.SchedLock();
        ulong sf = Lock.Acquire(sl);

        if (q->Head == app)                       // at most one waiter: the process's main thread
        {
            q->Head = null; q->Tail = null; app->WaitNext = null;
            if (app->State == ThreadState.Blocked) app->State = ThreadState.Ready;
        }
        if (app->State != ThreadState.Dead)
        {
            if (kill) app->State = ThreadState.Dead;
            else if (sleepTicks != 0) { app->WakeTick = Cpu.Ticks + sleepTicks; app->State = ThreadState.Sleeping; }
        }
        Lock.Release(sl, sf);
        Lock.Release(&q->Guard, f);
    }

    // ------------------------------------------------------------ diagnostics

    // index 0.. walks the list, the idle thread comes last. False past the end.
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
        if (found == null && i == index) found = idle;

        if (found != null) { *id = found->Id; *state = (uint)found->State; }
        Lock.Release(sl, f);
        return found != null;
    }

    public static void Panic(string msg)
    {
        Cpu.Cli();
        Cpu.IrqDepth++;                          // locks are skipped from here on: the screen is ours
        Gfx.Fg = Gfx.Color(255, 80, 80);
        Efi.Print("\n*** KERNEL PANIC: "); Efi.Print(msg); Efi.Print("\n");
        Efi.Halt();
    }
}