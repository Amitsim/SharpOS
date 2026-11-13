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

// ---- Minimal UEFI definitions (full versions come in step 2) ----

unsafe struct EfiTableHeader
{
    public ulong Signature;
    public uint Revision;
    public uint HeaderSize;
    public uint Crc32;
    public uint Reserved;
}

unsafe struct EfiSimpleTextOutput
{
    public void* Reset;
    public delegate* unmanaged<EfiSimpleTextOutput*, char*, ulong> OutputString;
    // remaining fields omitted; we only access this struct through a pointer
}

unsafe struct EfiSystemTable
{
    public EfiTableHeader Hdr;          // offset 0
    public char* FirmwareVendor;        // 24
    public uint FirmwareRevision;       // 32 (+4 padding)
    public void* ConsoleInHandle;       // 40
    public void* ConIn;                 // 48
    public void* ConsoleOutHandle;      // 56
    public EfiSimpleTextOutput* ConOut; // 64
    public void* StandardErrorHandle;   // 72
    public void* StdErr;                // 80
    public void* RuntimeServices;       // 88
    public void* BootServices;          // 96
    public ulong NumberOfTableEntries;  // 104
    public void* ConfigurationTable;    // 112
}

// ---- Tiny output helpers ----

static unsafe class Efi
{
    public static EfiSystemTable* ST;

    static void Write(char* s) => ST->ConOut->OutputString(ST->ConOut, s);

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
            while (true) { }
        }

        Efi.ST = (EfiSystemTable*)raw;

        Efi.Print("\n[step 1] EFI system table via ConOut\n");

        Efi.Print("  pointer   : "); Efi.PrintHex((ulong)raw); Efi.Print("\n");

        Efi.Print("  signature : "); Efi.PrintHex(Efi.ST->Hdr.Signature);
        Efi.Print(Efi.ST->Hdr.Signature == 0x5453595320494249UL ? "  (OK, 'IBI SYST')\n" : "  (BAD)\n");

        Efi.Print("  UEFI spec : ");
        Efi.PrintDec(Efi.ST->Hdr.Revision >> 16); Efi.Print(".");
        Efi.PrintDec(Efi.ST->Hdr.Revision & 0xFFFF); Efi.Print("\n");

        Efi.Print("  vendor    : "); Efi.PrintRaw(Efi.ST->FirmwareVendor); Efi.Print("\n");

        Efi.Print("  config tbl: "); Efi.PrintDec((uint)Efi.ST->NumberOfTableEntries);
        Efi.Print(" entries\n");

        while (true) { }
    }
}