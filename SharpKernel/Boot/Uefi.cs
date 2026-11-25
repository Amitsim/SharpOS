// Uefi.cs - UEFI 2.x definitions for x86-64 (all pointers 8 bytes, UINTN = 8 bytes).
// Layout rules: fields are in spec order, and C#'s default sequential layout
// applies natural alignment, which matches the UEFI C ABI on x64.
// Every function-pointer slot is kept (as void* if unused) so offsets stay correct.
//
// Conventions used below:
//   EFI_STATUS / UINTN -> ulong
//   BOOLEAN            -> byte (1 byte in UEFI; C# bool marshalling is not safe here)
//   EFI_EVENT/HANDLE   -> void*
//   CHAR16             -> char

// ---------------------------------------------------------------- basics

namespace SharpKernel.Boot;

public unsafe struct EfiTableHeader
{
    public ulong Signature;
    public uint Revision;
    public uint HeaderSize;
    public uint Crc32;
    public uint Reserved;
}

public unsafe struct EfiGuid
{
    public uint Data1;
    public ushort Data2;
    public ushort Data3;
    public byte D0, D1, D2, D3, D4, D5, D6, D7;

    public EfiGuid(uint a, ushort b, ushort c, byte d0, byte d1, byte d2, byte d3, byte d4, byte d5, byte d6, byte d7)
    {
        Data1 = a; Data2 = b; Data3 = c;
        D0 = d0; D1 = d1; D2 = d2; D3 = d3; D4 = d4; D5 = d5; D6 = d6; D7 = d7;
    }
}

// Methods instead of static readonly fields: avoids static constructors, which
// are risky under --stdlib:zero.
static class EfiGuids
{
    public static EfiGuid GraphicsOutput() =>
        new EfiGuid(0x9042A9DE, 0x23DC, 0x4A38, 0x96, 0xFB, 0x7A, 0xDE, 0xD0, 0x80, 0x51, 0x6A);

    public static EfiGuid Acpi20() =>
        new EfiGuid(0x8868E871, 0xE4F1, 0x11D3, 0xBC, 0x22, 0x00, 0x80, 0xC7, 0x3C, 0x88, 0x81);

    public static EfiGuid Acpi10() =>
        new EfiGuid(0xEB9D2D30, 0x2D88, 0x11D3, 0x9A, 0x16, 0x00, 0x90, 0x27, 0x3F, 0xC1, 0x4D);

    public static EfiGuid LoadedImage() =>
        new EfiGuid(0x5B1B31A1, 0x9562, 0x11D2, 0x8E, 0x3F, 0x00, 0xA0, 0xC9, 0x69, 0x72, 0x3B);
}

static class EfiStatus
{
    public const ulong Success = 0;
    public const ulong ErrorBit = 0x8000000000000000UL;
    public const ulong BufferTooSmall = ErrorBit | 5;
    public const ulong InvalidParameter = ErrorBit | 2;
    public const ulong Unsupported = ErrorBit | 3;
    public const ulong NotReady = ErrorBit | 6;
    public const ulong DeviceError = ErrorBit | 7;
    public const ulong NotFound = ErrorBit | 14;

    public static bool IsError(ulong s) => (s & ErrorBit) != 0;
}

static class EfiMemoryType
{
    public const uint Reserved = 0;
    public const uint LoaderCode = 1;
    public const uint LoaderData = 2;
    public const uint BootServicesCode = 3;
    public const uint BootServicesData = 4;
    public const uint RuntimeServicesCode = 5;
    public const uint RuntimeServicesData = 6;
    public const uint Conventional = 7;
    public const uint Unusable = 8;
    public const uint AcpiReclaim = 9;
    public const uint AcpiNvs = 10;
    public const uint MemoryMappedIO = 11;
    public const uint MemoryMappedIOPortSpace = 12;
    public const uint PalCode = 13;
    public const uint PersistentMemory = 14;
}

static class EfiAllocateType
{
    public const uint AnyPages = 0;
    public const uint MaxAddress = 1;
    public const uint Address = 2;
}

static class EfiScanCode
{
    public const ushort Null = 0x00;
    public const ushort Up = 0x01;
    public const ushort Down = 0x02;
    public const ushort Right = 0x03;
    public const ushort Left = 0x04;
    public const ushort Home = 0x05;
    public const ushort End = 0x06;
    public const ushort Insert = 0x07;
    public const ushort Delete = 0x08;
    public const ushort PageUp = 0x09;
    public const ushort PageDown = 0x0A;
    public const ushort Escape = 0x17;
}

static class EfiPixelFormat
{
    public const uint RedGreenBlueReserved8 = 0; // bytes in memory: R G B x
    public const uint BlueGreenRedReserved8 = 1; // bytes in memory: B G R x
    public const uint BitMask = 2;
    public const uint BltOnly = 3;               // no linear framebuffer!
}

// ---------------------------------------------------------------- memory map

// NOTE: firmware may report a DescriptorSize larger than sizeof(EfiMemoryDescriptor)
// (40). Always walk the map as: (EfiMemoryDescriptor*)((byte*)map + i * descriptorSize).
public unsafe struct EfiMemoryDescriptor
{
    public uint Type;            // offset 0 (+4 padding)
    public ulong PhysicalStart;  // 8
    public ulong VirtualStart;   // 16
    public ulong NumberOfPages;  // 24 (4 KiB pages)
    public ulong Attribute;      // 32
}

// ---------------------------------------------------------------- text input

public unsafe struct EfiInputKey
{
    public ushort ScanCode;
    public char UnicodeChar;
}

public unsafe struct EfiSimpleTextInput
{
    // EFI_STATUS Reset(this, BOOLEAN ExtendedVerification)
    public delegate* unmanaged<EfiSimpleTextInput*, byte, ulong> Reset;
    // EFI_STATUS ReadKeyStroke(this, EFI_INPUT_KEY* Key)  -> EFI_NOT_READY if no key
    public delegate* unmanaged<EfiSimpleTextInput*, EfiInputKey*, ulong> ReadKeyStroke;
    // EFI_EVENT, pass &WaitForKey to BootServices->WaitForEvent
    public void* WaitForKey;
}

// ---------------------------------------------------------------- text output

public unsafe struct EfiSimpleTextOutputMode
{
    public int MaxMode;
    public int Mode;
    public int Attribute;
    public int CursorColumn;
    public int CursorRow;
    public byte CursorVisible;
}

public unsafe struct EfiSimpleTextOutput
{
    public delegate* unmanaged<EfiSimpleTextOutput*, byte, ulong> Reset;
    public delegate* unmanaged<EfiSimpleTextOutput*, char*, ulong> OutputString;
    public delegate* unmanaged<EfiSimpleTextOutput*, char*, ulong> TestString;
    public delegate* unmanaged<EfiSimpleTextOutput*, ulong, ulong*, ulong*, ulong> QueryMode;
    public delegate* unmanaged<EfiSimpleTextOutput*, ulong, ulong> SetMode;
    // attribute = foreground | (background << 4); e.g. 0x0F = white on black
    public delegate* unmanaged<EfiSimpleTextOutput*, ulong, ulong> SetAttribute;
    public delegate* unmanaged<EfiSimpleTextOutput*, ulong> ClearScreen;
    public delegate* unmanaged<EfiSimpleTextOutput*, ulong, ulong, ulong> SetCursorPosition;
    public delegate* unmanaged<EfiSimpleTextOutput*, byte, ulong> EnableCursor;
    public EfiSimpleTextOutputMode* Mode;
}

// ---------------------------------------------------------------- protocols
static class EfiLocateSearchType
{
    public const uint AllHandles = 0;
    public const uint ByRegisterNotify = 1;
    public const uint ByProtocol = 2;
}

public unsafe struct EfiLoadedImage
{
    public uint Revision;          // 0 (+4 padding)
    public void* ParentHandle;     // 8
    public void* SystemTable;      // 16
    public void* DeviceHandle;     // 24
    public void* FilePath;         // 32
    public void* Reserved;         // 40
    public uint LoadOptionsSize;   // 48 (+4 padding)
    public void* LoadOptions;      // 56
    public void* ImageBase;        // 64
    public ulong ImageSize;        // 72
}

// ---------------------------------------------------------------- boot services

public unsafe struct EfiBootServices
{
    public EfiTableHeader Hdr;

    // Task priority
    public void* RaiseTpl;
    public void* RestoreTpl;

    // Memory
    // AllocatePages(uint type, uint memoryType, UINTN pages, ulong* physAddr)
    public delegate* unmanaged<uint, uint, ulong, ulong*, ulong> AllocatePages;
    // FreePages(ulong physAddr, UINTN pages)
    public delegate* unmanaged<ulong, ulong, ulong> FreePages;
    // GetMemoryMap(UINTN* mapSize, desc* map, UINTN* mapKey, UINTN* descSize, uint* descVersion)
    public delegate* unmanaged<ulong*, EfiMemoryDescriptor*, ulong*, ulong*, uint*, ulong> GetMemoryMap;
    // AllocatePool(uint memoryType, UINTN size, void** buffer)
    public delegate* unmanaged<uint, ulong, void**, ulong> AllocatePool;
    public delegate* unmanaged<void*, ulong> FreePool;

    // Events
    public void* CreateEvent;
    public void* SetTimer;
    // WaitForEvent(UINTN numberOfEvents, void** events, UINTN* index)
    public delegate* unmanaged<ulong, void**, ulong*, ulong> WaitForEvent;
    public void* SignalEvent;
    public void* CloseEvent;
    public void* CheckEvent;

    // Protocol handlers
    public void* InstallProtocolInterface;
    public void* ReinstallProtocolInterface;
    public void* UninstallProtocolInterface;
    // HandleProtocol(void* handle, EfiGuid* protocol, void** interface)
    public delegate* unmanaged<void*, EfiGuid*, void**, ulong> HandleProtocol;
    public void* Reserved;
    public void* RegisterProtocolNotify;
    public void* LocateHandle;
    public void* LocateDevicePath;
    public void* InstallConfigurationTable;

    // Image services
    public void* LoadImage;
    public void* StartImage;
    public void* Exit;
    public void* UnloadImage;
    // ExitBootServices(void* imageHandle, UINTN mapKey)
    public delegate* unmanaged<void*, ulong, ulong> ExitBootServices;

    // Misc
    public void* GetNextMonotonicCount;
    // Stall(UINTN microseconds)
    public delegate* unmanaged<ulong, ulong> Stall;
    // SetWatchdogTimer(UINTN timeoutSeconds, ulong watchdogCode, UINTN dataSize, char* data)
    // Call SetWatchdogTimer(0, 0, 0, null) early, or firmware reboots you after ~5 minutes!
    public delegate* unmanaged<ulong, ulong, ulong, char*, ulong> SetWatchdogTimer;

    // Driver support
    public void* ConnectController;
    public void* DisconnectController;

    // Open/close protocol
    public void* OpenProtocol;
    public void* CloseProtocol;
    public void* OpenProtocolInformation;

    // Library
    public void* ProtocolsPerHandle;

    // LocateHandleBuffer(uint searchType, EfiGuid* protocol, void* searchKey, UINTN* noHandles, void*** buffer)
    public delegate* unmanaged<uint, EfiGuid*, void*, ulong*, void***, ulong> LocateHandleBuffer;
    
    // LocateProtocol(EfiGuid* protocol, void* registration, void** interface)
    public delegate* unmanaged<EfiGuid*, void*, void**, ulong> LocateProtocol;

    public void* InstallMultipleProtocolInterfaces;
    public void* UninstallMultipleProtocolInterfaces;

    // 32-bit CRC
    public void* CalculateCrc32;

    // Misc
    // CopyMem(void* dest, void* src, UINTN len)
    public delegate* unmanaged<void*, void*, ulong, void> CopyMem;
    // SetMem(void* buffer, UINTN size, byte value)
    public delegate* unmanaged<void*, ulong, byte, void> SetMem;
    public void* CreateEventEx;
}

// ---------------------------------------------------------------- runtime services

static class EfiResetType
{
    public const uint Cold = 0;
    public const uint Warm = 1;
    public const uint Shutdown = 2;
}

public unsafe struct EfiRuntimeServices
{
    public EfiTableHeader Hdr;

    public void* GetTime;
    public void* SetTime;
    public void* GetWakeupTime;
    public void* SetWakeupTime;

    public void* SetVirtualAddressMap;
    public void* ConvertPointer;

    public void* GetVariable;
    public void* GetNextVariableName;
    public void* SetVariable;

    public void* GetNextHighMonotonicCount;
    // ResetSystem(uint resetType, ulong status, UINTN dataSize, void* data)
    // Still usable after ExitBootServices (handy for a `reboot`/`shutdown` command).
    public delegate* unmanaged<uint, ulong, ulong, void*, void> ResetSystem;

    public void* UpdateCapsule;
    public void* QueryCapsuleCapabilities;
    public void* QueryVariableInfo;
}

// ---------------------------------------------------------------- graphics output (GOP)

public unsafe struct EfiPixelBitmask
{
    public uint RedMask;
    public uint GreenMask;
    public uint BlueMask;
    public uint ReservedMask;
}

public unsafe struct EfiGopModeInfo
{
    public uint Version;
    public uint HorizontalResolution;
    public uint VerticalResolution;
    public uint PixelFormat;                 // see EfiPixelFormat
    public EfiPixelBitmask PixelInformation; // only valid if PixelFormat == BitMask
    public uint PixelsPerScanLine;           // stride in PIXELS (not bytes)
}

public unsafe struct EfiGopMode
{
    public uint MaxMode;
    public uint Mode;
    public EfiGopModeInfo* Info;
    public ulong SizeOfInfo;
    public ulong FrameBufferBase;   // physical address, treat as uint*
    public ulong FrameBufferSize;   // bytes
}

public unsafe struct EfiGraphicsOutput
{
    // QueryMode(this, uint modeNumber, UINTN* sizeOfInfo, EfiGopModeInfo** info)
    public delegate* unmanaged<EfiGraphicsOutput*, uint, ulong*, EfiGopModeInfo**, ulong> QueryMode;
    // SetMode(this, uint modeNumber)
    public delegate* unmanaged<EfiGraphicsOutput*, uint, ulong> SetMode;
    public void* Blt; // unused; we write the framebuffer directly
    public EfiGopMode* Mode;
}

// ---------------------------------------------------------------- configuration table / system table

public unsafe struct EfiConfigurationTable
{
    public EfiGuid VendorGuid;
    public void* VendorTable;
}

public unsafe struct EfiSystemTable
{
    public EfiTableHeader Hdr;                 // 0
    public char* FirmwareVendor;               // 24
    public uint FirmwareRevision;              // 32 (+4 padding)
    public void* ConsoleInHandle;              // 40
    public EfiSimpleTextInput* ConIn;          // 48
    public void* ConsoleOutHandle;             // 56
    public EfiSimpleTextOutput* ConOut;        // 64
    public void* StandardErrorHandle;          // 72
    public EfiSimpleTextOutput* StdErr;        // 80
    public EfiRuntimeServices* RuntimeServices;// 88
    public EfiBootServices* BootServices;      // 96
    public ulong NumberOfTableEntries;         // 104
    public EfiConfigurationTable* ConfigurationTable; // 112
}
