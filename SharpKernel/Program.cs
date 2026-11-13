using System;
using System.Runtime.CompilerServices;

namespace System.Runtime.CompilerServices
{
    internal enum UnsafeAccessorKind { Constructor, Method, StaticMethod, Field, StaticField }

    internal sealed class UnsafeAccessorAttribute : Attribute
    {
        public UnsafeAccessorAttribute(UnsafeAccessorKind kind) { Kind = kind; }
        public UnsafeAccessorKind Kind { get; }
        public string? Name { get; set; }
    }
}

// All UEFI struct/constant definitions live in Uefi.cs.

// ---- Output helpers ----

static unsafe class Efi
{
    public static EfiSystemTable* ST;

    static void Write(char* s)
    {
        if (Gfx.Enabled) Gfx.Write(s);
        else ST->ConOut->OutputString(ST->ConOut, s);
    }

    public static void Clear()
    {
        if (Gfx.Enabled) Gfx.Clear();
        else ST->ConOut->ClearScreen(ST->ConOut);
    }

    public static void Print(string s)
    {
        char* buf = stackalloc char[256];
        int n = 0;
        for (int i = 0; i < s.Length && n < 254; i++)
        {
            if (s[i] == '\n') buf[n++] = '\r';   // UEFI wants CRLF
            buf[n++] = s[i];
        }
        buf[n] = '\0';
        Write(buf);
    }

    public static void PrintHex(ulong v)
    {
        char* buf = stackalloc char[19];
        buf[0] = '0'; buf[1] = 'x';
        for (int i = 0; i < 16; i++)
        {
            int nibble = (int)((v >> (60 - i * 4)) & 0xF);
            buf[2 + i] = (char)(nibble < 10 ? '0' + nibble : 'A' + (nibble - 10));
        }
        buf[18] = '\0';
        Write(buf);
    }

    public static void PrintDec(uint v)
    {
        char* buf = stackalloc char[12];
        int pos = 11;
        buf[pos] = '\0';
        if (v == 0) buf[--pos] = '0';
        while (v != 0) { buf[--pos] = (char)('0' + (int)(v % 10)); v /= 10; }
        Write(buf + pos);
    }

    public static void PrintRaw(char* utf16) => Write(utf16);

    public static void PrintStatus(string label, ulong status)
    {
        Print(label);
        PrintHex(status);
        Print(EfiStatus.IsError(status) ? "  (ERROR)\n" : "  (ok)\n");
    }

    // Blocks until a key is pressed, then returns it (no busy loop).
    public static EfiInputKey WaitKey()
    {
        EfiInputKey key = default;
        void* ev = ST->ConIn->WaitForKey;
        ulong idx;
        while (true)
        {
            ST->BootServices->WaitForEvent(1, &ev, &idx);
            ulong st = ST->ConIn->ReadKeyStroke(ST->ConIn, &key);
            if (!EfiStatus.IsError(st)) return key;
        }
    }

    public static void Halt()
    {
        while (true) { }
    }
}

unsafe class Program
{
    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "s_efiSystemTable")]
    static extern ref void* GetEfiSystemTable(object? _);

    static void Main()
    {
        Console.WriteLine("SharpKernel booted on bare metal!");

        void* raw = GetEfiSystemTable(null);
        if (raw == null)
        {
            Console.WriteLine("FAIL: system table pointer is NULL");
            Efi.Halt();
        }

        Efi.ST = (EfiSystemTable*)raw;
        EfiSystemTable* st = Efi.ST;

        // Firmware reboots us after ~5 minutes unless the watchdog is disabled.
        st->BootServices->SetWatchdogTimer(0, 0, 0, null);

        Efi.Print("\n[step 2] UEFI structs\n");

        // --- system table header ---
        Efi.Print("  pointer   : "); Efi.PrintHex((ulong)raw); Efi.Print("\n");

        Efi.Print("  signature : "); Efi.PrintHex(st->Hdr.Signature);
        Efi.Print(st->Hdr.Signature == 0x5453595320494249UL ? "  (OK, 'IBI SYST')\n" : "  (BAD)\n");

        Efi.Print("  UEFI spec : ");
        Efi.PrintDec(st->Hdr.Revision >> 16); Efi.Print(".");
        Efi.PrintDec(st->Hdr.Revision & 0xFFFF); Efi.Print("\n");

        Efi.Print("  vendor    : "); Efi.PrintRaw(st->FirmwareVendor); Efi.Print("\n");

        Efi.Print("  config tbl: "); Efi.PrintDec((uint)st->NumberOfTableEntries);
        Efi.Print(" entries\n");

        // --- verify the other service tables have sane headers ---
        Efi.Print("  boot svc  : "); Efi.PrintHex(st->BootServices->Hdr.Signature);
        Efi.Print(st->BootServices->Hdr.Signature == 0x56524553544F4F42UL ? "  (OK, 'BOOTSERV')\n" : "  (BAD)\n");

        Efi.Print("  runtime   : "); Efi.PrintHex(st->RuntimeServices->Hdr.Signature);
        Efi.Print(st->RuntimeServices->Hdr.Signature == 0x56524553544E5552UL ? "  (OK, 'RUNTSERV')\n" : "  (BAD)\n");

        // --- text output mode ---
        Efi.Print("  console   : mode ");
        Efi.PrintDec((uint)st->ConOut->Mode->Mode);
        Efi.Print(" of ");
        Efi.PrintDec((uint)st->ConOut->Mode->MaxMode);
        Efi.Print("\n");

        // --- GOP via LocateProtocol (tests BootServices offsets) ---
        EfiGuid gopGuid = EfiGuids.GraphicsOutput();
        EfiGraphicsOutput* gop = null;
        ulong status = st->BootServices->LocateProtocol(&gopGuid, null, (void**)&gop);
        Efi.PrintStatus("  GOP status: ", status);

        if (!EfiStatus.IsError(status))
        {
            EfiGopMode* mode = gop->Mode;
            Efi.Print("  res       : ");
            Efi.PrintDec(mode->Info->HorizontalResolution); Efi.Print("x");
            Efi.PrintDec(mode->Info->VerticalResolution); Efi.Print("\n");

            Efi.Print("  stride    : "); Efi.PrintDec(mode->Info->PixelsPerScanLine); Efi.Print(" px\n");
            Efi.Print("  format    : "); Efi.PrintDec(mode->Info->PixelFormat);
            Efi.Print(mode->Info->PixelFormat == EfiPixelFormat.BlueGreenRedReserved8 ? "  (BGRx)\n" :
                      mode->Info->PixelFormat == EfiPixelFormat.RedGreenBlueReserved8 ? "  (RGBx)\n" :
                      mode->Info->PixelFormat == EfiPixelFormat.BitMask ? "  (bitmask)\n" : "  (blt only)\n");

            Efi.Print("  fb base   : "); Efi.PrintHex(mode->FrameBufferBase); Efi.Print("\n");
            Efi.Print("  fb size   : "); Efi.PrintHex(mode->FrameBufferSize); Efi.Print("\n");
        }

        if (Gfx.Init())
        {
            Gfx.Print("Framebuffer console online.\n");
            Gfx.Print("Color bars:\n");
            Gfx.ColorBars();
            Gfx.Print("Cols x Rows: ");
            // use your own decimal printer, or reuse Efi.PrintDec for now
        }
        else
        {
            Efi.Print("GOP init failed (BltOnly?)\n");
        }

        if (Pmm.Init())
        {
            Efi.Print("  pmm arena : "); Efi.PrintHex(Pmm.ArenaBase);
            Efi.Print("  "); Efi.PrintDec((uint)(Pmm.ArenaFrames / 256)); Efi.Print(" MiB\n");
        }
        else
        {
            Efi.Print("  pmm init FAILED\n");
        }

        Shell.Run("clear"); // clear the screen before showing the shell prompt

        // --- keyboard via ConIn + WaitForEvent (tests ConIn / WaitForKey / ReadKeyStroke) ---
        Efi.Print("\npress a key...\n");
        Shell.Run();
    }
}