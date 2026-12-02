// PS/2 aux-port mouse driver: init (reset, defaults, IntelliMouse wheel), 3/4-byte packet decoding, absolute
// cursor clamped to the screen. State is published to user space through SharedSystemInfo.
//
// Bytes arrive through the shared i8042 output buffer, so Keyboard.DrainControllerLocked demultiplexes them
// (status bit 5 = aux) and calls ProcessByte with Locks.KeyboardQueue->Guard held.
//
// Boot order:
//   InitializeHardware()  after Keyboard.InitializeHardware(), interrupts still off. Reporting stays disabled.
//   Start(useIrq)         once the IOAPIC route exists (LocalApic.Initialize), or Start(false) to poll.

using System.Runtime.InteropServices;
using SharpKernel.Abi;
using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Memory;
using SharpKernel.Processes;
using SharpKernel.Synchronization;

namespace SharpKernel.Devices;

/// <summary>Kernel-side queue entry: channel message type + MouseEventRecord payload (32 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct QueuedMouseEvent
{
    public uint Type;
    public MouseEventRecord Record;
}

internal static unsafe class Mouse
{
    public const uint ButtonLeft = 1;
    public const uint ButtonRight = 2;
    public const uint ButtonMiddle = 4;

    private static int s_x, s_y, s_maxX, s_maxY;
    private static uint s_buttons;
    private static long s_wheel;
    private static uint s_packet;
    private static int s_index;
    private static int s_packetSize = 3;
    private static ulong s_lastByteTsc;
    private static ulong s_packets, s_resyncs, s_irqs;

    private const uint EventQueueCapacity = 64;     // power of two
    private static QueuedMouseEvent* s_events;
    private static uint s_eventRead, s_eventWrite;

    /// <summary>Caller holds Locks.KeyboardQueue->Guard.</summary>
    public static bool HasQueuedEvents => s_eventRead != s_eventWrite;
    internal static void FlushQueueLocked() => s_eventRead = s_eventWrite;

    internal static bool TryPopEvent(out QueuedMouseEvent mouseEvent)
    {
        using (SpinLock.Enter(&Locks.KeyboardQueue->Guard))
        {
            if (s_events == null || s_eventRead == s_eventWrite)
            {
                mouseEvent = default;
                return false;
            }
            mouseEvent = s_events[s_eventRead & (EventQueueCapacity - 1)];
            s_eventRead++;
            return true;
        }
    }

    /// <summary>Caller holds Locks.KeyboardQueue->Guard.</summary>
    private static void QueueEvent(uint type, int deltaX, int deltaY, uint buttons, int detail, uint modifiers)
    {
        if (s_events == null) return;

        // Coalesce into the newest event when it is the same kind in the same button/modifier state.
        if (s_eventRead != s_eventWrite && (type == InputEventType.MouseMove || type == InputEventType.MouseWheel))
        {
            QueuedMouseEvent* last = s_events + ((s_eventWrite - 1) & (EventQueueCapacity - 1));
            if (last->Type == type && last->Record.Buttons == buttons && last->Record.Modifiers == modifiers)
            {
                last->Record.X = s_x;
                last->Record.Y = s_y;
                last->Record.DeltaX += deltaX;
                last->Record.DeltaY += deltaY;
                last->Record.Detail += detail;
                return;
            }
        }

        if (s_eventWrite - s_eventRead >= EventQueueCapacity) s_eventRead++;   // full: drop the oldest

        QueuedMouseEvent* slot = s_events + (s_eventWrite & (EventQueueCapacity - 1));
        slot->Type = type;
        slot->Record = new MouseEventRecord
        {
            X = s_x, Y = s_y,
            DeltaX = deltaX, DeltaY = deltaY,
            Buttons = buttons, Detail = detail, Modifiers = modifiers,
        };
        s_eventWrite++;
    }

    public static bool IsPresent { get; private set; }
    public static bool HasWheel { get; private set; }
    public static bool IsStarted { get; private set; }
    public static bool IsIrqMode { get; private set; }

    public static int X => s_x;
    public static int Y => s_y;
    public static uint Buttons => s_buttons;
    public static long Wheel => s_wheel;
    public static ulong PacketCount => s_packets;
    public static ulong ResyncCount => s_resyncs;
    public static ulong IrqCount => s_irqs;

    public static void SetBounds(uint width, uint height)
    {
        s_maxX = width > 0 ? (int)width - 1 : 0;
        s_maxY = height > 0 ? (int)height - 1 : 0;
        s_x = s_maxX / 2;
        s_y = s_maxY / 2;
    }

    // ------------------------------------------------------------ Initialization

    private static bool Send(byte value)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            Keyboard.SendCommand(0xD4);     // next data byte goes to the aux device
            Keyboard.PutByte(value);
            int reply = Keyboard.ReadData();
            if (reply == 0xFA) return true;
            if (reply != 0xFE) return false;
        }
        return false;
    }

    /// <summary>Enables the aux port, resets the mouse and negotiates the wheel. Leaves data reporting off.</summary>
    public static bool InitializeHardware()
    {
        SetBounds(FramebufferConsole.Width, FramebufferConsole.Height);
        if (s_events == null)
        {
            s_events = KernelHeap.AllocateZeroed<QueuedMouseEvent>(EventQueueCapacity);
            s_eventRead = s_eventWrite = 0;
        }
        if (!Keyboard.IsPresent) return false;

        Keyboard.SendCommand(0xA8);         // enable aux port
        Keyboard.DrainController();

        if (!Send(0xFF))                    // reset
        {
            Keyboard.SendCommand(0xA7);
            return false;
        }

        int selfTest = Keyboard.ReadData(); // 0xAA
        Keyboard.ReadData();                // device id (0x00)
        if (selfTest != 0xAA)
        {
            Keyboard.SendCommand(0xA7);
            return false;
        }

        Keyboard.DrainController();
        Send(0xF6);                         // defaults (also disables reporting)
        Keyboard.DrainController();

        // IntelliMouse magic knock: sample rate 200, 100, 80, then read the id (3 = wheel).
        if (Send(0xF3) && Send(200) && Send(0xF3) && Send(100) && Send(0xF3) && Send(80) && Send(0xF2))
        {
            if (Keyboard.ReadData() == 3)
            {
                HasWheel = true;
                s_packetSize = 4;
            }
        }

        Send(0xF3);
        Send(100);
        Keyboard.DrainController();

        s_index = 0;
        s_packet = 0;
        IsPresent = true;
        return true;
    }

    /// <summary>Starts data reporting. With <paramref name="useIrq"/> the controller raises IRQ12; otherwise the input thread polls.</summary>
    public static bool Start(bool useIrq)
    {
        if (!IsPresent || IsStarted) return IsStarted;

        if (useIrq)
        {
            Keyboard.Poll(); // an unread byte would be mistaken for the config byte
            int cfg = Keyboard.ReadConfig();
            if (cfg >= 0)
            {
                Keyboard.WriteConfig(cfg | 0x02); // IRQ12 enable (interrupts are still off, so no ISR yet)
                IsIrqMode = true;
            }
        }

        IsStarted = Send(0xF4);             // enable data reporting
        if (!IsStarted) IsIrqMode = false;
        return IsStarted;
    }

    // ------------------------------------------------------------ Runtime

    /// <summary>IRQ12 handler (interrupt context, before EOI).</summary>
    internal static void OnIrq()
    {
        s_irqs++;
        Keyboard.OnMouseIrq();
    }

    private static int Clamp(int value, int min, int max) => value < min ? min : (value > max ? max : value);

    /// <summary>Feeds one aux byte. Caller holds Locks.KeyboardQueue->Guard.</summary>
    internal static void ProcessByte(byte data)
    {
        ulong now = Processor.ReadTsc();
        if (s_index != 0 && now - s_lastByteTsc > 50 * Clock.TscFrequencyKilohertz)
        {
            s_index = 0; // lost a byte mid-packet: start over
        }
        s_lastByteTsc = now;

        if (s_index == 0)
        {
            if ((data & 0x08) == 0) { s_resyncs++; return; } // byte 0 always has bit 3 set
            s_packet = 0;
        }

        s_packet |= (uint)data << (s_index * 8);
        s_index++;
        if (s_index < s_packetSize) return;

        uint p = s_packet;
        s_packet = 0;
        s_index = 0;
        Decode(p);
    }

    private static void Decode(uint p)
    {
        uint flags = p & 0xFF;
        int dx = (int)((p >> 8) & 0xFF);
        int dy = (int)((p >> 16) & 0xFF);
        if ((flags & 0x10) != 0) dx -= 256;
        if ((flags & 0x20) != 0) dy -= 256;
        if ((flags & 0xC0) != 0) { dx = 0; dy = 0; } // overflow: movement is garbage, keep the buttons

        int wheel = 0;
        if (s_packetSize == 4)
        {
            wheel = (int)((p >> 24) & 0x0F);
            if (wheel >= 8) wheel -= 16;
        }

        // PS/2: Y is up-positive, wheel packet value is positive = toward the user.
        // ApplyMotion uses screen orientation (+y down) and ABI orientation (+wheel = away/up).
        ApplyMotion(dx, -dy, flags & 7, -wheel);
    }

    /// <summary>One motion/button/wheel step from any source. Caller holds Locks.KeyboardQueue->Guard.</summary>
    private static void ApplyMotion(int dx, int dy, uint buttons, int wheel)
    {
        int oldX = s_x, oldY = s_y;
        uint oldButtons = s_buttons;

        s_x = Clamp(s_x + dx, 0, s_maxX);
        s_y = Clamp(s_y + dy, 0, s_maxY);
        s_buttons = buttons & 7;
        s_wheel += wheel;
        s_packets++;

        if (InputRouter.WantsMouse)
        {
            uint modifiers = Keyboard.CurrentModifiers;
            int appliedX = s_x - oldX, appliedY = s_y - oldY;
            uint changed = oldButtons ^ s_buttons;
            bool any = false;

            // Motion happened under the old button state; press/release happens at the new position.
            if (appliedX != 0 || appliedY != 0)
            {
                QueueEvent(InputEventType.MouseMove, appliedX, appliedY, oldButtons, 0, modifiers);
                any = true;
            }
            if (changed != 0)
            {
                QueueEvent(InputEventType.MouseButton, 0, 0, s_buttons, (int)changed, modifiers);
                any = true;
            }
            if (wheel != 0)
            {
                QueueEvent(InputEventType.MouseWheel, 0, 0, s_buttons, wheel, modifiers);
                any = true;
            }

            if (any) Scheduler.WakeAllLocked(Locks.KeyboardQueue);
        }

        SystemInfoPage.Update(); // publish now: a tickless idle CPU may not take a timer tick for a while
    }

    /// <summary>Relative injection from a driver. dy: + = down, wheel: + = up.</summary>
    internal static void InjectRelative(int dx, int dy, uint buttons, int wheel)
    {
        using (SpinLock.Enter(&Locks.KeyboardQueue->Guard))
        {
            ApplyMotion(dx, dy, buttons, wheel);
        }
    }

    /// <summary>Absolute injection (tablet). x/y are 0..32767 over the whole screen.</summary>
    internal static void InjectAbsolute(uint x, uint y, uint buttons, int wheel)
    {
        using (SpinLock.Enter(&Locks.KeyboardQueue->Guard))
        {
            int targetX = (int)((ulong)x * (ulong)s_maxX / 32767UL);
            int targetY = (int)((ulong)y * (ulong)s_maxY / 32767UL);
            ApplyMotion(targetX - s_x, targetY - s_y, buttons, wheel);
        }
    }
}