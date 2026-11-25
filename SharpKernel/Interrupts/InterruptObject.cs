// MSI-X interrupt bindings backed by a fixed pool of vector descriptors allocated once at boot.
//
// Lock order: Locks.DeviceTable -> InterruptObject._lock -> Process.DoneQueue.Guard -> RunQueueLock -> IpiLock.

using System.Runtime.InteropServices;
using SharpKernel.Abi;
using SharpKernel.Devices;
using SharpKernel.Handles;
using SharpKernel.Memory;
using SharpKernel.Processes;
using SharpKernel.Synchronization;

namespace SharpKernel.Interrupts;

[StructLayout(LayoutKind.Sequential)]
public unsafe struct InterruptObject
{
    public const uint FirstVector = 64;
    public const uint VectorCount = 64;     // 0x40..0x7F (< 128 so ISR stubs can use push imm8)
    public const ulong StubBaseOffset = 0x900;

    private static InterruptObject* s_pool;
    public static ulong StrayCount { get; set; }

    private SpinLock _lock;                 // Guards all fields below; acquired from ISR context
    private bool _isBound;
    private uint _generation;               // Incremented on unbind to invalidate stale handles
    private uint _pendingCount;             // Saturates at 0x7FFFFFFF
    private uint _vector;
    private uint _msixEntry;
    private WaiterSlot _waiter;
    private PciDevice* _device;
    private ulong _totalCount;

    public readonly uint Vector => _vector;
    public readonly uint Generation => _generation;
    public readonly uint PendingCount => _pendingCount;

    private SpinLockScope EnterLock()
    {
        fixed (SpinLock* spinLock = &_lock)
        {
            return SpinLock.Enter(spinLock);
        }
    }

    public static bool Initialize()
    {
        s_pool = KernelHeap.AllocateZeroed<InterruptObject>(VectorCount);
        if (s_pool == null)
        {
            return false;
        }

        for (uint i = 0; i < VectorCount; i++)
        {
            s_pool[i]._vector = FirstVector + i;
        }

        return true;
    }

    public static InterruptObject* FromVector(uint vector) => s_pool + (vector - FirstVector);

    /// <summary>
    /// Interrupt-context vector handler called before EOI. Must not allocate or take sleeping locks.
    /// </summary>
    public static void DispatchVector(uint vector)
    {
        if (s_pool == null)
        {
            return;
        }

        InterruptObject* irq = FromVector(vector);
        using (irq->EnterLock())
        {
            if (!irq->_isBound)
            {
                StrayCount++;
                return;
            }

            if (irq->_pendingCount < 0x7FFFFFFF)
            {
                irq->_pendingCount++;
            }

            irq->_totalCount++;
            irq->_waiter.WakeAndClear();
        }
    }

    public static InterruptObject* Allocate(PciDevice* device, uint msixEntry)
    {
        if (s_pool == null)
        {
            return null;
        }

        for (uint i = 0; i < VectorCount; i++)
        {
            InterruptObject* irq = s_pool + i;
            if (irq->_isBound)
            {
                continue;
            }

            using (irq->EnterLock())
            {
                irq->_isBound = true;
                irq->_pendingCount = 0;
                irq->_waiter = default;
                irq->_device = device;
                irq->_msixEntry = msixEntry;
                return irq;
            }
        }

        return null;
    }

    public void Release()
    {
        using (EnterLock())
        {
            _isBound = false;
            _generation++;
            _pendingCount = 0;
            _device = null;
            _waiter.WakeAndClear();
        }
    }

    public static int Acknowledge(Process* process, ulong slot)
    {
        if (!process->Handles.TryGet(slot, HandleKind.Irq, out Handle* handle, out KernelStatus error))
        {
            return (int)error;
        }

        InterruptObject* irq = handle->AsIrq();
        using (irq->EnterLock())
        {
            if (!irq->_isBound || irq->_generation != handle->Generation)
            {
                return (int)KernelStatus.Closed;
            }

            int count = (int)irq->_pendingCount;
            irq->_pendingCount = 0;
            return count;
        }
    }

    public int ArmOrCheckReady(Process* waiter, uint expectedGeneration)
    {
        using (EnterLock())
        {
            if (!_isBound || _generation != expectedGeneration || _pendingCount != 0)
            {
                return 1;
            }

            return _waiter.Arm(waiter) ? 0 : (int)KernelStatus.Busy;
        }
    }

    public void CancelWait(Process* waiter)
    {
        using (EnterLock())
        {
            _waiter.Cancel(waiter);
        }
    }
}
