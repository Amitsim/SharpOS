// Sync.cs - SpinLock, WaitQueue, Mutex. See KERNEL_RULES.md.

using System.Threading;

unsafe struct SpinLock
{
    public uint Locked;
}

static unsafe class Lock
{
    // Disables interrupts, takes the lock. Returns the previous RFLAGS: pass it to Release.
    public static ulong Acquire(SpinLock* l)
    {
        ulong flags = Cpu.SaveFlags();
        Cpu.Cli();
        while (Cpu.Xchg(&l->Locked, 1) != 0) Cpu.Pause();
        return flags;
    }

    public static void Release(SpinLock* l, ulong flags)
    {
        l->Locked = 0;
        Cpu.RestoreFlags(flags);        // interrupts come back on only if they were on before
    }
}

// Threads sleeping until something happens. Guard protects the queue AND whatever condition
// the sleepers are waiting for: check the condition under Guard, then Sched.Wait().
unsafe struct WaitQueue
{
    public SpinLock Guard;
    public Thread* Head;
    public Thread* Tail;
}

// Sleeping lock for data shared between threads only. Not recursive. Release hands the
// mutex directly to the longest waiter. No-op before the scheduler runs and in interrupt context.
unsafe struct Mutex
{
    public WaitQueue Q;
    public Thread* Owner;

    public static void Acquire(Mutex* m)
    {
        if (!Sched.Ready || Cpu.IrqDepth != 0) return;
        Thread* me = Sched.Current;

        ulong f = Lock.Acquire(&m->Q.Guard);
        if (m->Owner == null) { m->Owner = me; Lock.Release(&m->Q.Guard, f); return; }
        if (m->Owner == me) { Lock.Release(&m->Q.Guard, f); Sched.Panic("mutex: recursive acquire"); }

        Sched.Wait(&m->Q, f);               // returns once Release() made us the owner
    }

    public static void Release(Mutex* m)
    {
        if (!Sched.Ready || Cpu.IrqDepth != 0) return;

        ulong f = Lock.Acquire(&m->Q.Guard);
        if (m->Owner == Sched.Current)      // stray releases are ignored
            m->Owner = Sched.WakeOneLocked(&m->Q);      // next waiter, or null
        Lock.Release(&m->Q.Guard, f);
    }
}