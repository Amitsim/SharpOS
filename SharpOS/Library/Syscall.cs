// User-space system call interface and standard runtime callbacks.

using System;
using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace SharpOS;

internal static unsafe class Syscall
{
    private static uint s_sqTail;
    private static uint s_cqHead;

    public static int Argc { get; private set; }
    public static byte** Argv { get; private set; }
    public static uint HandleCount { get; private set; }

    // Opaque indirect call to kernel stub (ret at StubVa+0x20).
    public static void MemoryBarrier()
    {
        ((delegate* unmanaged<void>)(MemoryLayout.StubVa + 0x20))();
    }

    public static int Call(
        RingOperation op,
        ulong a0 = 0,
        ulong a1 = 0,
        ulong a2 = 0,
        ulong a3 = 0,
        ulong a4 = 0,
        ulong a5 = 0)
    {
        unchecked
        {
            RingHeader* ringHeader = (RingHeader*)MemoryLayout.RingVa;
            SubmissionQueueEntry* sqe = (SubmissionQueueEntry*)(MemoryLayout.RingVa + 0x1000) + (s_sqTail & 63);

            sqe->Op = op;
            sqe->Flags = 0;
            sqe->UserData = s_sqTail;
            sqe->Arg0 = a0;
            sqe->Arg1 = a1;
            sqe->Arg2 = a2;
            sqe->Arg3 = a3;
            sqe->Arg4 = a4;
            sqe->Arg5 = a5;

            s_sqTail++;
            ringHeader->SubmissionQueueTail = s_sqTail;

            // Doorbell 0x101: submit and block until the batch completes or parks
            ((delegate* unmanaged<ulong, ulong>)(MemoryLayout.StubVa + 0x10))(0x101);

            CompletionQueueEntry* cqe = (CompletionQueueEntry*)(MemoryLayout.RingVa + 0x100) + (s_cqHead & 127);
            int result = cqe->Result;

            s_cqHead++;
            ringHeader->CompletionQueueHead = s_cqHead;
            return result;
        }
    }

    public static void InitializeArguments()
    {
        ulong stackPointer = *(ulong*)MemoryLayout.StartBlockVa;
        if (stackPointer == 0) return;

        ulong* words = (ulong*)stackPointer;
        Argc = (int)words[0];
        Argv = (byte**)(words + 1);

        ulong* auxVector = words + 1 + Argc + 2;
        while (auxVector[0] != 0)
        {
            if (auxVector[0] == 0x100)
            {
                HandleCount = (uint)auxVector[1];
            }
            auxVector += 2;
        }
    }

    // ------------------------------------------------------------ Memory & DMA

    public static int CreateMemory(ulong pageCount, bool contiguous = false) =>
        Call(RingOperation.CreateMemory, pageCount, contiguous ? 1UL : 0UL);

    public static int MapMemory(int handle, ulong virtualAddress, bool writable) =>
        Call(RingOperation.MapMemory, (ulong)handle, virtualAddress, writable ? 1UL : 0UL);

    public static int UnmapMemory(int handle) =>
        Call(RingOperation.UnmapMemory, (ulong)handle);

    /// <summary>Maps fresh zeroed pages with no handle. The pages are owned by the process and freed with it.</summary>
    public static int MapAnonymous(ulong virtualAddress, ulong pageCount, bool writable) =>
        Call(RingOperation.MapAnonymous, virtualAddress, pageCount, writable ? 1UL : 0UL);

    public static int UnmapAnonymous(ulong virtualAddress, ulong pageCount) =>
        Call(RingOperation.UnmapAnonymous, virtualAddress, pageCount);

    public static void Print(ref TextBuffer text)
    {
        if (text.Length > 0) Write(text.Data, text.Length);
    }

    public static int MapDma(int deviceHandle, int memoryHandle, ulong* busAddresses, ulong capacity) =>
        Call(RingOperation.MapDma, (ulong)deviceHandle, (ulong)memoryHandle, (ulong)busAddresses, capacity);

    public static int UnmapDma(int deviceHandle, int memoryHandle) =>
        Call(RingOperation.UnmapDma, (ulong)deviceHandle, (ulong)memoryHandle);

    // ------------------------------------------------------------ Devices & Interrupts

    public static int OpenDevice(uint classCode, uint index) =>
        Call(RingOperation.OpenDevice, classCode, index);

    public static int GetDeviceList(uint index, DeviceListRecord* record) =>
        Call(RingOperation.GetDeviceList, index, (ulong)record);

    public static int GetDeviceInfo(int deviceHandle, DeviceInfoRecord* record) =>
        Call(RingOperation.GetDeviceInfo, (ulong)deviceHandle, (ulong)record);

    public static int GetDeviceConfig(int deviceHandle, uint offset, uint* value) =>
        Call(RingOperation.GetDeviceConfig, (ulong)deviceHandle, offset, (ulong)value);

    public static int OpenDeviceBar(int deviceHandle, int barIndex) =>
        Call(RingOperation.OpenDeviceBar, (ulong)deviceHandle, (ulong)barIndex);

    public static int SetDeviceControl(int deviceHandle, DeviceControlFlags flags) =>
        Call(RingOperation.SetDeviceControl, (ulong)deviceHandle, (ulong)flags);

    public static int BindInterrupt(int deviceHandle, uint msixEntry) =>
        Call(RingOperation.BindInterrupt, (ulong)deviceHandle, msixEntry);

    public static int AcknowledgeInterrupt(int irqHandle) =>
        Call(RingOperation.AcknowledgeInterrupt, (ulong)irqHandle);

    // ------------------------------------------------------------ Channels & IPC

    public static int CreateChannel() =>
        Call(RingOperation.CreateChannel);

    public static KernelResult CreateChannelPair(out int endpoint0, out int endpoint1)
    {
        int packed = CreateChannel();
        if (packed < 0)
        {
            endpoint0 = -1;
            endpoint1 = -1;
            return (KernelResult)packed;
        }

        endpoint0 = packed & 0xFFFF;
        endpoint1 = packed >> 16;
        return KernelResult.Ok;
    }

    public static int SendChannel(int channelHandle, void* payload, int length, uint messageType, int transferredHandle = -1, uint rightsMask = 0) =>
        Call(RingOperation.SendChannel, (ulong)channelHandle, (ulong)payload, (ulong)length, messageType, transferredHandle < 0 ? 0xFFFFUL : (ulong)transferredHandle, rightsMask);

    public static int ReceiveChannel(int channelHandle, ChannelMessageRecord* record) =>
        Call(RingOperation.ReceiveChannel, (ulong)channelHandle, (ulong)record);

    public static int WaitForChannel(int channelHandle) =>
        Call(RingOperation.WaitForChannel, (ulong)channelHandle);

    public static int WaitAny(ulong handleMask)
    {
        while (true)
        {
            int result = Call(RingOperation.WaitAny, handleMask);
            if (result != MemoryLayout.WaitAnyParked)
            {
                return result;
            }
        }
    }

    // ------------------------------------------------------------ Files & Handles

    public static int OpenAt(int directoryHandle, byte* path, int length, bool dropWrite = false) =>
        Call(RingOperation.OpenAt, (ulong)directoryHandle, (ulong)path, (ulong)length, dropWrite ? 1UL : 0UL);

    public static int Read(int fileHandle, void* buffer, int count) =>
        Call(RingOperation.Read, (ulong)fileHandle, (ulong)buffer, (ulong)count);

    public static int Seek(int fileHandle, long offset, ulong whence) =>
        Call(RingOperation.Seek, (ulong)fileHandle, (ulong)offset, whence);

    public static int Close(int handle) =>
        Call(RingOperation.Close, (ulong)handle);

    public static int ReadDirectory(int directoryHandle, DirectoryEntryRecord* record) =>
        Call(RingOperation.ReadDirectory, (ulong)directoryHandle, (ulong)record);

    public static int HandleInfo(int handle, HandleInfoRecord* record) =>
        Call(RingOperation.GetHandleInfo, (ulong)handle, (ulong)record);

    // ------------------------------------------------------------ Processes & System

    public static int SpawnProcess(int executableHandle, byte* argumentBlock, int blockLength, SpawnHandleEntry* handles, int handleCount, ulong quotaPages = 0) =>
        Call(RingOperation.SpawnProcess, (ulong)executableHandle, (ulong)argumentBlock, (ulong)blockLength, (ulong)handles, (ulong)handleCount, quotaPages);

    public static int WaitForProcess(int processHandle) =>
        Call(RingOperation.WaitForProcess, (ulong)processHandle);

    public static int KillProcess(int processHandle) =>
        Call(RingOperation.KillProcess, (ulong)processHandle);

    public static int OpenInput(uint flags = 0) =>
        Call(RingOperation.OpenInput, flags);

    public static int OpenInputSink() =>
        Call(RingOperation.OpenInputSink);

    public static int PostInputEvent(int sinkHandle, uint type, uint key, uint modifiers) =>
        Call(RingOperation.PostInputEvent, (ulong)sinkHandle, type, key, modifiers);

    /// <summary>kind = InputPostKind.MouseRelative (a=dx, b=dy) or MouseAbsolute (a=x, b=y, 0..32767). wheel: + = up.</summary>
    public static int PostMouseEvent(int sinkHandle, uint kind, int a, int b, uint buttons, int wheel) =>
        Call(RingOperation.PostInputEvent, (ulong)sinkHandle, kind,
             unchecked((ulong)(long)a), unchecked((ulong)(long)b), buttons, unchecked((ulong)(long)wheel));

    public static int ClearConsole() =>
        Call(RingOperation.ClearConsole);

    public static int Sleep(ulong milliseconds) =>
        Call(RingOperation.Sleep, milliseconds);

    public static int CreateTimer() =>
        Call(RingOperation.CreateTimer);

    /// <summary>Arms a one-shot timer (0 disarms). A fired timer makes WaitAny on its slot ready until the next SetTimer.</summary>
    public static int SetTimer(int timerHandle, ulong milliseconds) =>
        Call(RingOperation.SetTimer, (ulong)timerHandle, milliseconds);

    public static int Yield() =>
        Call(RingOperation.Yield);

    public static void Exit(ulong exitCode)
    {
        Call(RingOperation.Exit, exitCode);
        while (true) { }
    }

    // ------------------------------------------------------------ Console Output

    public static int Write(void* buffer, int count) =>
        Call(RingOperation.Write, (ulong)buffer, (ulong)count);

    public static void Print(byte* nullTerminatedString)
    {
        int length = 0;
        while (nullTerminatedString[length] != 0) length++;
        if (length > 0)
        {
            Write(nullTerminatedString, length);
        }
    }

    public static void Print(string text)
    {
        byte* buffer = stackalloc byte[text.Length + 1];
        int count = Ascii.Copy(text, buffer, text.Length + 1);
        if (count > 0)
        {
            Write(buffer, count);
        }
    }

    public static void PrintInt64(long value)
    {
        byte* buffer = stackalloc byte[24];
        byte* formatted = Ascii.FormatInt64(value, buffer, 24);
        Print(formatted);
    }

    public static void PrintHex(ulong value, int digits = 16)
    {
        byte* buffer = stackalloc byte[19];
        Ascii.FormatHex(value, buffer, digits);
        Print(buffer);
    }

    // ------------------------------------------------------------ Runtime Native Exports

    [UnmanagedCallersOnly(EntryPoint = "SystemNative_Abort")]
    public static void SystemNative_Abort()
    {
        *(byte*)0 = 0;
        while (true) { }
    }

    [UnmanagedCallersOnly(EntryPoint = "SystemNative_Malloc")]
    public static void* SystemNative_Malloc(nuint size) => Heap.Allocate(size);

    [UnmanagedCallersOnly(EntryPoint = "SystemNative_Free")]
    public static void SystemNative_Free(void* pointer) => Heap.Free(pointer);

    [UnmanagedCallersOnly(EntryPoint = "SystemNative_Realloc")]
    public static void* SystemNative_Realloc(void* pointer, nuint size) => Heap.Reallocate(pointer, size);

    [UnmanagedCallersOnly(EntryPoint = "SystemNative_Calloc")]
    public static void* SystemNative_Calloc(nuint count, nuint size) => Heap.AllocateZeroed(count, size);

    [UnmanagedCallersOnly(EntryPoint = "memset")]
    public static void* Memset(void* dst, int c, nuint n)
    {
        byte* d = (byte*)dst;
        byte val = (byte)c;
        while (n > 0) { *d++ = val; n--; }
        return dst;
    }

    [UnmanagedCallersOnly(EntryPoint = "memcpy")]
    public static void* Memcpy(void* dst, void* src, nuint n)
    {
        byte* d = (byte*)dst;
        byte* s = (byte*)src;
        while (n > 0) { *d++ = *s++; n--; }
        return dst;
    }

    [UnmanagedCallersOnly(EntryPoint = "memmove")]
    public static void* Memmove(void* dst, void* src, nuint n)
    {
        byte* d = (byte*)dst;
        byte* s = (byte*)src;
        if (d < s)
        {
            while (n > 0) { *d++ = *s++; n--; }
        }
        else
        {
            while (n > 0) { n--; d[n] = s[n]; }
        }
        return dst;
    }
}
