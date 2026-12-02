// HID boot keyboard report decoding; key transitions are posted to the kernel input sink.

using SharpKernel.Abi;

namespace SharpOS.Xhcid;

internal static unsafe partial class Program
{
    private const string LowerKeyMap = "abcdefghijklmnopqrstuvwxyz1234567890\n\0\b\t -=[]\\\0;'`,./";
    private const string UpperKeyMap = "ABCDEFGHIJKLMNOPQRSTUVWXYZ!@#$%^&*()\n\0\b\t _+{}|\0:\"~<>?";
    private const uint MaxConsecutiveTransferErrors = 8;

    private static bool s_keyboardActive;
    private static bool s_keyboardFailed;
    private static uint s_transferErrors;
    private static uint s_lastModifiers;

    private static void PostKey(bool isDown, uint key, uint modifiers) =>
        Syscall.PostInputEvent(
            InputSinkHandle,
            isDown ? InputEventType.KeyDown : InputEventType.KeyUp,
            key,
            modifiers);

    private static void RequeueKeyboardReport()
    {
        MemoryOperations.Zero(SlabVa(PageHidReport), 8);
        PushTrb(ref s_keyboardRing, SlabBus(PageHidReport), 8, (1u << 10) | (1u << 5) | (1u << 2)); // Normal | IOC | ISP
        WriteReg(s_db, s_slotId * 4, s_keyboardDci);
    }

    private static void DrainEvents()
    {
        while (true)
        {
            Syscall.MemoryBarrier();
            uint* evt = EventAt(s_eventIndex);
            if ((evt[3] & 1) != s_eventCycle) break;

            uint type = (evt[3] >> 10) & 0x3F;
            uint code = evt[2] >> 24;
            uint slot = evt[3] >> 24;
            AdvanceEvent();

            if (type != 32 || slot != s_slotId || !s_keyboardActive) continue;

            if (code == 1 || code == 13) // Success / Short Packet
            {
                s_transferErrors = 0;
                ProcessHidReport();
            }
            else if (++s_transferErrors >= MaxConsecutiveTransferErrors)
            {
                s_keyboardFailed = true; // stalled or unplugged; no endpoint recovery yet
                s_keyboardActive = false;
                return;
            }

            RequeueKeyboardReport();
        }
    }

    private static void ProcessHidReport()
    {
        byte* report = SlabVa(PageHidReport);
        byte* previous = report + 16;

        if (report[2] == 1) return; // rollover error

        uint modifierByte = report[0];
        bool shift = (modifierByte & 0x22) != 0;
        uint mods = (shift ? InputModifiers.Shift : 0u) |
                    ((modifierByte & 0x11) != 0 ? InputModifiers.Control : 0u) |
                    ((modifierByte & 0x44) != 0 ? InputModifiers.Alt : 0u);

        if (mods != s_lastModifiers)
        {
            s_lastModifiers = mods;
            Syscall.PostInputEvent(InputSinkHandle, InputPostKind.Modifiers, mods, 0);
        }

        for (int i = 2; i < 8; i++)
        {
            byte usage = previous[i];
            if (usage < 4) continue;

            bool stillHeld = false;
            for (int j = 2; j < 8; j++)
            {
                if (report[j] == usage) { stillHeld = true; break; }
            }
            if (stillHeld) continue;

            uint key = MapHidKey(usage, (previous[0] & 0x22) != 0);
            if (key != 0) PostKey(false, key, mods);
        }

        for (int i = 2; i < 8; i++)
        {
            byte usage = report[i];
            if (usage < 4) continue;

            bool wasHeld = false;
            for (int j = 2; j < 8; j++)
            {
                if (previous[j] == usage) { wasHeld = true; break; }
            }
            if (wasHeld) continue;

            uint key = MapHidKey(usage, shift);
            if (key != 0) PostKey(true, key, mods);
        }

        MemoryOperations.Copy(previous, report, 8);
    }

    private static uint MapHidKey(byte usage, bool shift)
    {
        if (usage >= 4 && usage <= 0x38)
        {
            char ch = shift ? UpperKeyMap[usage - 4] : LowerKeyMap[usage - 4];
            if (ch != '\0') return ch;
        }

        return usage switch
        {
            0x29 => InputKey.Escape,
            >= 0x3A and <= 0x45 => InputKey.F1 + (uint)(usage - 0x3A),
            0x49 => InputKey.Insert,
            0x4A => InputKey.Home,
            0x4B => InputKey.PageUp,
            0x4C => InputKey.Delete,
            0x4D => InputKey.End,
            0x4E => InputKey.PageDown,
            0x4F => InputKey.Right,
            0x50 => InputKey.Left,
            0x51 => InputKey.Down,
            0x52 => InputKey.Up,
            _ => 0,
        };
    }
}