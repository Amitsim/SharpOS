// Keyboard input routing: dispatches key events to the focused user-space channel and handles Ctrl+C.

using SharpKernel.Abi;
using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Drivers;
using SharpKernel.Handles;
using SharpKernel.Ipc;
using SharpKernel.Processes;
using SharpKernel.Synchronization;

namespace SharpKernel.Input;

public static unsafe class InputManager
{
    public const uint EventKeyDown = 1;
    public const uint EventKeyUp = 2;

    public static Channel* FocusChannel { get; private set; }
    public static bool IsActive { get; private set; }

    public static void SetFocus(Channel* channel)
    {
        using (Locks.Input.Enter())
        {
            KeyboardDriver.FlushEvents();
            Channel* oldFocus = FocusChannel;
            FocusChannel = channel;
            IsActive = true;

            if (oldFocus != null)
            {
                Channel.CloseKernelEndpoint(oldFocus);
            }
        }
    }

    public static void ClearFocus()
    {
        using (Locks.Input.Enter())
        {
            IsActive = false;
            Channel* oldFocus = FocusChannel;
            FocusChannel = null;

            if (oldFocus != null)
            {
                Channel.CloseKernelEndpoint(oldFocus);
            }
        }

        KeyboardDriver.FlushEvents();
    }

    public static void ReleaseUnused(Channel* channel)
    {
        if (channel != null)
        {
            Channel.CloseKernelEndpoint(channel);
        }
    }

    public static int Open(Process* process)
    {
        if (!process->IsTrusted)
        {
            return (int)KernelStatus.NoCapability;
        }

        if (!process->Handles.TryAllocateSlot(out int slot))
        {
            return (int)KernelStatus.Busy;
        }

        Channel* channel = Channel.CreateKernelChannel(process->Handles.GetPointer(slot));
        if (channel == null)
        {
            return (int)KernelStatus.OutOfMemory;
        }

        process->Handles[slot].Rights |= HandleRights.Transfer;
        SetFocus(channel);
        return slot;
    }

    public static void Pump()
    {
        if (!IsActive) return;

        using (Locks.Input.Enter())
        {
            Channel* target = FocusChannel;
            if (target != null && !target->IsEndpointOpen(1))
            {
                FocusChannel = null;
                IsActive = false;
                Channel.CloseKernelEndpoint(target);
                target = null;
            }

            if (target != null)
            {
                uint* events = stackalloc uint[5 * 16];
                uint count = 0;
                while (count < 16 && KeyboardDriver.TryPopEvent(events + count * 5))
                {
                    count++;
                }

                for (uint i = 0; i < count; i++)
                {
                    uint* evt = events + i * 5;
                    if (evt[0] == EventKeyDown && evt[1] == (uint)'c' && (evt[2] & KeyboardDriver.ModCtrl) != 0 && TryKillFocused(target))
                    {
                        continue;
                    }

                    target->SendFromKernel(side: 0, evt[0], evt + 1, 4);
                }
            }
        }
    }

    private static bool TryKillFocused(Channel* channel)
    {
        using (Locks.Registry.Enter())
        {
            Process* holder = RingDispatcher.HolderOf(channel);
            if (holder == null || holder->MainThread == null || holder->MainThread->State == ThreadState.Dead)
            {
                return true;
            }

            if (holder->IsTrusted)
            {
                return false; // Init receives Ctrl+C as a normal key
            }

            KernelConsole.Write("  [input] ctrl-c: killing process ");
            KernelConsole.WriteDecimal((uint)holder->Id);
            KernelConsole.Write("\n");
            Scheduler.Kill(&holder->DoneQueue, holder->MainThread);
            return true;
        }
    }
}
