using System.Runtime.InteropServices;

namespace SharpKernel.Abi;

/// <summary>Event types delivered over an input channel (the channel message Type).</summary>
public static class InputEventType
{
    public const uint KeyDown = 1;
    public const uint KeyUp = 2;
    public const uint MouseMove = 3;    // payload: MouseEventRecord, Buttons = state during the motion
    public const uint MouseButton = 4;  // payload: MouseEventRecord, Detail = mask of buttons that changed
    public const uint MouseWheel = 5;   // payload: MouseEventRecord, Detail = signed notches, positive = away from user (scroll up)
}

/// <summary>Kinds accepted by <see cref="RingOperation.PostInputEvent"/> in Arg1 (key events reuse <see cref="InputEventType"/>).</summary>
public static class InputPostKind
{
    /// <summary>Arg2 = dx, Arg3 = dy (signed, +y = down), Arg4 = button state, Arg5 = wheel (signed, +up).</summary>
    public const uint MouseRelative = 16;

    /// <summary>Arg2 = x, Arg3 = y normalized to 0..32767 over the whole screen, Arg4 = button state, Arg5 = wheel (signed, +up).</summary>
    public const uint MouseAbsolute = 17;

    /// <summary>Arg2 = current InputModifiers bits. USB keyboards report modifiers separately from keys.</summary>
    public const uint Modifiers = 18;
}

/// <summary>Flags for RingOperation.OpenInput (Arg0).</summary>
public static class InputOpenFlags
{
    public const uint None = 0;
    public const uint Mouse = 1;   // also deliver MouseMove/MouseButton/MouseWheel
}

public static class InputModifiers
{
    public const uint Shift = 1;
    public const uint Control = 2;
    public const uint Alt = 4;
}

public static class MouseButtons
{
    public const uint Left = 1;
    public const uint Right = 2;
    public const uint Middle = 4;
}

/// <summary>Values match Keyboard.Key* in the kernel.</summary>
public static class InputKey
{
    public const uint Escape = 0x100;
    public const uint Up = 0x101;
    public const uint Down = 0x102;
    public const uint Left = 0x103;
    public const uint Right = 0x104;
    public const uint Home = 0x105;
    public const uint End = 0x106;
    public const uint PageUp = 0x107;
    public const uint PageDown = 0x108;
    public const uint Insert = 0x109;
    public const uint Delete = 0x10A;
    public const uint F1 = 0x110;
}

/// <summary>
/// Keyboard event payload delivered over an input channel (8 bytes of a 16-byte payload).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 8)]
public struct InputEventRecord
{
    public uint Key;
    public uint Modifiers;
}

/// <summary>
/// Mouse event payload delivered over an input channel (28 bytes).
/// X/Y are absolute screen pixels and always the truth; DeltaX/DeltaY are the motion actually applied
/// (clamped at the screen edge) and are summed when events are coalesced.
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 28)]
public struct MouseEventRecord
{
    public int X;
    public int Y;
    public int DeltaX;
    public int DeltaY;
    public uint Buttons;    // state after this event (state during motion for MouseMove)
    public int Detail;      // MouseButton: changed mask; MouseWheel: notches; otherwise 0
    public uint Modifiers;  // InputModifiers bits at the time of the event
}