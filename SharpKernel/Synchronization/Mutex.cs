using System.Runtime.InteropServices;
using SharpKernel.Console;
using SharpKernel.Cpu;

namespace SharpKernel.Synchronization;

/// <summary>
/// Non-recursive sleeping lock for thread-context synchronization.
/// Becomes a no-op before the scheduler starts or while executing inside an interrupt handler.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Mutex
{
    private const int SpinIterations = 400;

    public WaitQueue Queue;
    public Thread* Owner;

    /// <summary>Acquires <paramref name="mutex"/>, spinning briefly on SMP before sleeping on its wait queue.</summary>
    public static void Acquire(Mutex* mutex)
    {
        if (!Scheduler.IsReady || Processor.IrqDepth != 0)
        {
            return;
        }

        Thread* current = Scheduler.Current;

        while (true)
        {
            if (Processor.Count > 1)
            {
                for (int i = 0; i < SpinIterations && mutex->Owner != null; i++)
                {
                    Processor.Pause();
                }
            }

            ulong flags = SpinLock.Acquire(&mutex->Queue.Guard);
            if (mutex->Owner == null)
            {
                mutex->Owner = current;
                SpinLock.Release(&mutex->Queue.Guard, flags);
                return;
            }

            if (mutex->Owner == current)
            {
                SpinLock.Release(&mutex->Queue.Guard, flags);
                KernelConsole.Write("\nrecursive: ");
                KernelConsole.Write(Locks.GetName(mutex));
                KernelConsole.Write("  thread ");
                KernelConsole.WriteDecimal((uint)current->Id);
                KernelConsole.Write(current->IsUser != 0 ? " (user)\n" : " (kernel)\n");
                Scheduler.Panic("mutex: recursive acquire");
            }

            Scheduler.Wait(&mutex->Queue, flags);
        }
    }

    /// <summary>Releases <paramref name="mutex"/> and wakes one waiting thread if present.</summary>
    public static void Release(Mutex* mutex)
    {
        if (!Scheduler.IsReady || Processor.IrqDepth != 0)
        {
            return;
        }

        using (SpinLock.Enter(&mutex->Queue.Guard))
        {
            if (mutex->Owner == Scheduler.Current)
            {
                mutex->Owner = null;
                Scheduler.WakeOneLocked(&mutex->Queue);
            }
        }
    }

    /// <summary>
    /// Acquires <paramref name="mutex"/> and returns a scope that releases it on <see cref="MutexScope.Dispose"/>.
    /// </summary>
    public static MutexScope Enter(Mutex* mutex) => new(mutex);
}

/// <summary>
/// RAII guard for <see cref="Mutex"/> intended for <c>using</c> statements.
/// A <c>default</c> (null) scope is a harmless no-op.
/// </summary>
internal readonly unsafe ref struct MutexScope
{
    private readonly Mutex* _mutex;

    public MutexScope(Mutex* mutex)
    {
        _mutex = mutex;
        if (mutex != null)
        {
            Mutex.Acquire(mutex);
        }
    }

    /// <summary>Releases the guarded <see cref="Mutex"/> if non-null.</summary>
    public void Dispose()
    {
        if (_mutex != null)
        {
            Mutex.Release(_mutex);
        }
    }
}
