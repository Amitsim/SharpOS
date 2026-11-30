using System.Runtime.InteropServices;

namespace SharpKernel.Abi;

public static class InputEventType
{
    public const uint KeyDown = 1;
    public const uint KeyUp = 2;
}

public static class InputModifiers
{
    public const uint Shift = 1;
    public const uint Control = 2;
    public const uint Alt = 4;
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
/// Keyboard event payload delivered over an input channel (8 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 8)]
public struct InputEventRecord
{
    public uint Key;
    public uint Modifiers;
}
