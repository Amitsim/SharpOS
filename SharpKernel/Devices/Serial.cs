// COM1 (0x3F8) 115200 8N1 serial logger. KernelConsole mirrors everything here, so kernel logs stay readable
// while the framebuffer console is suspended for a graphical desktop.
//
// Needs the port-I/O stubs, so call Initialize() after Processor.Prepare().

using SharpKernel.Cpu;

namespace SharpKernel.Devices;

internal static unsafe class Serial
{
    private const int Com1 = 0x3F8;

    private static bool s_lastWasCr;
    private static bool s_dead;

    public static bool IsPresent { get; private set; }

    private static void Out(int register, byte value) => Processor.WritePortByte((ushort)(Com1 + register), value);
    private static byte In(int register) => Processor.ReadPortByte((ushort)(Com1 + register));

    public static void Initialize()
    {
        // Scratch register must hold a value, otherwise there is no 16450+ UART here.
        Out(7, 0xA5);
        if (In(7) != 0xA5) return;

        Out(1, 0x00);   // interrupts off
        Out(3, 0x80);   // DLAB on
        Out(0, 0x01);   // divisor 1 = 115200
        Out(1, 0x00);
        Out(3, 0x03);   // 8N1, DLAB off
        Out(2, 0xC7);   // FIFO on, cleared, 14-byte threshold
        Out(4, 0x0B);   // DTR | RTS | OUT2

        // Loopback self test
        Out(4, 0x1E);
        Out(0, 0xAE);
        if (In(0) != 0xAE) return;
        Out(4, 0x0F);   // normal operation

        IsPresent = true;
        s_dead = false;
    }

    private static void PutByte(byte value)
    {
        for (int i = 0; i < 100000; i++)
        {
            if ((In(5) & 0x20) != 0)
            {
                Out(0, value);
                return;
            }
        }

        s_dead = true; // transmitter stuck: stop writing instead of slowing every log line
    }

    /// <summary>Writes a null-terminated UTF-16 string as ASCII, expanding LF to CRLF.</summary>
    public static void WriteRaw(char* utf16NullTerminated)
    {
        if (!IsPresent || s_dead) return;

        for (; *utf16NullTerminated != '\0'; utf16NullTerminated++)
        {
            char c = *utf16NullTerminated;
            if (c == '\n' && !s_lastWasCr) PutByte((byte)'\r');
            s_lastWasCr = c == '\r';

            PutByte(c < 0x80 ? (byte)c : (byte)'?');
            if (s_dead) return;
        }
    }
}