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
    public static bool WantsMouse { get; private set; }

    /// <summary>Transfers keyboard input focus to <paramref name="channel"/> and closes the previous focused channel if any.</summary>
    public static void SetFocus(Channel* channel, bool wantsMouse = false)
    {
        using (Locks.Input.Enter())
        {
            Keyboard.FlushEvents();
            Channel* oldFocus = FocusChannel;
            FocusChannel = channel;
            IsActive = true;
            WantsMouse = wantsMouse;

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
            WantsMouse = false;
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

    internal static int Open(Process* process, ulong flags)
    {
        if (!process->IsTrusted)
        {
            return (int)KernelResult.NoCapability;
        }

        if ((flags & ~(ulong)InputOpenFlags.Mouse) != 0)
        {
            return (int)KernelResult.Invalid;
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
        SetFocus(channel, (flags & InputOpenFlags.Mouse) != 0);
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

        ulong kind = entry.Arg1;
        if (kind == InputPostKind.MouseRelative || kind == InputPostKind.MouseAbsolute)
        {
            return PostMouse(kind, in entry);
        }

        if (kind == InputPostKind.Modifiers)
        {
            if (entry.Arg2 > 7) return KernelResult.Invalid;
            Keyboard.SetPostedModifiers((uint)entry.Arg2);
            return KernelResult.Ok;
        }

        if ((kind != InputEventType.KeyDown && kind != InputEventType.KeyUp) ||
            entry.Arg2 == 0 || entry.Arg2 > 0x1FF || entry.Arg3 > 7)
        {
            return KernelResult.Invalid;
        }

        Keyboard.RecordEvent(kind == InputEventType.KeyDown, (uint)entry.Arg2, (uint)entry.Arg3);
        return KernelResult.Ok;
    }

    private static KernelResult PostMouse(ulong kind, in SubmissionQueueEntry entry)
    {
        long wheel = (long)entry.Arg5;
        if (entry.Arg4 > 7 || wheel < -0xFFFF || wheel > 0xFFFF) return KernelResult.Invalid;

        if (kind == InputPostKind.MouseRelative)
        {
            long dx = (long)entry.Arg2, dy = (long)entry.Arg3;
            if (dx < -0xFFFF || dx > 0xFFFF || dy < -0xFFFF || dy > 0xFFFF) return KernelResult.Invalid;
            Mouse.InjectRelative((int)dx, (int)dy, (uint)entry.Arg4, (int)wheel);
        }
        else
        {
            if (entry.Arg2 > 32767 || entry.Arg3 > 32767) return KernelResult.Invalid;
            Mouse.InjectAbsolute((uint)entry.Arg2, (uint)entry.Arg3, (uint)entry.Arg4, (int)wheel);
        }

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
                WantsMouse = false;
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

                if (WantsMouse)
                {
                    uint* rawMouse = stackalloc uint[8 * 16];       // 16 x 32-byte QueuedMouseEvent
                    var mouseEvents = (QueuedMouseEvent*)rawMouse;
                    uint mouseCount = 0;
                    while (mouseCount < 16 && Mouse.TryPopEvent(out mouseEvents[mouseCount]))
                    {
                        mouseCount++;
                    }

                    for (uint i = 0; i < mouseCount; i++)
                    {
                        QueuedMouseEvent* m = mouseEvents + i;
                        target->SendFromKernel(side: 0, m->Type, (uint*)&m->Record, 7);   // 28 bytes
                    }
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
