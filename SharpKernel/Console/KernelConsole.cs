using SharpKernel.Boot;
using SharpKernel.Cpu;
using SharpKernel.Devices;
using SharpKernel.Console;
using SharpKernel.Synchronization;
using SharpKernel.Text;

namespace SharpKernel.Console;

/// <summary>
/// Kernel text console: routes to UEFI <c>ConOut</c> before <c>ExitBootServices</c>,
/// and to the GOP framebuffer console once initialized or after UEFI exits.
/// </summary>
internal static unsafe class KernelConsole
{
    public static EfiSystemTable* SystemTable { get; private set; }

    public static uint ForegroundColor
    {
        get => FramebufferConsole.ForegroundColor;
        set => FramebufferConsole.ForegroundColor = value;
    }

    /// <summary>Associates the UEFI system table for pre-exit <c>ConOut</c> and <c>ConIn</c> console I/O.</summary>
    public static void InitializeBootServices(EfiSystemTable* systemTable)
    {
        SystemTable = systemTable;
    }

    private static SpinLockScope EnterLockIfReady() =>
        Locks.IsReady && Processor.IsReady && !Processor.IsPanicking
            ? Locks.Console.Enter()
            : default;

    /// <summary>Writes a null-terminated UTF-16 string to the active console under the console spinlock.</summary>
    public static void WriteRaw(char* utf16NullTerminated)
    {
        using (EnterLockIfReady())
        {
            Serial.WriteRaw(utf16NullTerminated);
            if (FramebufferConsole.IsEnabled)
            {
                FramebufferConsole.WriteRaw(utf16NullTerminated);
            }
            else if (!BootHandoff.HasBootServicesExited && SystemTable != null)
            {
                SystemTable->ConOut->OutputString(SystemTable->ConOut, utf16NullTerminated);
            }
        }
    }

    /// <summary>Clears the active text or framebuffer console.</summary>
    public static void Clear()
    {
        using (EnterLockIfReady())
        {
            if (FramebufferConsole.IsEnabled)
            {
                FramebufferConsole.Clear();
            }
            else if (!BootHandoff.HasBootServicesExited && SystemTable != null)
            {
                SystemTable->ConOut->ClearScreen(SystemTable->ConOut);
            }
        }
    }

    /// <summary>Writes a managed string to the console, expanding LF to CRLF for UEFI <c>ConOut</c> compatibility.</summary>
    public static void Write(string text)
    {
        char* buffer = stackalloc char[256];
        int length = 0;

        for (int i = 0; i < text.Length && length < 254; i++)
        {
            if (text[i] == '\n')
            {
                buffer[length++] = '\r'; // UEFI ConOut requires CRLF
            }
            buffer[length++] = text[i];
        }

        buffer[length] = '\0';
        WriteRaw(buffer);
    }

    /// <summary>Writes a managed string followed by a newline to the console.</summary>
    public static void WriteLine(string text)
    {
        Write(text);
        Write("\n");
    }

    /// <summary>Writes <paramref name="value"/> as a <c>0x</c>-prefixed hexadecimal value.</summary>
    public static void WriteHex(ulong value, int digits = 16)
    {
        char* buffer = stackalloc char[19];
        Ascii.FormatHex(value, buffer, digits);
        WriteRaw(buffer);
    }

    /// <summary>Writes <paramref name="value"/> in unsigned decimal.</summary>
    public static void WriteDecimal(uint value)
    {
        char* buffer = stackalloc char[12];
        char* formatted = Ascii.FormatUInt32(value, buffer, 12);
        WriteRaw(formatted);
    }

    /// <summary>Writes value as a 0x-prefixed hex string followed by a newline.</summary>
    public static void WriteHexLine(ulong value, int digits = 16)
    {
        WriteHex(value, digits);
        Write("\n");
    }

    /// <summary>Writes label followed by value as hex and a newline.</summary>
    public static void WriteHexLine(string label, ulong value, int digits = 16)
    {
        Write(label);
        WriteHex(value, digits);
        Write("\n");
    }

    /// <summary>Writes value in decimal followed by a newline.</summary>
    public static void WriteDecLine(uint value)
    {
        WriteDecimal(value);
        Write("\n");
    }

    /// <summary>Writes label followed by value in decimal and a newline.</summary>
    public static void WriteDecLine(string label, uint value)
    {
        Write(label);
        WriteDecimal(value);
        Write("\n");
    }

    /// <summary>Writes label followed by 64-bit value in decimal and a newline.</summary>
    public static void WriteDecLine(string label, ulong value)
    {
        Write(label);
        WriteDecimal((uint)value);
        Write("\n");
    }

    /// <summary>Writes <paramref name="label"/>, the UEFI <paramref name="status"/> code in hex, and an OK/ERROR indicator.</summary>
    public static void WriteStatus(string label, ulong status)
    {
        Write(label);
        WriteHex(status);
        Write(EfiStatus.IsError(status) ? "  (ERROR)\n" : "  (ok)\n");
    }

    /// <summary>
    /// Blocks until a key is pressed, using UEFI before exit and the PS/2/USB driver afterward.
    /// </summary>
    public static EfiInputKey ReadKeyBlocking()
    {
        EfiInputKey key = default;
        if (BootHandoff.HasBootServicesExited)
        {
            key.UnicodeChar = (char)Keyboard.ReadBlocking();
            return key;
        }

        void* waitEvent = SystemTable->ConIn->WaitForKey;
        ulong index;
        while (true)
        {
            SystemTable->BootServices->WaitForEvent(1, &waitEvent, &index);
            ulong status = SystemTable->ConIn->ReadKeyStroke(SystemTable->ConIn, &key);
            if (!EfiStatus.IsError(status))
            {
                return key;
            }
        }
    }

    /// <summary>Halts the calling CPU indefinitely in a low-power <c>HLT</c> loop.</summary>
    public static void HaltForever()
    {
        while (true)
        {
            if (Processor.IsReady)
            {
                Processor.Hlt();
            }
        }
    }
}
