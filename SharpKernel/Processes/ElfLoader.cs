// Static ELF64 executable loader (ET_EXEC, EM_X86_64, little-endian, no PT_DYNAMIC / PT_INTERP).
//
// Process layout:
//   ImageLow .. ImageHigh    Loadable segments (owned frames, freed with address space)
//   TlsVa .. TlsTop          PT_TLS block (16 pages RW + NX, guard page above and below)
//   StackLow .. StackTop     64 KiB stack (RW + NX, guard page below)
//   SystemVa ..              Shared stub / rings / info page

using System.Runtime.InteropServices;
using SharpKernel.Abi;
using SharpKernel.Cpu;
using SharpKernel.FileSystem;
using SharpKernel.Devices;
using SharpKernel.Memory;
using SharpKernel.Synchronization;

namespace SharpKernel.Processes;

/// <summary>Failure codes produced while validating or loading a static ELF64 executable.</summary>
public enum ElfError : uint
{
    None = 0,
    CannotOpenFile = 1,
    NotRegularFile = 2,
    NotStaticElf64 = 3,
    BadProgramHeaderTable = 4,
    SegmentOutsideUserArea = 5,
    SegmentWritableAndExecutable = 6,
    SegmentsOverlapOrSharePage = 7,
    ImageTooLarge = 8,
    EntryPointNotInExecutableSegment = 9,
    OutOfMemory = 10,
    BadCommandLine = 11,
    ThreadCreateFailed = 12,
    FileReadFailed = 13,
    NoLoadableSegments = 14,
    CannotOpenHandleArgument = 15,
    TooManyHandleArguments = 16,
    TlsSegmentInvalid = 17,
}

/// <summary>Formatting helpers for <see cref="ElfError"/>.</summary>
public static class ElfErrorExtensions
{
    /// <summary>Returns a human-readable description for <paramref name="error"/>.</summary>
    public static string GetDescription(this ElfError error) => error switch
    {
        ElfError.None => "ok",
        ElfError.CannotOpenFile => "cannot open file",
        ElfError.NotRegularFile => "not a regular file",
        ElfError.NotStaticElf64 => "not a static ELF64 x86-64 ET_EXEC executable",
        ElfError.BadProgramHeaderTable => "bad program header table",
        ElfError.SegmentOutsideUserArea => "segment outside the user image area",
        ElfError.SegmentWritableAndExecutable => "segment is writable and executable (W^X violation)",
        ElfError.SegmentsOverlapOrSharePage => "segments overlap or share a page",
        ElfError.ImageTooLarge => "image too large",
        ElfError.EntryPointNotInExecutableSegment => "entry point is not in an executable segment",
        ElfError.OutOfMemory => "out of memory or over quota",
        ElfError.BadCommandLine => "bad command line arguments",
        ElfError.ThreadCreateFailed => "thread create failed",
        ElfError.FileReadFailed => "file read failed",
        ElfError.NoLoadableSegments => "no loadable segments",
        ElfError.CannotOpenHandleArgument => "cannot open handle argument",
        ElfError.TooManyHandleArguments => "too many handle arguments",
        ElfError.TlsSegmentInvalid => "TLS segment too large or misaligned",
        _ => "unknown error",
    };
}

[StructLayout(LayoutKind.Sequential, Size = 64)]
internal struct Elf64Header
{
    public uint Magic;                    // 0x464C457Fu ("\x7FELF")
    public byte Class;                    // 2 = ELFCLASS64
    public byte Data;                     // 1 = ELFDATA2LSB
    public byte Version;                  // 1 = EV_CURRENT
    public byte OsAbi;
    public ulong AbiPadding;
    public ushort Type;                   // 2 = ET_EXEC
    public ushort Machine;                // 0x3E = EM_X86_64
    public uint ElfVersion;
    public ulong EntryPoint;
    public ulong ProgramHeaderOffset;
    public ulong SectionHeaderOffset;
    public uint Flags;
    public ushort HeaderSize;
    public ushort ProgramHeaderEntrySize;
    public ushort ProgramHeaderCount;
    public ushort SectionHeaderEntrySize;
    public ushort SectionHeaderCount;
    public ushort StringTableIndex;

    public readonly bool IsElf64LittleEndian =>
        Magic == 0x464C457Fu && Class == 2 && Data == 1 && Version == 1;

    public readonly bool IsX64Executable =>
        Type == 2 && Machine == 0x3E;
}

[StructLayout(LayoutKind.Sequential, Size = 56)]
internal struct Elf64ProgramHeader
{
    public const uint TypeLoad    = 1;
    public const uint TypeDynamic = 2;
    public const uint TypeInterp  = 3;
    public const uint TypeTls     = 7;

    public const uint FlagExec    = 1;
    public const uint FlagWrite   = 2;

    public uint Type;
    public uint Flags;
    public ulong FileOffset;
    public ulong VirtualAddress;
    public ulong PhysicalAddress;
    public ulong FileSize;
    public ulong MemorySize;
    public ulong Alignment;

    public readonly bool IsLoad => Type == TypeLoad;
    public readonly bool IsWritable => (Flags & FlagWrite) != 0;
    public readonly bool IsExecutable => (Flags & FlagExec) != 0;
}

internal unsafe struct ElfLaunch
{
    public Handle* ExecutableHandle;
    public byte* ArgumentStrings;
    public uint* ArgumentOffsets;
    public uint Argc;
    public uint ArgBytes;
    public Handle* Handles;
    public byte* HandleKinds;
    public uint HandleCount;
    public int InputSlot;
    public bool AllowAmbientOpen;
    public Process* Parent;
    public uint* ParentSlots;
    public HandleRights* ParentMasks;
    public ulong Quota;
    public bool Trusted;     // only the kernel's init launcher sets this
}

internal static unsafe class ElfLoader
{
    public const ulong ImageLow = MemoryLayout.UserLow;
    public const ulong StackTop = MemoryLayout.StackTop;
    public const uint StackPages = 16;
    public const ulong StackLow = StackTop - StackPages * PhysicalMemoryAllocator.PageSize;
    public const ulong TlsPages = 16;
    public const ulong TlsTop = StackLow - PhysicalMemoryAllocator.PageSize;
    public const ulong TlsVa = TlsTop - TlsPages * PhysicalMemoryAllocator.PageSize;
    public const ulong ImageHigh = TlsVa - PhysicalMemoryAllocator.PageSize;

    public const ulong AuxVectorPageSize = 6;
    public const ulong AuxVectorHandles = 0x100;

    private const uint MaxProgramHeaders = 16;
    private const uint MaxImagePages = 8192; // 32 MiB image ceiling



    public static ulong Build(
        in ElfLaunch launch,
        out Channel* inputChannel,
        out ProcessReference* processRef,
        out ElfError error)
    {
        using (Locks.Loader.Enter())
        {
            return BuildLocked(in launch, out inputChannel, out processRef, out error);
        }
    }

    private static ulong BuildLocked(
        in ElfLaunch launch,
        out Channel* inputChannel,
        out ProcessReference* processRef,
        out ElfError error)
    {
        inputChannel = null;
        processRef = null;
        error = ElfError.None;

        if (!ElfImage.TryCreate(launch.ExecutableHandle, out ElfImage image))
        {
            error = ElfError.CannotOpenFile;
            return 0;
        }
        ElfImage* file = &image;

        // ---- ELF Header ----
        Elf64Header elfHeader = default;
        if (file->Size < (ulong)sizeof(Elf64Header)) { error = ElfError.NotStaticElf64; return 0; }
        if (!ReadExact(file, 0, (byte*)&elfHeader, (uint)sizeof(Elf64Header))) { error = ElfError.FileReadFailed; return 0; }

        if (!elfHeader.IsElf64LittleEndian || !elfHeader.IsX64Executable)
        {
            error = ElfError.NotStaticElf64;
            return 0;
        }

        ulong entryPoint = elfHeader.EntryPoint;
        ulong phOffset = elfHeader.ProgramHeaderOffset;
        uint phEntrySize = elfHeader.ProgramHeaderEntrySize;
        uint phCount = elfHeader.ProgramHeaderCount;

        if (phEntrySize != (uint)sizeof(Elf64ProgramHeader) || phCount == 0 || phCount > MaxProgramHeaders)
        {
            error = ElfError.BadProgramHeaderTable;
            return 0;
        }

        if (phOffset > file->Size || phOffset + (ulong)phCount * (ulong)sizeof(Elf64ProgramHeader) > file->Size)
        {
            error = ElfError.BadProgramHeaderTable;
            return 0;
        }

        byte* rawPhTable = stackalloc byte[(int)MaxProgramHeaders * sizeof(Elf64ProgramHeader)];
        var phTable = (Elf64ProgramHeader*)rawPhTable;
        if (!ReadExact(file, phOffset, (byte*)phTable, phCount * (uint)sizeof(Elf64ProgramHeader)))
        {
            error = ElfError.FileReadFailed;
            return 0;
        }

        // ---- Pass 1: Validate headers before allocating any kernel resources ----
        uint loadCount = 0;
        uint totalPages = 0;
        bool entryPointValid = false;
        bool hasTls = false;
        ulong tlsOffset = 0, tlsFileSize = 0, tlsMemSize = 0, tlsAlignment = 1;

        for (uint i = 0; i < phCount; i++)
        {
            Elf64ProgramHeader* ph = phTable + i;
            if (ph->Type == Elf64ProgramHeader.TypeDynamic || ph->Type == Elf64ProgramHeader.TypeInterp)
            {
                error = ElfError.NotStaticElf64;
                return 0;
            }

            if (ph->Type == Elf64ProgramHeader.TypeTls)
            {
                if (hasTls) { error = ElfError.BadProgramHeaderTable; return 0; }
                if (ph->MemorySize < ph->FileSize || ph->MemorySize > (TlsPages - 1) * 4096) { error = ElfError.TlsSegmentInvalid; return 0; }
                if (ph->Alignment > 4096 || (ph->Alignment & (ph->Alignment - 1)) != 0) { error = ElfError.TlsSegmentInvalid; return 0; }
                if (ph->FileOffset > file->Size || ph->FileSize > file->Size - ph->FileOffset) { error = ElfError.BadProgramHeaderTable; return 0; }

                hasTls = true;
                tlsOffset = ph->FileOffset;
                tlsFileSize = ph->FileSize;
                tlsMemSize = ph->MemorySize;
                tlsAlignment = ph->Alignment == 0 ? 1 : ph->Alignment;
                continue;
            }

            if (!ph->IsLoad) continue;

            if (ph->MemorySize < ph->FileSize) { error = ElfError.BadProgramHeaderTable; return 0; }
            if (ph->MemorySize == 0) continue;
            if (ph->FileOffset > file->Size || ph->FileSize > file->Size - ph->FileOffset) { error = ElfError.BadProgramHeaderTable; return 0; }
            if (ph->VirtualAddress < ImageLow || ph->VirtualAddress >= ImageHigh || ph->MemorySize > ImageHigh - ph->VirtualAddress)
            {
                error = ElfError.SegmentOutsideUserArea;
                return 0;
            }
            if (ph->IsWritable && ph->IsExecutable) { error = ElfError.SegmentWritableAndExecutable; return 0; }

            GetLoadRange(ph, out ulong lo, out ulong hi);
            for (uint j = 0; j < i; j++)
            {
                if (GetLoadRange(phTable + j, out ulong prevLo, out ulong prevHi) && lo < prevHi && prevLo < hi)
                {
                    error = ElfError.SegmentsOverlapOrSharePage;
                    return 0;
                }
            }

            totalPages += (uint)((hi - lo) / 4096);
            if (totalPages > MaxImagePages) { error = ElfError.ImageTooLarge; return 0; }
            if (ph->IsExecutable && entryPoint >= ph->VirtualAddress && entryPoint - ph->VirtualAddress < ph->MemorySize)
            {
                entryPointValid = true;
            }
            loadCount++;
        }

        if (loadCount == 0) { error = ElfError.NoLoadableSegments; return 0; }
        if (!entryPointValid) { error = ElfError.EntryPointNotInExecutableSegment; return 0; }

        // ---- Pass 2: Allocate and construct process ----
        Process* process = Process.Create();
        if (process == null) { error = ElfError.OutOfMemory; return 0; }

        byte* rawSavedHandles = stackalloc byte[(int)launch.HandleCount * sizeof(Handle)];
        var savedHandles = (Handle*)rawSavedHandles;
        ulong processId = process->Id;
        processRef = process->Reference;
        Processor.Xadd(&process->Reference->RefCount, 1u);

        process->AllowAmbientOpen = launch.AllowAmbientOpen;
        process->IsTrusted = launch.Trusted;
        if (launch.Trusted) process->PageQuota = Process.DefaultQuotaPages * 2;   // 128 MiB

        if (launch.Parent != null)
        {
            process->ParentProcessId = launch.Parent->Id;
            process->PageQuota = launch.Quota;
            process->ReservedQuotaForParent = launch.Quota;
            Processor.Xadd(&launch.Parent->ChargedPages, launch.Quota);
        }

        for (uint k = 0; k < launch.HandleCount; k++)
        {
            if (launch.HandleKinds[k] == 0)
            {
                process->Handles[k] = launch.Handles[k];
            }
            else if (launch.HandleKinds[k] == 3)
            {
                Handle* src = launch.Parent->Handles.GetPointer(launch.ParentSlots[k]);
                savedHandles[k] = *src;
                HandleTable.Transfer(src, process->Handles.GetPointer(k), (HandleRights)launch.ParentMasks[k]);
            }
        }

        // Map loadable segments
        for (uint i = 0; i < phCount; i++)
        {
            Elf64ProgramHeader* ph = phTable + i;
            if (!GetLoadRange(ph, out ulong lo, out ulong hi)) continue;

            for (ulong pageVa = lo; pageVa < hi; pageVa += PhysicalMemoryAllocator.PageSize)
            {
                PhysicalAddress frame = process->MapNewPage(new VirtualAddress(pageVa), ph->IsWritable, ph->IsExecutable);
                if (frame.IsZero) { error = ElfError.OutOfMemory; DestroyAndReturnHandles(process, in launch, savedHandles); return 0; }

                ulong chunkStart = pageVa > ph->VirtualAddress ? pageVa : ph->VirtualAddress;
                ulong chunkEnd = pageVa + PhysicalMemoryAllocator.PageSize;
                if (chunkEnd > ph->VirtualAddress + ph->FileSize) chunkEnd = ph->VirtualAddress + ph->FileSize;

                if (chunkStart < chunkEnd)
                {
                    byte* dest = frame.ToPointer<byte>() + (chunkStart - pageVa);
                    if (!ReadExact(file, ph->FileOffset + (chunkStart - ph->VirtualAddress), dest, (uint)(chunkEnd - chunkStart)))
                    {
                        error = ElfError.FileReadFailed;
                        DestroyAndReturnHandles(process, in launch, savedHandles);
                        return 0;
                    }
                }
            }
        }

        // Setup TLS if present
        ulong threadPointer = 0;
        if (hasTls)
        {
            ulong* rawTlsFrames = stackalloc ulong[(int)TlsPages];
            var tlsFrames = (PhysicalAddress*)rawTlsFrames;
            for (uint i = 0; i < TlsPages; i++)
            {
                PhysicalAddress frame = process->MapNewPage(new VirtualAddress(TlsVa + i * 4096UL), writable: true, executable: false);
                if (frame.IsZero) { error = ElfError.OutOfMemory; DestroyAndReturnHandles(process, in launch, savedHandles); return 0; }
                tlsFrames[i] = frame;
            }

            threadPointer = TlsVa + (TlsPages - 1) * 4096;
            ulong blockStart = threadPointer - ((tlsMemSize + tlsAlignment - 1) & ~(tlsAlignment - 1));
            ulong bytesDone = 0;

            while (bytesDone < tlsFileSize)
            {
                ulong va = blockStart + bytesDone;
                ulong pageIdx = (va - TlsVa) / 4096;
                ulong pageOffset = va & 0xFFFUL;
                ulong take = 4096 - pageOffset;
                if (take > tlsFileSize - bytesDone) take = tlsFileSize - bytesDone;

                byte* dest = tlsFrames[pageIdx].ToPointer<byte>() + pageOffset;
                if (!ReadExact(file, tlsOffset + bytesDone, dest, (uint)take))
                {
                    error = ElfError.FileReadFailed;
                    DestroyAndReturnHandles(process, in launch, savedHandles);
                    return 0;
                }
                bytesDone += take;
            }

            // Variant II x86-64 thread pointer: first word points to self
            *(ulong*)(tlsFrames[TlsPages - 1].Value) = threadPointer;
        }

        // Setup user stack
        PhysicalAddress topStackFrame = PhysicalAddress.Zero;
        for (uint i = 0; i < StackPages; i++)
        {
            PhysicalAddress frame = process->MapNewPage(new VirtualAddress(StackLow + i * 4096UL), writable: true, executable: false);
            if (frame.IsZero) { error = ElfError.OutOfMemory; DestroyAndReturnHandles(process, in launch, savedHandles); return 0; }
            if (i == StackPages - 1) topStackFrame = frame;
        }

        // Setup initial stack frame
        ulong baseVa = StackTop - 4096;
        ulong strBase = StackTop - 16 - launch.ArgBytes;
        ulong spAligned = strBase & ~15UL;
        uint auxWords = launch.Argc + 9;
        ulong userSp = (spAligned - (ulong)auxWords * sizeof(ulong)) & ~15UL;
        ulong entryRsp = userSp - 8;

        if (StackTop - entryRsp > 4096)
        {
            error = ElfError.BadCommandLine;
            DestroyAndReturnHandles(process, in launch, savedHandles);
            return 0;
        }

        byte* topFrameBytes = topStackFrame.ToPointer<byte>();
        *(ulong*)(topFrameBytes + 4096 - 8) = userSp;
        *(ulong*)(topFrameBytes + (entryRsp - baseVa)) = 0;

        byte* argDest = topFrameBytes + (strBase - baseVa);
        for (uint k = 0; k < launch.ArgBytes; k++) argDest[k] = launch.ArgumentStrings[k];

        ulong* stackWords = (ulong*)(topFrameBytes + (userSp - baseVa));
        stackWords[0] = launch.Argc;
        for (uint k = 0; k < launch.Argc; k++) stackWords[1 + k] = strBase + launch.ArgumentOffsets[k];
        stackWords[1 + launch.Argc] = 0;
        stackWords[2 + launch.Argc] = 0;
        stackWords[3 + launch.Argc] = AuxVectorPageSize; stackWords[4 + launch.Argc] = 4096;
        stackWords[5 + launch.Argc] = AuxVectorHandles; stackWords[6 + launch.Argc] = launch.HandleCount;
        stackWords[7 + launch.Argc] = 0; stackWords[8 + launch.Argc] = 0;

        if (launch.InputSlot >= 0)
        {
            inputChannel = Channel.CreateKernelChannel(process->Handles.GetPointer(launch.InputSlot));
            if (inputChannel == null)
            {
                error = ElfError.OutOfMemory;
                DestroyAndReturnHandles(process, in launch, savedHandles);
                return 0;
            }
        }

        Thread* mainThread = Scheduler.CreateUserThread(process, entryPoint, entryRsp, 0, threadPointer);
        if (mainThread == null)
        {
            error = ElfError.ThreadCreateFailed;
            InputRouter.ReleaseUnused(inputChannel);
            DestroyAndReturnHandles(process, in launch, savedHandles);
            return 0;
        }

        return processId;
    }

    // A failed spawn must not close handles that were moved out of the parent: give them back.
    private static void DestroyAndReturnHandles(Process* process, in ElfLaunch launch, Handle* saved)
    {
        for (uint k = 0; k < launch.HandleCount; k++)
        {
            if (launch.HandleKinds[k] != 3) continue;

            if (saved[k].Kind == HandleKind.Channel || saved[k].Kind == HandleKind.Device)
            {
                *process->Handles.GetPointer(k) = default;                         // don't let Destroy close it
                *launch.Parent->Handles.GetPointer(launch.ParentSlots[k]) = saved[k];  // original rights restored
            }
        }
        process->Destroy();
    }

    private static bool ReadExact(ElfImage* file, ulong fileOffset, byte* destination, uint length) =>
        length == 0 || file->Read(fileOffset, destination, length);

    private static bool GetLoadRange(Elf64ProgramHeader* ph, out ulong low, out ulong high)
    {
        low = 0;
        high = 0;
        if (!ph->IsLoad || ph->MemorySize == 0) return false;

        low = ph->VirtualAddress & ~0xFFFUL;
        high = (ph->VirtualAddress + ph->MemorySize + 0xFFFUL) & ~0xFFFUL;
        return true;
    }
}
