using System.Runtime.InteropServices;
using SharpKernel.Processes;

namespace SharpKernel.Synchronization;

/// <summary>
/// Single-waiter slot shared by <c>Channel</c>, <c>ProcessReference</c>, and <c>InterruptObject</c>.
/// Access must be guarded by the owning object's lock.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WaiterSlot
{
    private Process* _waiter;

    public bool Arm(Process* waiter)
    {
        if (_waiter != null && _waiter != waiter)
        {
            return false;
        }

        _waiter = waiter;
        return true;
    }

    public void Cancel(Process* waiter)
    {
        if (_waiter == waiter)
        {
            _waiter = null;
        }
    }

    public void WakeAndClear()
    {
        Process* waiter = _waiter;
        if (waiter == null)
        {
            return;
        }

        _waiter = null;
        waiter->Wake();
    }
}
