// Kernel timer objects: one-shot millisecond timers that user space can wait on with WaitAny.
//
// A single kernel thread (ThreadMain) fires due timers. It blocks on s_queue while no timer is armed and otherwise
// sleeps until the earliest deadline (at most 10 ms at a time, so a newly armed earlier timer is noticed quickly).
// s_queue->Guard is the one lock for every timer.
//
// Lock order: TimerObject (s_queue->Guard) -> Process.DoneQueue.Guard -> RunQueueLock -> IpiLock.

using System.Runtime.InteropServices;
using SharpKernel.Abi;
using SharpKernel.Memory;
using SharpKernel.Processes;
using SharpKernel.Synchronization;

namespace SharpKernel.Cpu;

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct TimerObject
{
    public const uint PoolSize = 32;

    private static TimerObject* s_pool;
    private static WaitQueue* s_queue;

    private uint _isBound;
    private uint _generation;
    private uint _isFired;
    private ulong _deadlineMs;      // absolute Clock milliseconds, 0 = disarmed
    private WaiterSlot _waiter;

    public readonly uint Generation => _generation;
    public readonly uint IsFired => _isFired;

    public static bool Initialize()
    {
        s_pool = KernelHeap.AllocateZeroed<TimerObject>(PoolSize);
        s_queue = KernelHeap.AllocateZeroed<WaitQueue>(1);
        return s_pool != null && s_queue != null;
    }

    /// <summary>Kernel thread entry: fires due timers and sleeps until the next deadline.</summary>
    internal static void ThreadMain(ulong _)
    {
        while (true)
        {
            ulong flags = SpinLock.Acquire(&s_queue->Guard);
            ulong now = Clock.GetMilliseconds();
            ulong next = 0;

            for (uint i = 0; i < PoolSize; i++)
            {
                TimerObject* t = s_pool + i;
                if (t->_isBound == 0 || t->_deadlineMs == 0 || t->_isFired != 0)
                {
                    continue;
                }

                if (t->_deadlineMs <= now)
                {
                    t->_isFired = 1;
                    t->_waiter.WakeAndClear();
                }
                else if (next == 0 || t->_deadlineMs < next)
                {
                    next = t->_deadlineMs;
                }
            }

            if (next == 0)
            {
                Scheduler.Wait(s_queue, flags); // releases the guard atomically; Set() wakes us
                continue;
            }

            SpinLock.Release(&s_queue->Guard, flags);
            ulong delta = next - now;
            Scheduler.Sleep(delta > 10 ? 10u : (uint)delta);
        }
    }

    // ------------------------------------------------------------ Ring operations

    /// <summary>Creates a timer handle (Wait | Control rights, not transferable).</summary>
    public static int Create(Process* process)
    {
        if (!process->Handles.TryAllocateSlot(out int slot))
        {
            return (int)KernelResult.Busy;
        }

        using (SpinLock.Enter(&s_queue->Guard))
        {
            for (uint i = 0; i < PoolSize; i++)
            {
                TimerObject* t = s_pool + i;
                if (t->_isBound != 0)
                {
                    continue;
                }

                t->_isBound = 1;
                t->_isFired = 0;
                t->_deadlineMs = 0;
                t->_waiter = default;
                process->Handles[slot] = Handle.CreateTimer(t, t->_generation, HandleRights.Wait | HandleRights.Control);
                return slot;
            }
        }

        return (int)KernelResult.Full;
    }

    /// <summary>Arms the timer to fire after <paramref name="milliseconds"/> (0 disarms). Always clears the fired state.</summary>
    public static int Set(Process* process, ulong slot, ulong milliseconds)
    {
        if (!process->Handles.TryGet(slot, HandleKind.Timer, HandleRights.Control, out Handle* handle, out KernelResult error))
        {
            return (int)error;
        }

        if (milliseconds > 3_600_000UL)
        {
            milliseconds = 3_600_000UL;
        }

        TimerObject* t = handle->AsTimer();
        using (SpinLock.Enter(&s_queue->Guard))
        {
            if (t->_isBound == 0 || t->_generation != handle->Generation)
            {
                return (int)KernelResult.Closed;
            }

            t->_isFired = 0;
            t->_deadlineMs = milliseconds == 0 ? 0UL : Clock.GetMilliseconds() + milliseconds;
            if (milliseconds != 0)
            {
                Scheduler.WakeOneLocked(s_queue);
            }
        }

        return 0;
    }

    // ------------------------------------------------------------ Handle plumbing

    public void Release(Process* owner)
    {
        using (SpinLock.Enter(&s_queue->Guard))
        {
            if (owner != null)
            {
                _waiter.Cancel(owner);
            }

            _isBound = 0;
            _generation++;
            _isFired = 0;
            _deadlineMs = 0;
            _waiter = default;
        }
    }

    public int ArmOrCheckReady(Process* waiter, uint expectedGeneration)
    {
        using (SpinLock.Enter(&s_queue->Guard))
        {
            if (_isBound == 0 || _generation != expectedGeneration || _isFired != 0)
            {
                return 1;
            }

            return _waiter.Arm(waiter) ? 0 : (int)KernelResult.Busy;
        }
    }

    public void CancelWait(Process* waiter)
    {
        using (SpinLock.Enter(&s_queue->Guard))
        {
            _waiter.Cancel(waiter);
        }
    }
}
