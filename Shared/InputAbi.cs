namespace SharpKernel.Abi;

public static class InputEventType
{
    public const uint KeyDown = 1;
    public const uint KeyUp = 2;
}

public static class InputModifiers
{
    public const uint Shift = 1, Control = 2, Alt = 4;
}

/// <summary>Values match Keyboard.Key* in the kernel.</summary>
public static class InputKey
{
    public const uint Escape = 0x100, Up = 0x101, Down = 0x102, Left = 0x103, Right = 0x104,
                      Home = 0x105, End = 0x106, PageUp = 0x107, PageDown = 0x108,
                      Insert = 0x109, Delete = 0x10A, F1 = 0x110;
}