// Keyboard input routing: dispatches key events to the focused user-space channel and handles Ctrl+C.

using SharpKernel.Abi;
using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Processes;
using SharpKernel.Synchronization;

namespace SharpKernel.Devices;

/// <summary>Routes keyboard events to the focused user-space input channel and handles Ctrl+C termination.</summary>
internal static unsafe class InputRouter
{
    public const uint EventKeyDown = 1;
    public const uint EventKeyUp = 2;

    public static Channel* FocusChannel { get; private set; }
    public static bool IsActive { get; private set; }

    /// <summary>Transfers keyboard input focus to <paramref name="channel"/> and closes the previous focused channel if any.</summary>
    public static void SetFocus(Channel* channel)
    {
        using (Locks.Input.Enter())
        {
            Keyboard.FlushEvents();
            Channel* oldFocus = FocusChannel;
            FocusChannel = channel;
            IsActive = true;

            if (oldFocus != null)
            {
                Channel.CloseKernelEndpoint(oldFocus);
            }
        }
    }

    /// <summary>Clears the active keyboard focus channel and flushes buffered events.</summary>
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

        Keyboard.FlushEvents();
    }

    internal static void ReleaseUnused(Channel* channel)
    {
        if (channel != null)
        {
            Channel.CloseKernelEndpoint(channel);
        }
    }

    internal static int Open(Process* process)
    {
        if (!process->IsTrusted)
        {
            return (int)KernelResult.NoCapability;
        }

        if (!process->Handles.TryAllocateSlot(out int slot))
        {
            return (int)KernelResult.Busy;
        }

        Channel* channel = Channel.CreateKernelChannel(process->Handles.GetPointer(slot));
        if (channel == null)
        {
            return (int)KernelResult.OutOfMemory;
        }

        process->Handles[slot].Rights |= HandleRights.Transfer;
        SetFocus(channel);
        return slot;
    }

    internal static int OpenSink(Process* process)
    {
        if (!process->IsTrusted)
        {
            return (int)KernelResult.NoCapability;
        }

        if (!process->Handles.TryAllocateSlot(out int slot))
        {
            return (int)KernelResult.Busy;
        }

        process->Handles[slot] = Handle.CreateInputSink(HandleRights.Send | HandleRights.Transfer);
        return slot;
    }

    internal static KernelResult Post(Process* process, in SubmissionQueueEntry entry)
    {
        if (!process->Handles.TryGet(entry.Arg0, HandleKind.InputSink, HandleRights.Send, out _, out KernelResult error))
        {
            return error;
        }

        if ((entry.Arg1 != InputEventType.KeyDown && entry.Arg1 != InputEventType.KeyUp) ||
            entry.Arg2 == 0 || entry.Arg2 > 0x1FF || entry.Arg3 > 7)
        {
            return KernelResult.Invalid;
        }

        Keyboard.RecordEvent(entry.Arg1 == InputEventType.KeyDown, (uint)entry.Arg2, (uint)entry.Arg3);
        return KernelResult.Ok;
    }

    internal static void Pump()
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
                uint* rawEvents = stackalloc uint[5 * 16];
                var events = (KeyEvent*)rawEvents;
                uint count = 0;
                while (count < 16 && Keyboard.TryPopEvent(out events[count]))
                {
                    count++;
                }
                for (uint i = 0; i < count; i++)
                {
                    KeyEvent* evt = events + i;
                    if (evt->Type == EventKeyDown &&
                        evt->Key == (uint)'c' &&
                        (evt->Modifiers & Keyboard.ModifierControl) != 0 &&
                        TryKillFocused(target))
                    {
                        continue;
                    }
                    target->SendFromKernel(side: 0, evt->Type, &evt->Key, 4);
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

            KernelConsole.WriteDecLine("  [input] ctrl-c: killing process ", (uint)holder->Id);
            Scheduler.Kill(&holder->DoneQueue, holder->MainThread);
            return true;
        }
    }
}
