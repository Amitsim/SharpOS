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

    public static bool TryAcquire(SpinLock* l, ulong* flags)
    {
        ulong f = Cpu.SaveFlags();
        Cpu.Cli();
        if (Cpu.Xchg(&l->Locked, 1) != 0) { Cpu.RestoreFlags(f); return false; }
        *flags = f;
        return true;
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

// Sleeping lock for data shared between threads only. Not recursive. No-op before the scheduler runs and in
// interrupt context.
//
// Acquire spins for a short while first (critical sections are short and the owner is usually running on
// another CPU), then sleeps. Release does NOT hand the mutex to the longest waiter: it frees it and wakes one
// waiter, which competes again. Handing it over made every contended acquire cost a context switch
// (a lock convoy); now a running thread can take it immediately.
unsafe struct Mutex
{
    public WaitQueue Q;
    public Thread* Owner;

    const int SpinIters = 400;

    public static void Acquire(Mutex* m)
    {
        if (!Sched.Ready || Cpu.IrqDepth != 0) return;
        Thread* me = Sched.Current;

        while (true)
        {
            if (Cpu.Count > 1)
                for (int i = 0; i < SpinIters && m->Owner != null; i++) Cpu.Pause();

            ulong f = Lock.Acquire(&m->Q.Guard);
            if (m->Owner == null) { m->Owner = me; Lock.Release(&m->Q.Guard, f); return; }
            if (m->Owner == me)
        {
            Lock.Release(&m->Q.Guard, f);
            Efi.Print("\nrecursive: "); Efi.Print(Locks.NameOf(m));
            Efi.Print("  thread "); Efi.PrintDec((uint)me->Id);
            Efi.Print(me->IsUser != 0 ? " (user)\n" : " (kernel)\n");
            Sched.Panic("mutex: recursive acquire");
        }

            Sched.Wait(&m->Q, f);           // returns after Release woke us (or spuriously): look again
        }
    }

    public static void Release(Mutex* m)
    {
        if (!Sched.Ready || Cpu.IrqDepth != 0) return;

        ulong f = Lock.Acquire(&m->Q.Guard);
        if (m->Owner == Sched.Current)      // stray releases are ignored
        {
            m->Owner = null;
            Sched.WakeOneLocked(&m->Q);     // one waiter, or nobody
        }
        Lock.Release(&m->Q.Guard, f);
    }
}
