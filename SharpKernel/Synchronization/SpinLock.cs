using System.Runtime.InteropServices;
using SharpKernel.Cpu;

namespace SharpKernel.Synchronization;

/// <summary>
/// Interrupt-disabling spinlock for short critical sections and ISR-shared state.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct SpinLock
{
    public uint Locked;

    public static ulong Acquire(SpinLock* spinLock)
    {
        ulong flags = Processor.SaveFlags();
        Processor.Cli();
        while (Processor.Xchg(&spinLock->Locked, 1) != 0)
        {
            Processor.Pause();
        }
        return flags;
    }

    public static void Release(SpinLock* spinLock, ulong savedFlags)
    {
        spinLock->Locked = 0;
        Processor.RestoreFlags(savedFlags);
    }

    public static bool TryAcquire(SpinLock* spinLock, out ulong savedFlags)
    {
        ulong flags = Processor.SaveFlags();
        Processor.Cli();
        if (Processor.Xchg(&spinLock->Locked, 1) != 0)
        {
            Processor.RestoreFlags(flags);
            savedFlags = 0;
            return false;
        }

        savedFlags = flags;
        return true;
    }

    /// <summary>
    /// Acquires <paramref name="spinLock"/> and returns a scope that releases it on <see cref="SpinLockScope.Dispose"/>.
    /// </summary>
    public static SpinLockScope Enter(SpinLock* spinLock) => new(spinLock);
}

/// <summary>
/// RAII guard for <see cref="SpinLock"/> intended for <c>using</c> statements.
/// A <c>default</c> (null) scope is a harmless no-op.
/// </summary>
public readonly unsafe ref struct SpinLockScope
{
    private readonly SpinLock* _spinLock;
    private readonly ulong _savedFlags;

    public SpinLockScope(SpinLock* spinLock)
    {
        _spinLock = spinLock;
        _savedFlags = spinLock != null ? SpinLock.Acquire(spinLock) : 0;
    }

    public void Dispose()
    {
        if (_spinLock != null)
        {
            SpinLock.Release(_spinLock, _savedFlags);
        }
    }
}

/// <summary>
/// Intrusive FIFO wait queue protected by an interrupt-safe <see cref="SpinLock"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct WaitQueue
{
    public SpinLock Guard;
    public Thread* Head;
    public Thread* Tail;
}
