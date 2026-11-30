using SharpKernel.Boot;
using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Devices;
using SharpKernel.Memory;
using SharpKernel.Processes;

public static unsafe partial class Shell
{
    private const int MaxLineLength = 128;

    public static void Run()
    {
        char* line = stackalloc char[MaxLineLength];
        KernelConsole.Write("\nSharpKernel shell. Type 'help'.\n");

        while (true)
        {
            KernelConsole.Write("> ");
            int length = ReadLineWithCursor(line, MaxLineLength);
            Execute(line, length);
        }
    }

    private static void PutChar(char c)
    {
        char* buffer = stackalloc char[2];
        buffer[0] = c;
        buffer[1] = '\0';
        KernelConsole.WriteRaw(buffer);
    }

    private static int ReadLineWithCursor(char* line, int max)
    {
        int length = 0;
        int cursor = 0;

        while (true)
        {
            EfiInputKey key = KernelConsole.ReadKeyBlocking();
            char c = key.UnicodeChar;

            if (c == '\r' || c == '\n')
            {
                KernelConsole.Write("\n");
                line[length] = '\0';
                return length;
            }

            if (c == '\b')
            {
                if (cursor > 0)
                {
                    for (int i = cursor - 1; i < length - 1; i++) line[i] = line[i + 1];
                    length--;
                    cursor--;
                    KernelConsole.Write("\b");
                    for (int i = cursor; i < length; i++) PutChar(line[i]);
                    KernelConsole.Write(" \b");
                    for (int i = cursor; i < length; i++) KernelConsole.Write("\b");
                }
                continue;
            }

            if (key.ScanCode == 0x01) // Left arrow
            {
                if (cursor > 0) { cursor--; KernelConsole.Write("\b"); }
                continue;
            }
            if (key.ScanCode == 0x02) // Right arrow
            {
                if (cursor < length) { PutChar(line[cursor++]); }
                continue;
            }
            if (key.ScanCode == 0x05) // Home
            {
                while (cursor > 0) { cursor--; KernelConsole.Write("\b"); }
                continue;
            }
            if (key.ScanCode == 0x06) // End
            {
                while (cursor < length) PutChar(line[cursor++]);
                continue;
            }

            if (c >= ' ' && c <= '~' && length < max - 1)
            {
                for (int i = length; i > cursor; i--) line[i] = line[i - 1];
                line[cursor] = c;
                length++;
                for (int i = cursor; i < length; i++) PutChar(line[i]);
                cursor++;
                for (int i = cursor; i < length; i++) KernelConsole.Write("\b");
            }
        }
    }

    private static bool Equals(char* buffer, int length, string expected)
    {
        if (length != expected.Length) return false;
        for (int i = 0; i < length; i++)
        {
            if (buffer[i] != expected[i]) return false;
        }
        return true;
    }

    private static void Execute(char* line, int length)
    {
        while (length > 0 && line[length - 1] == ' ') length--;
        int start = 0;
        while (start < length && line[start] == ' ') start++;

        char* cmd = line + start;
        length -= start;
        if (length == 0) return;

        if (Equals(cmd, length, "help")) PrintHelp();
        else if (Equals(cmd, length, "clear")) KernelConsole.Clear();
        else if (Equals(cmd, length, "gop")) PrintGopInfo();
        else if (Equals(cmd, length, "apic")) PrintApicInfo();
        else if (Equals(cmd, length, "stack")) PrintStackInfo();
        else if (Equals(cmd, length, "init")) InitLauncher.Run();
        else if (Equals(cmd, length, "reboot"))
        {
            KernelConsole.SystemTable->RuntimeServices->ResetSystem(EfiResetType.Cold, 0, 0, null);
        }
        else if (Equals(cmd, length, "shutdown"))
        {
            KernelConsole.SystemTable->RuntimeServices->ResetSystem(EfiResetType.Shutdown, 0, 0, null);
        }
        else
        {
            KernelConsole.Write("  unknown command (try 'help')\n");
        }
    }

    private static void PrintHelp()
    {
        KernelConsole.Write("  help  clear  init  apic  stack  gop  reboot  shutdown\n");
    }

    private static void PrintGopInfo()
    {
        if (BootHandoff.HasBootServicesExited)
        {
            KernelConsole.Write("  (needs boot services)\n");
            return;
        }

        EfiGuid guid = EfiGuids.GraphicsOutput();
        EfiGraphicsOutput* gop = null;
        ulong status = KernelConsole.SystemTable->BootServices->LocateProtocol(&guid, null, (void**)&gop);
        if (EfiStatus.IsError(status))
        {
            KernelConsole.WriteStatus("  GOP failed: ", status);
            return;
        }

        EfiGopMode* mode = gop->Mode;
        KernelConsole.Write("  res    : "); KernelConsole.WriteDecimal(mode->Info->HorizontalResolution);
        KernelConsole.Write("x"); KernelConsole.WriteDecimal(mode->Info->VerticalResolution); KernelConsole.Write("\n");
        KernelConsole.Write("  stride : "); KernelConsole.WriteDecimal(mode->Info->PixelsPerScanLine); KernelConsole.Write(" px\n");
        KernelConsole.Write("  format : "); KernelConsole.WriteDecimal(mode->Info->PixelFormat); KernelConsole.Write("\n");
        KernelConsole.Write("  base   : "); KernelConsole.WriteHex(mode->FrameBufferBase); KernelConsole.Write("\n");
        KernelConsole.Write("  size   : "); KernelConsole.WriteHex(mode->FrameBufferSize); KernelConsole.Write("\n");
    }

    private static void PrintApicInfo()
    {
        KernelConsole.Write("  mode    : ");
        KernelConsole.Write(LocalApic.IsActive ? "APIC (8259 masked)\n" : "legacy PIC\n");
        if (!LocalApic.IsActive) return;

        KernelConsole.Write("  lapic   : "); KernelConsole.WriteHex(LocalApic.BaseAddress);
        KernelConsole.Write("  id "); KernelConsole.WriteDecimal(LocalApic.BootstrapApicId); KernelConsole.Write("\n");
        KernelConsole.Write("  timer   : "); KernelConsole.WriteDecimal((uint)LocalApic.TimerCountsPerMillisecond);
        KernelConsole.Write(" counts/ms (divide 16)\n");
        KernelConsole.Write("  tsc     : "); KernelConsole.WriteDecimal((uint)(LocalApic.TscFrequencyKilohertz / 1000)); KernelConsole.Write(" MHz\n");
        KernelConsole.Write("  kbd irq : "); KernelConsole.Write(LocalApic.IsKeyboardIrqActive ? "via IOAPIC, on\n" : "off (polling)\n");
        KernelConsole.Write("  ticks   : "); KernelConsole.WriteDecimal((uint)Processor.Ticks); KernelConsole.Write("\n");
    }

    private static void PrintStackInfo()
    {
        ulong here = 0;
        ulong sp = (ulong)&here;
        KernelConsole.Write("  guard   : "); KernelConsole.WriteHex(KernelStack.BootGuard.Value); KernelConsole.Write("\n");
        KernelConsole.Write("  guard is: ");
        KernelConsole.Write(PageTables.IsMapped(new VirtualAddress(KernelStack.BootGuard.Value)) ? "MAPPED (bad!)\n" : "unmapped\n");
        KernelConsole.Write("  range   : "); KernelConsole.WriteHex(KernelStack.BootBase.Value);
        KernelConsole.Write(" - "); KernelConsole.WriteHex(KernelStack.BootTop.Value); KernelConsole.Write("\n");
        KernelConsole.Write("  sp      : "); KernelConsole.WriteHex(sp);
        KernelConsole.Write(sp >= KernelStack.BootBase.Value && sp < KernelStack.BootTop.Value ? "  (on kernel stack)\n" : "  (NOT on kernel stack!)\n");
        KernelConsole.Write("  used    : "); KernelConsole.WriteDecimal((uint)(KernelStack.BootTop.Value - sp)); KernelConsole.Write(" bytes\n");
    }
}
