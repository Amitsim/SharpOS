// Global kernel locks packed into a single early-allocated page (64 bytes per slot).
//
// Lock ordering:
//   Mutexes   : Registry -> Heap -> PhysicalMemory / PageTable
//   SpinLocks : WaitQueue.Guard -> Scheduler -> Ipi -> Console (leaf)

using SharpKernel.Memory;

namespace SharpKernel.Synchronization;

/// <summary>Typed wrapper around a global kernel <see cref="Mutex"/> slot.</summary>
internal readonly unsafe struct MutexHandle
{
    private readonly Mutex* _mutex;

    public MutexHandle(Mutex* mutex) => _mutex = mutex;

    public Mutex* Pointer => _mutex;
    /// <summary>Acquires the mutex and returns a disposable scope that releases it.</summary>
    public MutexScope Enter() => Mutex.Enter(_mutex);
    /// <summary>Acquires the underlying mutex.</summary>
    public void Acquire() => Mutex.Acquire(_mutex);
    public void Release() => Mutex.Release(_mutex);

    public static implicit operator Mutex*(MutexHandle handle) => handle._mutex;
}

/// <summary>Typed wrapper around a global kernel <see cref="SpinLock"/> slot.</summary>
internal readonly unsafe struct SpinLockHandle
{
    private readonly SpinLock* _spinLock;

    public SpinLockHandle(SpinLock* spinLock) => _spinLock = spinLock;

    public SpinLock* Pointer => _spinLock;
    /// <summary>Acquires the spinlock and returns a disposable scope that releases it and restores interrupts.</summary>
    public SpinLockScope Enter() => SpinLock.Enter(_spinLock);
    /// <summary>Disables interrupts, acquires the spinlock, and returns saved RFLAGS.</summary>
    public ulong Acquire() => SpinLock.Acquire(_spinLock);
    public void Release(ulong savedFlags) => SpinLock.Release(_spinLock, savedFlags);

    public static implicit operator SpinLock*(SpinLockHandle handle) => handle._spinLock;
}

/// <summary>Global kernel synchronization locks packed into a single boot-allocated page.</summary>
internal static unsafe class Locks
{
    private static byte* s_lockPage;

    public static bool IsReady { get; private set; }

    /// <summary>Allocates and zeroes the global lock page.</summary>
    public static bool Initialize()
    {
        PhysicalAddress page = PhysicalMemoryAllocator.AllocatePage();
        if (page.IsZero)
        {
            return false;
        }

        PhysicalMemoryAllocator.ZeroPages(page, 1);
        s_lockPage = page.ToPointer<byte>();
        IsReady = true;
        return true;
    }

    public static MutexHandle PhysicalMemory => new((Mutex*)(s_lockPage + 0x000));
    public static MutexHandle Heap           => new((Mutex*)(s_lockPage + 0x040));
    public static MutexHandle PageTable      => new((Mutex*)(s_lockPage + 0x080));
    public static MutexHandle ConsoleMutex   => new((Mutex*)(s_lockPage + 0x0C0));
    public static WaitQueue*  KeyboardQueue  => (WaitQueue*)(s_lockPage + 0x100);
    public static SpinLockHandle Scheduler   => new((SpinLock*)(s_lockPage + 0x140));
    public static WaitQueue*  RingQueue      => (WaitQueue*)(s_lockPage + 0x1C0);
    public static MutexHandle Registry       => new((Mutex*)(s_lockPage + 0x200));
    public static SpinLockHandle ExitRecords => new((SpinLock*)(s_lockPage + 0x280));
    public static SpinLockHandle Console     => new((SpinLock*)(s_lockPage + 0x2C0));
    public static SpinLockHandle Ipi         => new((SpinLock*)(s_lockPage + 0x300));
    public static MutexHandle Input          => new((Mutex*)(s_lockPage + 0x340));
    public static MutexHandle Loader         => new((Mutex*)(s_lockPage + 0x380));
    // Lock order: ChannelGraph -> any single Channel mutex. Never take ChannelGraph while holding a Channel mutex.
    public static MutexHandle ChannelGraph   => new((Mutex*)(s_lockPage + 0x3C0));
    public static MutexHandle DeviceTable    => new((Mutex*)(s_lockPage + 0x400));

    internal static string GetName(Mutex* mutex)
    {
        ulong address = (ulong)mutex;
        ulong baseAddress = (ulong)s_lockPage;
        if (address < baseAddress || address >= baseAddress + 4096)
        {
            return "per-object (Channel or ProcessReference)";
        }

        return (address - baseAddress) switch
        {
            0x000 => "PhysicalMemory",
            0x040 => "Heap",
            0x080 => "PageTable",
            0x200 => "Registry",
            0x340 => "Input",
            0x380 => "Loader",
            0x3C0 => "ChannelGraph",
            0x400 => "DeviceTable",
            _ => "other global",
        };
    }
}
