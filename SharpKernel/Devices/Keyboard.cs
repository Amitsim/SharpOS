// PS/2 i8042 keyboard controller driver, scan-code translation, and input service thread.

using System.Runtime.InteropServices;
using SharpKernel.Cpu;
using SharpKernel.Memory;
using SharpKernel.Synchronization;

namespace SharpKernel.Devices;

/// <summary>
/// Keyboard input event queued by PS/2 or USB HID drivers.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct KeyEvent
{
    /// <summary>Event kind (<see cref="InputRouter.EventKeyDown"/> or <see cref="InputRouter.EventKeyUp"/>).</summary>
    public uint Type;
    /// <summary>Translated ASCII character or <see cref="Keyboard"/> virtual key code.</summary>
    public uint Key;
    /// <summary>Active modifier bitmask (<see cref="Keyboard.ModifierShift"/>, <see cref="Keyboard.ModifierControl"/>, <see cref="Keyboard.ModifierAlt"/>).</summary>
    public uint Modifiers;
    private uint _reserved0;
    private uint _reserved1;
    /// <summary>Initializes a new keyboard event.</summary>
    public KeyEvent(uint type, uint key, uint modifiers)
    {
        Type = type;
        Key = key;
        Modifiers = modifiers;
        _reserved0 = 0;
        _reserved1 = 0;
    }
}
/// <summary>PS/2 i8042 keyboard driver, scan-code translator, and unified PS/2 + USB HID event buffer.</summary>
internal static unsafe class Keyboard
{
    private const string LowerKeyMap = "\0\01234567890-=\b\tqwertyuiop[]\n\0asdfghjkl;'`\0\\zxcvbnm,./\0*\0 ";
    private const string UpperKeyMap = "\0\0!@#$%^&*()_+\b\tQWERTYUIOP{}\n\0ASDFGHJKL:\"~\0|ZXCVBNM<>?\0*\0 ";

    public const uint ModifierShift = 1, ModifierControl = 2, ModifierAlt = 4;
    public const uint KeyEscape = 0x100, KeyUp = 0x101, KeyDown = 0x102, KeyLeft = 0x103, KeyRight = 0x104,
                      KeyHome = 0x105, KeyEnd = 0x106, KeyPageUp = 0x107, KeyPageDown = 0x108,
                      KeyInsert = 0x109, KeyDelete = 0x10A, KeyF1 = 0x110;

    private const uint EventQueueCapacity = 128; // Power of two, 5 uints per event

    private static byte* s_charBuffer;
    private static uint s_charHead, s_charTail;
    private static KeyEvent* s_eventBuffer;
    private static uint s_eventWrite, s_eventRead;
    private static bool s_isShift, s_isExtended, s_isCtrl, s_isAlt;
    private static uint s_postedModifiers;   // USB keyboards, via the input sink

    public static uint CurrentModifiers =>
        (s_isShift ? ModifierShift : 0u) | (s_isCtrl ? ModifierControl : 0u) | (s_isAlt ? ModifierAlt : 0u) | s_postedModifiers;

    internal static void SetPostedModifiers(uint mods)
    {
        using (SpinLock.Enter(&Locks.KeyboardQueue->Guard))
        {
            s_postedModifiers = mods;
        }
    }

    public static bool IsPresent { get; private set; }
    public static bool IsResetSuccessful { get; private set; }
    public static bool IsTranslated { get; private set; }
    public static bool IsIrqMode { get; private set; }
    public static uint IrqByteCount { get; private set; }
    public static uint PollByteCount { get; private set; }
    public static byte LastScanCode { get; private set; }

    /// <summary>Allocates the character and event ring buffers for keyboard input.</summary>
    public static bool Initialize()
    {
        PhysicalAddress p1 = PhysicalMemoryAllocator.AllocatePage();
        PhysicalAddress p2 = PhysicalMemoryAllocator.AllocatePage();
        if (p1.IsZero || p2.IsZero) return false;

        s_charBuffer = p1.ToPointer<byte>();
        s_eventBuffer = p2.ToPointer<KeyEvent>();
        return true;
    }

    /// <summary>Probes, resets, and configures the PS/2 i8042 keyboard controller.</summary>
    public static bool InitializeHardware()
    {
        if (Processor.ReadPortByte(0x64) == 0xFF) return false;
        IsPresent = true;

        SendCommand(0xAD);
        SendCommand(0xA7);
        DrainController();

        int cfg = ReadConfig();
        if (cfg < 0) return false;
        cfg = (cfg & ~0x13) | 0x40;
        WriteConfig(cfg);

        SendCommand(0xAA);
        ReadData();
        WriteConfig(cfg);

        SendCommand(0xAE);
        DrainController();

        if (SendData(0xFF)) IsResetSuccessful = ReadData() == 0xAA;
        DrainController();
        if (SendData(0xF0)) SendData(0x02);
        SendData(0xF4);
        DrainController();

        int c = ReadConfig();
        IsTranslated = c >= 0 && (c & 0x40) != 0;
        IsIrqMode = false;
        return true;
    }

    /// <summary>Enables or disables PS/2 controller IRQ1 generation.</summary>
    public static void SetIrqEnabled(bool enabled)
    {
        int cfg = ReadConfig();
        if (cfg < 0) return;
        WriteConfig(enabled ? (cfg | 1) : (cfg & ~1));
        IsIrqMode = enabled;
    }

    internal static void RecordEvent(bool isDown, uint key, uint mods)
    {
        using (SpinLock.Enter(&Locks.KeyboardQueue->Guard))
        {
            s_postedModifiers = mods;
            EmitEventLocked(isDown, key, mods);
        }
    }

    /// <summary>
    /// Removes the oldest queued keyboard event if one is available.
    /// </summary>
    /// <param name="keyEvent">When this method returns <c>true</c>, contains the dequeued event.</param>
    /// <returns><c>true</c> if an event was dequeued; otherwise, <c>false</c>.</returns>
    public static bool TryPopEvent(out KeyEvent keyEvent)
    {
        using (SpinLock.Enter(&Locks.KeyboardQueue->Guard))
        {
            if (s_eventRead == s_eventWrite)
            {
                keyEvent = default;
                return false;
            }
            keyEvent = s_eventBuffer[s_eventRead & (EventQueueCapacity - 1)];
            s_eventRead++;
            return true;
        }
    }

    internal static void FlushEvents()
    {
        using (SpinLock.Enter(&Locks.KeyboardQueue->Guard))
        {
            s_eventRead = s_eventWrite;
            Mouse.FlushQueueLocked();
        }
    }

    internal static void OnIrq()
    {
        using (SpinLock.Enter(&Locks.KeyboardQueue->Guard))
        {
            IrqByteCount++;
            DrainControllerLocked(fromPoll: false);
        }
    }

    internal static void OnMouseIrq()
    {
        using (SpinLock.Enter(&Locks.KeyboardQueue->Guard))
        {
            DrainControllerLocked(fromPoll: false);
        }
    }

    internal static void Poll()
    {
        if (!IsPresent) return;

        using (SpinLock.Enter(&Locks.KeyboardQueue->Guard))
        {
            DrainControllerLocked(fromPoll: true);
        }
    }

    // Keyboard and mouse share one output buffer: status bit 5 says which device the byte came from.
    private static void DrainControllerLocked(bool fromPoll)
    {
        for (int i = 0; i < 16; i++)
        {
            byte status = Processor.ReadPortByte(0x64);
            if ((status & 1) == 0) break;

            byte data = Processor.ReadPortByte(0x60);
            if ((status & 0xC0) != 0) continue;          // parity / timeout

            if ((status & 0x20) != 0)
            {
                if (Mouse.IsPresent) Mouse.ProcessByte(data);
                continue;
            }

            if (fromPoll) PollByteCount++;
            ProcessScanCode(data);
        }
    }

    /// <summary>Blocks until a translated ASCII key byte is available and returns it.</summary>
    public static int ReadBlocking()
    {
        while (true)
        {
            if (!Scheduler.IsReady)
            {
                Poll();

                using (SpinLock.Enter(&Locks.KeyboardQueue->Guard))
                {
                    if (s_charHead != s_charTail)
                    {
                        byte b = s_charBuffer[s_charTail & 4095];
                        s_charTail++;
                        return b;
                    }
                }

                Processor.Pause();
                continue;
            }

            WaitQueue* q = Locks.KeyboardQueue;
            ulong flags = SpinLock.Acquire(&q->Guard);
            if (s_charHead != s_charTail)
            {
                byte c = s_charBuffer[s_charTail & 4095];
                s_charTail++;
                SpinLock.Release(&q->Guard, flags);
                return c;
            }

            Scheduler.Wait(q, flags);
        }
    }

    internal static void InputThread(ulong _)
    {
        while (true)
        {
            Scheduler.Reap();
            bool poll = IsPresent && (!IsIrqMode || IrqByteCount == 0 || (Mouse.IsPresent && !Mouse.IsIrqMode));
            if (poll)
            {
                Poll();
            }

            InputRouter.Pump();
            ServiceWait(poll);
        }
    }

    private static void ServiceWait(bool poll)
    {
        if (poll)
        {
            Scheduler.Sleep(10);
            return;
        }

        WaitQueue* q = Locks.KeyboardQueue;
        ulong flags = SpinLock.Acquire(&q->Guard);
        if (s_eventRead == s_eventWrite && !Mouse.HasQueuedEvents && Scheduler.ServicePending == 0)
        {
            if ((flags & 0x200) != 0)
            {
                Scheduler.Wait(q, flags);
            }
            else
            {
                SpinLock.Release(&q->Guard, flags);
            }
            flags = SpinLock.Acquire(&q->Guard);
        }

        Scheduler.ServicePending = 0;
        SpinLock.Release(&q->Guard, flags);
    }

    private static void EmitEventLocked(bool isDown, uint key, uint mods)
    {
        if (InputRouter.IsActive)
        {
            if (s_eventWrite - s_eventRead < EventQueueCapacity)
            {
                s_eventBuffer[s_eventWrite & (EventQueueCapacity - 1)] =
                    new KeyEvent(isDown ? InputRouter.EventKeyDown : InputRouter.EventKeyUp, key, mods);
                s_eventWrite++;
                Scheduler.WakeAllLocked(Locks.KeyboardQueue);
            }
            return;
        }

        if (isDown && key < 0x80)
        {
            s_charBuffer[s_charHead & 4095] = (byte)key;
            s_charHead++;
            Scheduler.WakeAllLocked(Locks.KeyboardQueue);
        }
    }

    private static void ProcessScanCode(byte sc)
    {
        LastScanCode = sc;
        if (sc == 0xE0) { s_isExtended = true; return; }
        if (sc == 0xE1) return;

        bool ext = s_isExtended;
        s_isExtended = false;
        bool isBreak = (sc & 0x80) != 0;
        uint code = (uint)(sc & 0x7F);

        if (!ext && (code == 0x2A || code == 0x36)) { s_isShift = !isBreak; return; }
        if (code == 0x1D) { s_isCtrl = !isBreak; return; }
        if (code == 0x38) { s_isAlt = !isBreak; return; }
        if (ext && code == 0x2A) return;

        uint key = ext ? MapExtendedKey(code) : MapBaseKey(code);
        if (key == 0) return;

        uint mods = (s_isShift ? ModifierShift : 0u) | (s_isCtrl ? ModifierControl : 0u) | (s_isAlt ? ModifierAlt : 0u);
        EmitEventLocked(!isBreak, key, mods);
    }

    private static uint MapBaseKey(uint code) => code switch
    {
        0x01 => KeyEscape,
        >= 0x3B and <= 0x44 => KeyF1 + (code - 0x3B),
        0x57 => KeyF1 + 10,
        0x58 => KeyF1 + 11,
        < 58 => s_isShift ? UpperKeyMap[(int)code] : LowerKeyMap[(int)code],
        _ => 0,
    };

    private static uint MapExtendedKey(uint code) => code switch
    {
        0x48 => KeyUp,
        0x50 => KeyDown,
        0x4B => KeyLeft,
        0x4D => KeyRight,
        0x47 => KeyHome,
        0x4F => KeyEnd,
        0x49 => KeyPageUp,
        0x51 => KeyPageDown,
        0x52 => KeyInsert,
        0x53 => KeyDelete,
        0x35 => (uint)'/',
        0x1C => (uint)'\n',
        _ => 0,
    };

    internal static bool CanWrite()
    {
        for (int i = 0; i < 200000; i++) if ((Processor.ReadPortByte(0x64) & 2) == 0) return true;
        return false;
    }

    internal static int ReadData()
    {
        for (int i = 0; i < 400000; i++) if ((Processor.ReadPortByte(0x64) & 1) != 0) return Processor.ReadPortByte(0x60);
        return -1;
    }

    internal static void SendCommand(byte cmd) { if (CanWrite()) Processor.WritePortByte(0x64, cmd); }
    internal static void PutByte(byte data) { if (CanWrite()) Processor.WritePortByte(0x60, data); }

    internal static void DrainController()
    {
        for (int i = 0; i < 256 && (Processor.ReadPortByte(0x64) & 1) != 0; i++) Processor.ReadPortByte(0x60);
    }

    private static bool SendData(byte b)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            PutByte(b);
            int r = ReadData();
            if (r == 0xFA) return true;
            if (r != 0xFE) return false;
        }
        return false;
    }

    internal static int ReadConfig() { SendCommand(0x20); return ReadData(); }
    internal static void WriteConfig(int cfg) { SendCommand(0x60); PutByte((byte)cfg); }
}
